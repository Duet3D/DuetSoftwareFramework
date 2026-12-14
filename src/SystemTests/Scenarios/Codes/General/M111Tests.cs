using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Motion;
using DuetControlServer.Motion.Native;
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

    /// <summary>F is ignored</summary>
    /// <remarks>
    /// RRF's F sets the size of the buffer its debug output is queued in, refuses a size that is not a
    /// power of 2, and counts as a change, so M111 F512 clears every module
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Platform/RepRap.cpp#L1116">RepRap::ProcessM111</see>).
    /// DSF writes its debug output to its log, which has no such buffer, so F is not read at all and
    /// M111 F behaves as M111 without it (decision 23 in docs/devel/DECISIONS.md)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task FIsIgnored()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("M111 F512 P4 S1"), Reply.IsSuccess("Debugging on for modules: Move(4 - 0xff)\n"),
                    "F does not stop the rest of the code from applying");
        Assert.That(await bench.Host.ExecuteCodeAsync("M111 F3"), Reply.IsSuccess("Debugging on for modules: Move(4 - 0xff)\n"),
                    "F is neither checked nor counted as a change that clears the modules");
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

    /// <summary>The X endstop of the homing scenarios: a switch on the driver board's first input</summary>
    private static readonly string XEndstop = $"M574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}\"";

    /// <summary>Where the X homing move of the homing scenarios heads</summary>
    private const float HomingTarget = -250;

    /// <summary>The feed rate of the X homing move, in mm/min</summary>
    private const float HomingFeedRate = 3000;

    /// <summary>Run one G1 H1 X homing move and stop it on its switch, returning the move's id</summary>
    private static async Task<uint> HomeXAsync(Bench bench)
    {
        Task<string> homing = bench.Host.ExecuteCodeAsync($"G1 H1 X{HomingTarget} F{HomingFeedRate}");
        await bench.CanMaster.WaitUntilAsync(
            () => bench.CanMaster.ScheduledMoves().Any(move => move.Has(ScheduleMoveFlags.CheckEndstops)), 20_000,
            "the homing move arriving armed");
        ScheduledMove move = bench.CanMaster.ScheduledMoves().First(move => move.Has(ScheduleMoveFlags.CheckEndstops));
        bench.StopMove(move);
        Assert.That(await homing, Reply.IsEmpty, "the homing move ends on its switch");
        return move.MoveId;
    }

    /// <summary>
    /// M111 P4 S1 makes a homing move log, at Information, the move as it is submitted, the endstop it arms
    /// and its state, the move as the motion engine prepares it, the stop, where the stopped drive was
    /// set to, and what the axis ended up as
    /// </summary>
    /// <remarks>
    /// The prepared-move lines are RRF's DDA::Prepare output under MoveDebugFlags::PrintAllMoves, which
    /// the native motion engine prints. The rest are DSF's own, because the parts that write them run
    /// in DuetControlServer rather than in a firmware RRF could have printed them from
    /// </remarks>
    [Test]
    public async Task MoveDebugLogsAHomingMove()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, XEndstop).StartRelativeAsync();
        Assert.That(await bench.Host.ExecuteCodeAsync("M111 P4 S1"), Reply.IsSuccess("Move(4 - 0xff)"));

        uint moveId = await HomeXAsync(bench);

        // The native lines travel through the event ring, which the dispatcher drains on its own thread
        string completed = $"Move {moveId} completed on ring 0";
        await bench.CanMaster.WaitUntilAsync(() => CapturedLog.Messages(LogLevel.Information).Any(line => line.StartsWith(completed)),
                                             10_000, "the completion of the homing move logged");
        List<string> logged = CapturedLog.Messages(LogLevel.Information);

        Assert.Multiple(() =>
        {
            Assert.That(logged, Has.Some.EqualTo(string.Create(CultureInfo.InvariantCulture,
                                                     $"Move {moveId} submitted to ring 0: G1 H1 (Homing) from X0.000 Y0.000 Z0.000 to X{HomingTarget:F3} Y0.000 Z0.000 "
                                                     + $"at {HomingFeedRate / 60:F1} mm/s, watching X: endstop 0.0 on board {Machines.DriverBoard} stops Group 0")),
                        "the move as it is handed to the engine");
            Assert.That(logged, Has.Some.EqualTo($"Arming X: InputPin endstop at the low end, not triggered; switch 0 on {Expansion.GpioIn(Machines.DriverBoard, 0)} active high, open"),
                        "the endstop the move arms and its state");
            Assert.That(logged, Has.Some.StartsWith("pr "), "the move as the motion engine prepared it, as RRF prints it");
            Assert.That(logged, Has.Some.Contains($" id={moveId} "), "whose second line names the move");
            Assert.That(logged, Has.Some.Matches<string>(line => line.StartsWith($"Motion stopped for move {moveId}, triggered at step clock ")
                                                                 && line.Contains($"{Machines.DriverBoard}.{Machines.XDriver}")),
                        "the stop as the controller reported it");
            Assert.That(logged, Has.Some.Matches<string>(line => line.StartsWith($"Endstop stopped driver {Machines.DriverBoard}.{Machines.XDriver} of drive 0 ")
                                                                 && line.Contains("reverted, drive set to ")),
                        "where the stopped drive was put");
            Assert.That(logged, Has.Some.Matches<string>(line => line.StartsWith("Concluded move #")
                                                                 && line.EndsWith("H1: X homed to 0.000; X at 0.000 homed")),
                        "what the axis ended up as");
            Assert.That(logged, Has.Some.EqualTo($"Move {moveId} retired on ring 0; it checked endstops"),
                        "the motion engine finishing the move, which says no more because the move stopped short");
            Assert.That(logged, Has.Some.EqualTo($"{completed} (1 completed there in all)"));
        });
    }

    /// <summary>
    /// M111 P4 S1 makes an ordinary move log, as the motion engine finishes it, the motor positions it
    /// ended at
    /// </summary>
    /// <remarks>DSF's own line: RRF has no motion engine apart from its firmware to report this from</remarks>
    [Test]
    public async Task MoveDebugLogsWhereAMoveEnded()
    {
        await using Bench bench = await Bench.With(Machines.Xyz).StartRelativeAsync();
        await bench.Host.ExecuteCodeAsync("M111 P4 S1");

        const float distance = 10;
        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync($"G1 X{distance} F6000");
        Assert.That(moves, Is.Not.Empty, "the move reached the link");

        string retired = $"Move {moves[0].MoveId} retired on ring 0 at motor positions [{(int)(distance * Machines.XyStepsPerMm)} 0 0]";
        await bench.CanMaster.WaitUntilAsync(() => CapturedLog.Messages(LogLevel.Information).Contains(retired), 10_000,
                                             "the end of the move logged with X's motor where the move took it");
    }

    /// <summary>Once M111 P4 S0 has turned the Move flags off again, a homing move logs none of it</summary>
    [Test]
    public async Task NoMoveDebugOnceTheFlagsAreCleared()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, XEndstop).StartRelativeAsync();
        await bench.Host.ExecuteCodeAsync("M111 P4 S1");
        await bench.Host.ExecuteCodeAsync("M111 P4 S0");

        uint moveId = await HomeXAsync(bench);
        // M400 waits until the dispatcher has handled the move's completion, and the event ring is in
        // order, so the motion engine's lines for the move have been logged by then if they were written
        await bench.Host.ExecuteCodeAsync("M400");

        List<string> logged = CapturedLog.Messages(LogLevel.Information);
        Assert.Multiple(() =>
        {
            Assert.That(logged, Has.None.StartsWith($"Move {moveId} "));
            Assert.That(logged, Has.None.StartsWith("Arming "));
            Assert.That(logged, Has.None.StartsWith("pr "));
            Assert.That(logged, Has.None.StartsWith("Motion stopped "));
            Assert.That(logged, Has.None.StartsWith("Endstop stopped "));
            Assert.That(logged, Has.None.StartsWith("Concluded "));
        });
    }

    /// <summary>The fan port of the CAN debug scenarios</summary>
    private static readonly string FanPort = Expansion.Out(Machines.DriverBoard, 3);

    /// <summary>What the driver board answers the fan's creation with</summary>
    private const string FanReply = "fan created";

    /// <summary>Lines logged at Information that start with a prefix</summary>
    private static List<string> Logged(string prefix) =>
        [.. CapturedLog.Messages(LogLevel.Information).Where(line => line.StartsWith(prefix))];

    /// <summary>
    /// M111 P17 S1 makes a CAN request log what it carries, the controller's acknowledgement of it, and
    /// the reply's fragment and the reply it completes, each decoded
    /// </summary>
    /// <remarks>
    /// RRF's CanInterface::SendRequestAndGetCustomReply prints each received reply buffer under
    /// reprap.Debug(Module::CAN) as raw bytes ("Rx1:", <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/CAN/CanInterface.cpp#L929-L932">CanInterface.cpp</see>),
    /// and prints nothing it sends. DSF decodes what it prints, and also prints each request and what the
    /// controller reported for it, because that is what tells a user what the board was asked to do and
    /// whether it got there. Any CAN flag turns it on, as in RRF
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task CanDebugLogsARequestAndItsReply()
    {
        await using Bench bench = await Bench.With().WithController(c => c.ReportWith<CanMessageM950Fan>(FanReply)).StartAsync();
        Assert.That(await bench.Host.ExecuteCodeAsync("M111 P17 S1"), Reply.IsSuccess("CAN(17 - 0xff)"));

        Assert.That(await bench.Host.ExecuteCodeAsync($"M950 F0 C\"{FanPort}\""), Reply.IsSuccess(FanReply));
        (byte board, CanMessageM950Fan sent) = bench.CanMaster.LastCanMessage<CanMessageM950Fan>();

        string request = $" to {board}: M950Fan, reply StandardReply, request id 0x7FF for the controller to replace: ";
        string? tx = Logged("CAN tx ").FirstOrDefault(line => line.Contains(request));
        Assert.That(tx, Is.Not.Null, "the request is logged with the reply it expects and the placeholder request id");
        string token = tx![7..tx.IndexOf(' ', 7)];

        Assert.Multiple(() =>
        {
            Assert.That(board, Is.EqualTo(Machines.DriverBoard));
            Assert.That(tx, Does.Contain($": {{\"F\":{sent.F},").And.Contain($",\"C\":\"{sent.C}\","), "and its parameters decoded");
            Assert.That(Logged($"CAN tx {token}: "), Is.EqualTo(new[] { $"CAN tx {token}: controller reports Ok" }),
                        "the controller's acknowledgement");
            Assert.That(Logged($"CAN rx {token} from {board}: StandardReply fragment 0: "),
                        Has.One.Contains($"\"TextString\":\"{FanReply}\"").And.Contains("\"ResultCode\":\"Ok\""),
                        "the reply's one fragment decoded");
            Assert.That(Logged($"CAN rx {token} from {board}: StandardReply complete"),
                        Is.EqualTo(new[] { $"CAN rx {token} from {board}: StandardReply complete, result Ok, extra 0, text \"{FanReply}\"" }),
                        "and the reply it completes");
        });
    }

    /// <summary>With M111 P17 S1, a send the controller could not make is logged with what it reported</summary>
    [Test]
    public async Task CanDebugLogsASendTheControllerRefused()
    {
        await using Bench bench = await Bench.StartAsync();
        await bench.Host.ExecuteCodeAsync("M111 P17 S1");
        bench.CanMaster.ScriptCanSendStatus(CanStatus.ResponseTimeout);

        Assert.That(await bench.Host.ExecuteCodeAsync($"M950 F0 C\"{FanPort}\""), Reply.IsError(CodeErrors.CanResponseTimeout(Machines.DriverBoard)));

        string tx = Logged("CAN tx ").First(line => line.Contains(": M950Fan, "));
        string token = tx[7..tx.IndexOf(' ', 7)];
        Assert.Multiple(() =>
        {
            Assert.That(Logged($"CAN tx {token}: "), Is.EqualTo(new[] { $"CAN tx {token}: controller reports ResponseTimeout" }));
            Assert.That(Logged($"CAN rx {token} "), Is.Empty, "no reply arrives");
        });
    }

    /// <summary>With M111 P17 S1, a message a board sends unasked is logged decoded</summary>
    /// <remarks>
    /// RRF's CanReceiverLoop prints each received request buffer under reprap.Debug(Module::CAN) as raw
    /// bytes ("Rx0:", <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/CAN/CanInterface.cpp#L1053-L1056">CanInterface.cpp</see>). DSF prints the message's fields,
    /// decoded from the CAN schema, so the line can be read without the message layouts to hand
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task CanDebugLogsAnUnsolicitedMessage()
    {
        await using Bench bench = await Bench.StartAsync();
        await bench.Host.ExecuteCodeAsync("M111 P17 S1");

        const short rpm = 1234;
        bench.CanMaster.InjectFansReport(Machines.DriverBoard, 0, 0.5f, rpm);

        string prefix = $"CAN rx from {Machines.DriverBoard}: FansReport: ";
        await bench.CanMaster.WaitUntilAsync(() => Logged(prefix).Count > 0, 10_000, "the fans report logged");
        Assert.That(Logged(prefix), Has.One.Contains($"\"Rpm\":{rpm}"));
    }

    /// <summary>
    /// With M111 P17 S1, a homing move logs the ScheduleMove packet the motion engine hands the
    /// controller: the move, its flags, and each driver with its steps and the input that stops it
    /// </summary>
    /// <remarks>
    /// In RRF the main board builds the movement messages itself and does not print them under
    /// M111 P17. In DSF the controller builds them from this packet, which is the last point DSF sees
    /// the move, so DSF prints the packet instead
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task CanDebugLogsTheScheduledMove()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, XEndstop).StartRelativeAsync();
        await bench.Host.ExecuteCodeAsync("M111 P17 S1");

        uint moveId = await HomeXAsync(bench);
        ScheduledMove move = bench.CanMaster.ScheduledMoves().First(move => move.MoveId == moveId);
        ScheduleMoveDriver x = move.DriverFor(Machines.DriverBoard, Machines.XDriver)!.Value;

        // The native lines travel through the event ring, which the dispatcher drains on its own thread
        string driverLine = $"ScheduleMove {moveId} driver ";
        await bench.CanMaster.WaitUntilAsync(() => Logged(driverLine).Count > 0, 10_000, "the scheduled move's driver logged");
        List<string> logged = Logged($"ScheduleMove {moveId} ");
        Assert.Multiple(() =>
        {
            Assert.That(logged, Has.One.StartsWith($"ScheduleMove {moveId} at {move.StartTime}: "
                                                    + $"{move.Header.AccelClocks}+{move.Header.SteadyClocks}+{move.Header.DecelClocks} clocks over 250.000mm")
                                       .And.Contains("flags 0x0c endstops last, 1 drivers"),
                        "the move with its start, profile and flags");
            Assert.That(logged, Has.One.EqualTo($"ScheduleMove {moveId} driver {Machines.DriverBoard}.{Machines.XDriver}: steps {x.Steps}, "
                                                + $"stops on board {x.StopOnBoard} input 0x{x.StopOnHandle:x4}, group {x.StopGroup}, "
                                                + $"action {((StopAction)x.StopAction).ToString().ToLowerInvariant()}"),
                        "the X driver with its steps and its endstop");
        });
    }

    /// <summary>Once M111 P17 S0 has turned the CAN flags off again, none of it is logged</summary>
    [Test]
    public async Task NoCanDebugOnceTheFlagsAreCleared()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, XEndstop).StartRelativeAsync();
        await bench.Host.ExecuteCodeAsync("M111 P17 S1");
        await bench.Host.ExecuteCodeAsync("M111 P17 S0");

        await bench.Host.ExecuteCodeAsync($"M950 F0 C\"{FanPort}\"");
        const short rpm = 1234;
        bench.CanMaster.InjectFansReport(Machines.DriverBoard, 0, 0.5f, rpm);
        await bench.Host.WaitForModelAsync(model => model.Fans[0]!.Rpm, rpm, "fans[0].rpm");
        await HomeXAsync(bench);
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(() =>
        {
            Assert.That(Logged("CAN "), Is.Empty);
            Assert.That(Logged("ScheduleMove "), Is.Empty);
        });
    }
}
