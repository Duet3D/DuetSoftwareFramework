using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Motion;
using DuetControlServer.Utility;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.General;

/// <summary>M111, the debug flags</summary>
[TestFixture]
[GCode("M111")]
public class M111Tests : BenchFixture
{
    /// <summary>The report's list of the modules debugging is off for, when it is off for all of them</summary>
    /// <remarks>RRF's Module names and numbers (RepRapFirmware.h), as RepRap::ReportDebugSettings prints them</remarks>
    private const string AllOff = "Debugging off for modules: Platform(0) Network(1) Webserver(2) Gcodes(3) Move(4) Heat(5) "
                                  + "Kinematics(6) InputShaping(7) Debug(8) PrintMonitor(9) Storage(10) PortControl(11) "
                                  + "DuetExpansion(12) FilamentSensors(13) WiFi(14) Display(15) SbcInterface(16) CAN(17) Expansion(18)";

    /// <summary>The same list with Move left out, because debugging is on for it</summary>
    private const string AllOffButMove = "Debugging off for modules: Platform(0) Network(1) Webserver(2) Gcodes(3) Heat(5) "
                                         + "Kinematics(6) InputShaping(7) Debug(8) PrintMonitor(9) Storage(10) PortControl(11) "
                                         + "DuetExpansion(12) FilamentSensors(13) WiFi(14) Display(15) SbcInterface(16) CAN(17) Expansion(18)";

    /// <summary>
    /// M111 without parameters reports that debugging is off for every module
    /// </summary>
    /// <remarks>
    /// RRF RepRap::ProcessM111 (RepRap.cpp): with nothing to change it falls through to
    /// RepRap::ReportDebugSettings, which lists the modules debugging is on for, with their flags, then
    /// the modules it is off for. There is no object model field for debug flags, so the reply is the
    /// contract
    /// </remarks>
    [Test]
    public async Task M111ReportsTheDebugState()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("M111"), Reply.IsSuccess($"Debugging on for modules:\n{AllOff}"));
        Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "the main board's debugging is not a board's business");
    }

    /// <summary>
    /// M111 P4 S1 turns on the default Move flags, the lower eight, and reports them in hex
    /// </summary>
    /// <remarks>RRF RepRap::ProcessM111: S1 without D is DefaultDebugFlags, 0x00FF</remarks>
    [Test]
    public async Task S1TurnsOnTheDefaultFlagsOfTheModule()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("M111 P4 S1"),
                    Reply.IsSuccess($"Debugging on for modules: Move(4 - 0xff)\n{AllOffButMove}"));
        Assert.That(await bench.Host.ExecuteCodeAsync("M111"),
                    Reply.IsSuccess($"Debugging on for modules: Move(4 - 0xff)\n{AllOffButMove}"), "and it stays on");
        Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
    }

    /// <summary>D gives the flags, and wins over S</summary>
    /// <remarks>RRF RepRap::ProcessM111 reads D first and only looks at S without it</remarks>
    [TestCase("M111 P4 D258", "0x102")]
    [TestCase("M111 P4 S1 D2", "0x2")]
    [TestCase("M111 P4 D65535", "0xffff")]
    public async Task DGivesTheFlags(string code, string reported)
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync(code),
                    Reply.IsSuccess($"Debugging on for modules: Move(4 - {reported})\n{AllOffButMove}"));
    }

    /// <summary>Flags are 16 bits, so a D above that is refused and changes nothing</summary>
    /// <remarks>RRF RepRap::ProcessM111: gb.TryGetLimitedUIValue('D', flags, seen, 0x00010000)</remarks>
    [Test]
    public async Task DAboveSixteenBitsIsRefused()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("M111 P4 D65536"), Reply.IsError(CodeErrors.ParameterTooHigh('D')));
        Assert.That(await bench.Host.ExecuteCodeAsync("M111"), Reply.IsSuccess($"Debugging on for modules:\n{AllOff}"),
                    "nothing was turned on");
    }

    /// <summary>S0, and P with neither S nor D, turn a module off again</summary>
    /// <remarks>RRF RepRap::ProcessM111: the flags are 0 unless D or a nonzero S says otherwise, and P alone counts as a change</remarks>
    [TestCase("M111 P4 S0")]
    [TestCase("M111 P4 D0")]
    [TestCase("M111 P4")]
    public async Task AModuleIsTurnedOff(string code)
    {
        await using Bench bench = await Bench.StartAsync();
        await bench.Host.ExecuteCodeAsync("M111 P4 S1");

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsSuccess($"Debugging on for modules:\n{AllOff}"));
    }

    /// <summary>Turning one module on leaves the others as they were</summary>
    [Test]
    public async Task ModulesAreSetOneAtATime()
    {
        await using Bench bench = await Bench.StartAsync();
        await bench.Host.ExecuteCodeAsync("M111 P4 S1");

        Assert.That(await bench.Host.ExecuteCodeAsync("M111 P17 D1"),
                    Reply.IsSuccess("Debugging on for modules: Move(4 - 0xff) CAN(17 - 0x1)\nDebugging off for modules: Platform(0) "));
        Assert.That(await bench.Host.ExecuteCodeAsync("M111"), Reply.IsSuccess(" SbcInterface(16) Expansion(18)"),
                    "CAN is no longer listed as off");
    }

    /// <summary>S or D turning flags on without P is refused, and changes nothing</summary>
    /// <remarks>
    /// RRF RepRap::ProcessM111: Repetier Host sends M111 with an S to turn on its echo, which used to turn
    /// on every module, so flags without a module are refused
    /// </remarks>
    [TestCase("M111 S1")]
    [TestCase("M111 D3")]
    public async Task FlagsWithoutAModuleAreRefused(string code)
    {
        await using Bench bench = await Bench.StartAsync();
        await bench.Host.ExecuteCodeAsync("M111 P4 S1");

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsError("Use P parameter to specify which module to debug"));
        Assert.That(await bench.Host.ExecuteCodeAsync("M111"), Reply.IsSuccess("Debugging on for modules: Move(4 - 0xff)\n"),
                    "the module that was on is still on");
    }

    /// <summary>S0 or D0 without P turns every module off</summary>
    /// <remarks>RRF RepRap::ProcessM111: "M111 S0 with no P parameter still clears all debugging"</remarks>
    [TestCase("M111 S0")]
    [TestCase("M111 D0")]
    public async Task NoFlagsWithoutAModuleClearEveryModule(string code)
    {
        await using Bench bench = await Bench.StartAsync();
        await bench.Host.ExecuteCodeAsync("M111 P4 S1");
        await bench.Host.ExecuteCodeAsync("M111 P17 S1");

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsSuccess($"Debugging on for modules:\n{AllOff}"));
    }

    /// <summary>A P that names no module is refused with the values P takes, and changes nothing</summary>
    /// <remarks>
    /// RRF refuses a P past the last module with "parameter 'P' too high"
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Platform/RepRap.cpp#L1143">RepRap::ProcessM111</see>).
    /// DSF reads P into its module enumeration, as it reads every parameter that selects one of a set
    /// of values, so the refusal is the enumeration readers' standard one, which lists the modules
    /// </remarks>
    [TestCase("M111 P19 S1")]
    [TestCase("M111 P-2 S1")]
    [RrfDifference]
    public async Task AnUnknownModuleIsRefused(string code)
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsError(CodeErrors.InvalidEnumValue<DebugModule>('P')));
        Assert.That(await bench.Host.ExecuteCodeAsync("M111"), Reply.IsSuccess($"Debugging on for modules:\n{AllOff}"));
    }

    /// <summary>F is checked as RRF checks it, but sizes nothing</summary>
    /// <remarks>
    /// RRF's F sets the size of the buffer its debug output is queued in, and must be a power of 2
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Platform/RepRap.cpp#L1116">RepRap::ProcessM111</see>).
    /// DSF writes its debug output to its log, which has no such buffer, so F is refused for the same
    /// values and otherwise only counts as a change, which is what makes M111 F report (question 23 in
    /// docs/devel/QUESTIONS.md)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task FIsCheckedButSizesNothing()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("M111 F3"), Reply.IsError("F must be a power of 2"));
        Assert.That(await bench.Host.ExecuteCodeAsync("M111 F512"), Reply.IsSuccess($"Debugging on for modules:\n{AllOff}"));
        Assert.That(await bench.Host.ExecuteCodeAsync("M111 F512 P4 S1"), Reply.IsSuccess("Debugging on for modules: Move(4 - 0xff)\n"),
                    "F does not stop the rest of the code from applying");
    }

    /// <summary>M111 P-1 is still DuetControlServer's own log level</summary>
    /// <remarks>
    /// RRF takes P as an unsigned module number and refuses -1
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Platform/RepRap.cpp#L1143">RepRap::ProcessM111</see>).
    /// DSF keeps P-1 for the level of its own log, with S naming the level, because the program has a
    /// log of its own and no other code sets its level
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task PMinusOneSetsTheLogLevel()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("M111 P-1 S\"warn\""), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync("M111 P-1"), Reply.IsSuccess("Current DCS log level: Warning"));
        Assert.That(await bench.Host.ExecuteCodeAsync("M111 P-1 S\"nonsense\""), Reply.IsError("Invalid log level 'nonsense'"));
        Assert.That(await bench.Host.ExecuteCodeAsync("M111"), Reply.IsSuccess($"Debugging on for modules:\n{AllOff}"),
                    "the module flags are left alone");
    }

    /// <summary>
    /// M111 B sets the debug flags of an expansion board rather than of this program
    /// </summary>
    /// <remarks>
    /// B only means a board from RRF 3.6.0; before that it was the debug buffer size, so a
    /// regression here would turn a debug request into a buffer allocation. The regression case is
    /// <c>testcases/can/m111-debug-on-expansion.yaml</c>, which uses module 0 because that is the
    /// one module every board has - the higher numbers mean different things in main and expansion
    /// firmware
    /// </remarks>
    [Test]
    public async Task M111SetsDebugFlagsOnAnExpansionBoard()
    {
        await using Bench bench = await Bench.StartAsync();

        await bench.Host.ExecuteCodeAsync($"M111 B{Machines.DriverBoard} P0 S1");

        (byte board, CanMessageM111 sent) = bench.CanMaster.LastCanMessage<CanMessageM111>();
        Assert.Multiple(() =>
        {
            Assert.That(board, Is.EqualTo(Machines.DriverBoard), "the request goes to the board B named");
            Assert.That(sent.P, Is.EqualTo(0), "naming the module");
            Assert.That(sent.S, Is.EqualTo(1), "and that all of its flags are wanted");
        });

        bench.CanMaster.ClearCapture();
        await bench.Host.ExecuteCodeAsync($"M111 B{Machines.DriverBoard}");
        (_, CanMessageM111 query) = bench.CanMaster.LastCanMessage<CanMessageM111>();
        Assert.Multiple(() =>
        {
            Assert.That(query.P, Is.Null, "a bare M111 B is a query, so it names no module");
            Assert.That(query.S, Is.Null, "and asks for no change");
        });

        Assert.That(await bench.Host.ExecuteCodeAsync("M111"), Reply.IsSuccess($"Debugging on for modules:\n{AllOff}"),
                    "the main board's own flags are not the board's");
    }
}
