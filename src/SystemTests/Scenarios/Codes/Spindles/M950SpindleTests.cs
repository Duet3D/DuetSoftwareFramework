using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using DuetControlServer.Heat;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetAPI.ObjectModel;
using DuetControlServer.Spindles;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Spindles;

/// <summary>M950 R, creating a spindle</summary>
[TestFixture]
[GCode("M950")]
public class M950SpindleTests : BenchFixture
{
    /// <summary>
    /// M950 R creates a spindle with RepRapFirmware's default RPM range, L changes the range, and
    /// the bare form reports the spindle
    /// </summary>
    /// <remarks>
    /// Spindle::Configure (Spindle.cpp): a seen parameter moves the state from unconfigured to
    /// stopped; min/max default to DefaultMinSpindleRpm 60 and DefaultMaxSpindleRpm 10000
    /// (Configuration.h); the reported fields are Spindle's object model table
    /// </remarks>
    [Test]
    public async Task M950CreatesSpindleWithDefaultsAndLimits()
    {
        await using Bench bench = await Bench.StartAsync();
        DcsTestHost host = bench.Host;

        await host.ExecuteCodeAsync($"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 6)}\"");
        Spindle? spindle = await host.ReadModelAsync(model => model.Spindles[0]);
        Assert.Multiple(async () =>
        {
            Assert.That(spindle!.State, Is.EqualTo(SpindleState.Stopped), "M950 R moves the spindle to stopped (RRF Spindle::Configure)");
            Assert.That(spindle!.Active, Is.EqualTo(0), "a new spindle's configured RPM is 0 (RRF Spindle constructor)");
            Assert.That(spindle!.Current, Is.EqualTo(0), "a new spindle's current RPM is 0 (RRF Spindle constructor)");
            Assert.That(spindle!.Min, Is.EqualTo(60), "spindles[0].min defaults to DefaultMinSpindleRpm (RRF Configuration.h)");
            Assert.That(spindle!.Max, Is.EqualTo(10000), "spindles[0].max defaults to DefaultMaxSpindleRpm (RRF Configuration.h)");
        });

        await host.ExecuteCodeAsync("M950 R0 L4000:12000");
        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => model.Spindles[0]!.Min), Is.EqualTo(4000), "M950 L with two values sets spindles[0].min (RRF Spindle::Configure)");
            Assert.That(await host.ReadModelAsync(model => model.Spindles[0]!.Max), Is.EqualTo(12000), "M950 L with two values sets spindles[0].max (RRF Spindle::Configure)");
        });

        string reply = await host.ExecuteCodeAsync("M950 R0");
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsSuccess("Spindle 0"), "bare M950 R reports the spindle (RRF Spindle::Configure)");
            Assert.That(reply, Reply.IsSuccess("rpm min 4000, max 12000"), "the reported range matches the model (RRF Spindle::Configure)");
        });
    }

    /// <summary>
    /// A board that creates a spindle's port but warns about it has its warning reported
    /// </summary>
    /// <remarks>
    /// A spindle is three general-purpose outputs driven together, so each port is created with the
    /// same M950 message a plain output is, and each reply carries a result code. The spindle is
    /// built either way when the board only warned
    /// </remarks>
    [Test]
    public async Task M950RReportsABoardWarningAboutTheSpindlePort()
    {
        await using Bench bench = await Bench.StartAsync();
        bench.CanMaster.ReportWith<CanMessageM950Gpio>("out6 is shared with a fan", CodeResult.Warning);

        string reply = await bench.Host.ExecuteCodeAsync($"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 6)}\"");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsWarning("out6 is shared with a fan"),
                        "the board took the port and warned about it, and the warning is the code's result");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.State),
                        Is.EqualTo(SpindleState.Stopped),
                        "a warning is not a refusal, so the spindle is still created");
        });
    }

    /// <summary>
    /// The spindle of the regression case: a PWM output and an on/off output, a frequency and an RPM
    /// range, read back by the bare form
    /// </summary>
    /// <remarks>
    /// RepRapFirmware refuses a spindle port that is not on the main board
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Hardware/IoPorts.cpp#L75-L90">IoPort::AssignPorts</see>).
    /// In DSF every port is on an expansion board, so the spindle's ports are on the board the first port names, each
    /// created there as an output (rrf-differences.md section 1). The rest is as in RepRapFirmware
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Tools/Spindle.cpp#L48-L117">Spindle::Configure</see>):
    /// the regression reference <c>m950-spindle-on-mainboard</c>, recorded with main board ports, has
    /// <c>spindles[0].frequency</c> 100, <c>.min</c> 1000 and <c>.max</c> 12000, and the report <c>Spindle 0: type
    /// enaDir, enable pin out5, rpm pin out4 frequency 100Hz, rpm min 1000, max 12000</c>
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M950RConfiguresAndReportsASpindle()
    {
        string pwmPort = Expansion.Out(Machines.DriverBoard, 4);
        string enablePort = Expansion.Out(Machines.DriverBoard, 5);
        await using Bench bench = await Bench.StartAsync();

        string created = await bench.Host.ExecuteCodeAsync($"M950 R0 C\"{pwmPort}+{enablePort}\" Q100 L1000:12000");
        Spindle? spindle = await bench.Host.ReadModelAsync(model => model.Spindles[0]);
        var sent = bench.CanMaster.CanMessages<CanMessageM950Gpio>();
        Assert.Multiple(() =>
        {
            Assert.That(created, Reply.IsEmpty);
            Assert.That(spindle?.Frequency, Is.EqualTo(100), "Q sets spindles[0].frequency");
            Assert.That(spindle?.Min, Is.EqualTo(1000), "L's first value sets spindles[0].min");
            Assert.That(spindle?.Max, Is.EqualTo(12000), "and its second spindles[0].max");
            Assert.That(spindle?.Type, Is.EqualTo(SpindleType.EnaDir), "spindles[0].type defaults to enable/direction");
            Assert.That(spindle?.CanReverse, Is.False, "with no direction port it cannot reverse");
            Assert.That(spindle?.State, Is.EqualTo(SpindleState.Stopped));
            Assert.That(sent.Select(m => m.Message.C), Is.EqualTo(new[] { "out4", "out5" }),
                        "each port is claimed on its board as an output");
            Assert.That(sent[0].Message.Q, Is.EqualTo(100), "the PWM output at the spindle's frequency");
        });

        string report = await bench.Host.ExecuteCodeAsync("M950 R0");
        Assert.That(report, Reply.IsSuccess(
            $"Spindle 0: type enaDir, enable pin {enablePort}, rpm pin {pwmPort} frequency 100Hz, rpm min 1000, max 12000"));
    }

    /// <summary>
    /// The board address in front of the first port applies to the ports after it, as it does for
    /// every M950 that takes several ports, and a third port makes the spindle reversible
    /// </summary>
    /// <remarks>
    /// RepRapFirmware requires every spindle port to be on the main board, checking each port's own address
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Hardware/IoPorts.cpp#L75-L90">IoPort::AssignPorts</see>).
    /// DSF puts the spindle's ports on an expansion board, and takes the board in front of the first port for the ports
    /// after it (rrf-differences.md section 1), as <c>M950 F</c> does for a fan's tacho port
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Fans/FansManager.cpp#L117-L137">M950 F</see>)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task TheFirstPortsBoardAppliesToTheOthers()
    {
        await using Bench bench = await Bench.StartAsync();

        await bench.Host.ExecuteCodeAsync($"M950 R1 C\"{Expansion.Out(Machines.DriverBoard, 4)}+{Expansion.LocalOut(5)}+!{Expansion.LocalOut(6)}\"");
        var sent = bench.CanMaster.CanMessages<CanMessageM950Gpio>();
        Assert.Multiple(async () =>
        {
            Assert.That(sent.Select(m => m.Board), Is.All.EqualTo(Machines.DriverBoard), "every port is on the first port's board");
            Assert.That(sent.Select(m => m.Message.C), Is.EqualTo(new[] { "out4", "out5", "!out6" }));
            Assert.That(sent.Select(m => (int?)m.Message.P), Is.EqualTo(new int?[]
            {
                SpindleManager.PortNumberFor(1, 0), SpindleManager.PortNumberFor(1, 1), SpindleManager.PortNumberFor(1, 2)
            }), "numbered from the top of the output range");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[1]!.CanReverse), Is.True,
                        "a direction port makes the spindle reversible");
        });
    }

    /// <summary>
    /// K sets the PWM range in its three forms: the maximum alone, minimum and maximum, and those with
    /// the idle PWM
    /// </summary>
    /// <remarks>Spindle::Configure, the K branch, which clamps each value to 0..1</remarks>
    [TestCase("K0.8", 0.0f, 0.8f, 0.0f)]
    [TestCase("K0.2:0.9", 0.2f, 0.9f, 0.0f)]
    [TestCase("K0.2:0.9:0.1", 0.2f, 0.9f, 0.1f)]
    [TestCase("K-1:2", 0.0f, 1.0f, 0.0f)]
    public async Task M950KSetsThePwmRange(string k, float minPwm, float maxPwm, float idlePwm)
    {
        await using Bench bench = await Bench.StartAsync($"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 4)}\"");

        await bench.Host.ExecuteCodeAsync($"M950 R0 {k}");
        Spindle? spindle = await bench.Host.ReadModelAsync(model => model.Spindles[0]);
        Assert.Multiple(() =>
        {
            Assert.That(spindle?.MinPwm, Is.EqualTo(minPwm).Within(1e-4));
            Assert.That(spindle?.MaxPwm, Is.EqualTo(maxPwm).Within(1e-4));
            Assert.That(spindle?.IdlePwm, Is.EqualTo(idlePwm).Within(1e-4));
        });
    }

    /// <summary>L with one value sets the maximum RPM and puts the minimum back to its default</summary>
    /// <remarks>Spindle::Configure: <c>minRpm = DefaultMinSpindleRpm; maxRpm = rpm[0]</c></remarks>
    [Test]
    public async Task M950LWithOneValueSetsTheMaximum()
    {
        await using Bench bench = await Bench.StartAsync(
            $"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 4)}\" L1000:12000");

        await bench.Host.ExecuteCodeAsync("M950 R0 L24000");
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Min), Is.EqualTo(60));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Max), Is.EqualTo(24000));
        });
    }

    /// <summary>
    /// T1 makes a forward/reverse spindle, which the report names by its forward and reverse ports
    /// </summary>
    /// <remarks>Spindle::Configure: <c>GetLimitedUIValue('T', 2)</c>, and the report's "forward" and "reverse"</remarks>
    [Test]
    public async Task M950TSetsTheSpindleType()
    {
        string pwm = Expansion.Out(Machines.DriverBoard, 4);
        await using Bench bench = await Bench.StartAsync($"M950 R0 C\"{pwm}+{Expansion.LocalOut(5)}+{Expansion.LocalOut(6)}\" T1");

        string report = await bench.Host.ExecuteCodeAsync("M950 R0");
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Type), Is.EqualTo(SpindleType.FwdRev));
            Assert.That(report, Reply.IsSuccess("type fwdRev, forward pin out5, reverse pin out6"));
            Assert.That(await bench.Host.ExecuteCodeAsync("M950 R0 T2"), Reply.IsError(CodeErrors.InvalidEnumValue<SpindleType>('T')));
        });
    }

    /// <summary>A spindle that has not been configured is reported as such</summary>
    [Test]
    public async Task AnUnconfiguredSpindleIsReportedAsSuch()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("M950 R1"), Reply.IsSuccess("Spindle 1 is not configured"));
    }

    /// <summary>A spindle number past MaxSpindles is refused before the port is looked at</summary>
    /// <remarks>
    /// Platform::ConfigurePort: <c>GetLimitedUIValue('R', MaxSpindles)</c>. The regression reference
    /// error-missing-parameters-spindle-laser records <c>Error: M950: parameter 'R' too high</c>
    /// </remarks>
    [Test]
    public async Task M950RefusesASpindleNumberPastTheLimit()
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync(
            $"M950 R{SpindleManager.MaxSpindles} C\"{Expansion.Out(Machines.DriverBoard, 4)}\"");
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(bench.CanMaster.CanMessages<CanMessageM950Gpio>(), Is.Empty, "and no pin is claimed");
        });
    }

    /// <summary>
    /// A port the board refuses leaves none of the spindle's ports claimed
    /// </summary>
    /// <remarks>IoPort::AssignPorts claims all of the ports or none of them</remarks>
    [Test]
    public async Task ARefusedSpindlePortReleasesTheOthers()
    {
        await using Bench bench = await Bench.StartAsync();
        bench.CanMaster.AnswerWith<CanMessageM950Gpio>(message => message.C == "out5"
            ? (CodeResult.Error, "Pin 1.out5 is not free")
            : (CodeResult.Ok, string.Empty));

        string reply = await bench.Host.ExecuteCodeAsync($"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 4)}+{Expansion.LocalOut(5)}\"");
        var sent = bench.CanMaster.CanMessages<CanMessageM950Gpio>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError("is not free"));
            Assert.That(sent.Select(m => m.Message.C), Is.EqualTo(new[] { "out4", "out5", "nil" }),
                        "the first port is released again once the second is refused");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut.Count(port => port is not null)),
                        Is.Zero, "and no output is left behind");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles.ElementAtOrDefault(0)?.State ?? SpindleState.Unconfigured),
                        Is.EqualTo(SpindleState.Unconfigured), "the spindle is not configured");
        });
    }

    /// <summary>
    /// C"nil" releases a spindle's ports and leaves it configured with none
    /// </summary>
    /// <remarks>
    /// Spindle::Configure assigns the ports with IoPort::AssignPorts, which releases them for "nil", and
    /// a seen C leaves the spindle stopped rather than unconfigured. The regression reference
    /// m950-spindle-on-mainboard shows the result: after its setup's <c>M950 R0 C"nil"</c>,
    /// spindles[0] reports frequency 0, min 60 and max 10000
    /// </remarks>
    [Test]
    public async Task M950RNilReleasesTheSpindlesPorts()
    {
        await using Bench bench = await Bench.StartAsync($"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 4)}+{Expansion.LocalOut(5)}\"");

        string reply = await bench.Host.ExecuteCodeAsync("M950 R0 C\"nil\"");
        var sent = bench.CanMaster.CanMessages<CanMessageM950Gpio>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(sent.Select(m => m.Message.C), Is.EqualTo(new[] { "nil", "nil" }), "both ports are released");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Port), Is.Null, "spindles[0].port is empty");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.State), Is.EqualTo(SpindleState.Stopped));
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut.Count(port => port is not null)), Is.Zero);
        });
    }

    /// <summary>A later port that names a board other than the first port's is refused before anything is claimed</summary>
    /// <remarks>
    /// RepRapFirmware requires every spindle port to be on the main board
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Hardware/IoPorts.cpp#L75-L90">IoPort::AssignPorts</see>).
    /// DSF puts them all on the board the first port names (rrf-differences.md section 1), so a later port that names
    /// another board is refused
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task ASpindlePortOnAnotherBoardIsRefused()
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync(
            $"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 4)}+{Expansion.Out(DriversRig.ClosedLoopBoard, 5)}\"");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError($"is not on board {Machines.DriverBoard}"));
            Assert.That(bench.CanMaster.CanMessages<CanMessageM950Gpio>(), Is.Empty);
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles.ElementAtOrDefault(0)), Is.Null);
        });
    }

    /// <summary>A later port that names board 0 is refused, rather than taken for the first port's board</summary>
    /// <remarks>
    /// RepRapFirmware requires every spindle port to be on the main board
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Hardware/IoPorts.cpp#L75-L90">IoPort::AssignPorts</see>).
    /// In DSF, board 0 is DuetCANMaster, which has no outputs, so the ports go on the board the first port names; a
    /// later port with no board address takes that board, but one that names board 0 is refused
    /// (rrf-differences.md section 1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task ASpindlePortOnBoardZeroIsRefused()
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync(
            $"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 4)}+{Expansion.Out(CanId.MasterAddress, 5)}\"");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError($"is on board {CanId.MasterAddress}"));
            Assert.That(bench.CanMaster.CanMessages<CanMessageM950Gpio>(), Is.Empty, "nothing is claimed");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles.ElementAtOrDefault(0)), Is.Null);
        });
    }

    /// <summary>
    /// New ports release the old ones first, and the spindle keeps the settings it had
    /// </summary>
    /// <remarks>
    /// RepRapFirmware does not report a spindle's ports in the object model
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Tools/Spindle.cpp#L20-L35">the spindle's object model</see>).
    /// DSF records them as <c>spindles[].port</c>, because the object model has to hold enough to recreate the machine
    /// (rrf-differences.md section 3). The rest is as in RepRapFirmware
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Tools/Spindle.cpp#L51-L60">Spindle::Configure</see>):
    /// the old ports are released before the new ones are taken, nothing else of the spindle changes, and the PWM
    /// output keeps the frequency <c>Q</c> gave it
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task NewPortsReplaceTheOldOnesAndKeepTheSettings()
    {
        await using Bench bench = await Bench.StartAsync(
            $"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 4)}+{Expansion.LocalOut(5)}\" Q100 L1000:12000");

        string reply = await bench.Host.ExecuteCodeAsync($"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 7)}\"");
        var sent = bench.CanMaster.CanMessages<CanMessageM950Gpio>();
        Spindle? spindle = await bench.Host.ReadModelAsync(model => model.Spindles[0]);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(sent.Select(m => m.Message.C), Is.EqualTo(new[] { "nil", "nil", "out7" }),
                        "both old ports are released before the new one is claimed");
            Assert.That(sent[2].Message.Q, Is.EqualTo(100), "at the frequency the spindle was given");
            Assert.That(spindle?.Port, Is.EqualTo(Expansion.Out(Machines.DriverBoard, 7)));
            Assert.That(spindle?.Min, Is.EqualTo(1000), "spindles[0].min is kept");
            Assert.That(spindle?.Max, Is.EqualTo(12000), "and spindles[0].max");
            Assert.That(spindle?.Frequency, Is.EqualTo(100), "and spindles[0].frequency");
        });
    }

    /// <summary>Q without C changes the frequency of the spindle's PWM output on its board</summary>
    /// <remarks>Spindle::Configure: <c>pwmPort.SetFrequency(frequency)</c></remarks>
    [Test]
    public async Task M950QChangesThePwmFrequency()
    {
        await using Bench bench = await Bench.StartAsync($"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 4)}\"");

        Assert.That(await bench.Host.ExecuteCodeAsync("M950 R0 Q200"), Reply.IsEmpty);
        (byte board, CanMessageM950Gpio sent) = bench.CanMaster.LastCanMessage<CanMessageM950Gpio>();
        Assert.Multiple(async () =>
        {
            Assert.That(board, Is.EqualTo(Machines.DriverBoard));
            Assert.That(sent.P, Is.EqualTo(SpindleManager.PortNumberFor(0, 0)), "the PWM output");
            Assert.That(sent.Q, Is.EqualTo(200));
            Assert.That(sent.C, Is.Null, "keeps its pin");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Frequency), Is.EqualTo(200));
            Assert.That(await bench.Host.ExecuteCodeAsync("M950 R0"), Reply.IsSuccess("frequency 200Hz"));
        });
    }

    /// <summary>
    /// K with more than three values and L with more than two are refused, and the spindle is left as it was
    /// </summary>
    /// <remarks>
    /// Spindle::Configure reads K into a three-value array and L into a two-value one, and
    /// GCodeBuffer's array readers refuse a longer list with <c>array too long for parameter</c>
    /// </remarks>
    [TestCase("K0.1:0.2:0.3:0.4", 'K')]
    [TestCase("L1000:2000:3000", 'L')]
    public async Task M950RRefusesTooManyValues(string parameter, char letter)
    {
        await using Bench bench = await Bench.StartAsync($"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 4)}\"");

        string reply = await bench.Host.ExecuteCodeAsync($"M950 R0 {parameter}");
        Spindle? spindle = await bench.Host.ReadModelAsync(model => model.Spindles[0]);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.ArrayTooLong(letter)));
            Assert.That(spindle?.MinPwm, Is.EqualTo(SpindleManager.DefaultMinPwm), "spindles[0].minPwm is unchanged");
            Assert.That(spindle?.MaxPwm, Is.EqualTo(SpindleManager.DefaultMaxPwm), "and .maxPwm");
            Assert.That(spindle?.IdlePwm, Is.EqualTo(SpindleManager.DefaultIdlePwm), "and .idlePwm");
            Assert.That(spindle?.Min, Is.EqualTo(SpindleManager.DefaultMinRpm), "and .min");
            Assert.That(spindle?.Max, Is.EqualTo(SpindleManager.DefaultMaxRpm), "and .max");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }

    /// <summary>
    /// A T that names no spindle type is refused before the ports are touched, so a C in the same code
    /// changes nothing
    /// </summary>
    /// <remarks>
    /// RepRapFirmware moves the spindle to the ports <c>C</c> names before it reads <c>T</c>, so a bad <c>T</c> is
    /// refused with the spindle already on its new ports
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Tools/Spindle.cpp#L51-L60">Spindle::Configure</see>,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Tools/Spindle.cpp#L106-L110">T</see>).
    /// DSF reads every parameter before it changes anything, so a refused code changes nothing
    /// (rrf-differences.md section 6.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task ABadSpindleTypeChangesNothing()
    {
        string port = Expansion.Out(Machines.DriverBoard, 4);
        await using Bench bench = await Bench.StartAsync($"M950 R0 C\"{port}\"");

        string reply = await bench.Host.ExecuteCodeAsync($"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 7)}\" T5");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.InvalidEnumValue<SpindleType>('T')));
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "neither the old port is released nor the new one claimed");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Port), Is.EqualTo(port),
                        "spindles[0].port is unchanged");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Type), Is.EqualTo(SpindleType.EnaDir),
                        "and spindles[0].type");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut[SpindleManager.PortNumberFor(0, 0)]?.Port),
                        Is.EqualTo(port), "and the output the port was created as");
        });
    }

    /// <summary>A K or L with too many values is refused before the ports are touched, so a C in the same code changes nothing</summary>
    /// <remarks>
    /// RepRapFirmware moves the spindle to the ports <c>C</c> names before it reads <c>K</c> and <c>L</c>, so too many
    /// values are refused with the spindle already on its new ports
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Tools/Spindle.cpp#L51-L104">Spindle::Configure</see>).
    /// DSF reads every parameter before it changes anything, so a refused code changes nothing
    /// (rrf-differences.md section 6.1)
    /// </remarks>
    [TestCase("K0.1:0.2:0.3:0.4", 'K')]
    [TestCase("L1000:2000:3000", 'L')]
    [RrfDifference]
    public async Task TooManyValuesWithAPortChangeNothing(string parameter, char letter)
    {
        string port = Expansion.Out(Machines.DriverBoard, 4);
        await using Bench bench = await Bench.StartAsync($"M950 R0 C\"{port}\"");

        string reply = await bench.Host.ExecuteCodeAsync($"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 7)}\" {parameter}");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.ArrayTooLong(letter)));
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "neither the old port is released nor the new one claimed");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Port), Is.EqualTo(port), "spindles[0].port is unchanged");
        });
    }

    /// <summary>
    /// A spindle does not take the output a user created under the number its port would have: the
    /// output's pin is not overwritten, the board knows the two by different numbers, and M42 still
    /// drives the output
    /// </summary>
    /// <remarks>
    /// RepRapFirmware keeps a spindle's ports in its Spindle (Spindle.cpp) and the outputs in
    /// gpoutPorts[] (Platform.cpp), so M950 R cannot reach an output. DSF creates a spindle's ports as
    /// outputs numbered down from the top of state.gpOut[] (rrf-differences.md section 1), which must not
    /// take an output M950 P created there
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ASpindleDoesNotTakeAUsersOutput()
    {
        string outputPort = Expansion.Out(Machines.DriverBoard, 5);
        string spindlePort = Expansion.Out(Machines.DriverBoard, 4);
        int outputNumber = SpindleManager.PortNumberFor(0, 0);
        await using Bench bench = await Bench.StartAsync($"M950 P{outputNumber} C\"{outputPort}\"");

        string reply = await bench.Host.ExecuteCodeAsync($"M950 R0 C\"{spindlePort}\"");
        var sent = bench.CanMaster.CanMessages<CanMessageM950Gpio>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(sent.Select(m => m.Message.C), Is.EqualTo(new[] { "out4" }),
                        "the spindle's pin is claimed and the output's is not released");
            Assert.That(sent.Select(m => (int?)m.Message.P), Has.None.EqualTo(outputNumber),
                        "under a number the board does not already know the output's pin by");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut[outputNumber]?.Port), Is.EqualTo(outputPort),
                        "state.gpOut[] keeps the output");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Port), Is.EqualTo(spindlePort));
        });

        bench.CanMaster.ClearCapture();
        Assert.That(await bench.Host.ExecuteCodeAsync($"M42 P{outputNumber} S0.5"), Reply.IsEmpty);
        Assert.That(bench.CanMaster.CanMessages<CanMessageWriteGpio>()
                         .Select(w => (w.Board, (int)w.Message.PortNumber, w.Message.Pwm)),
                    Is.EqualTo(new (byte, int, float)[] { (Machines.DriverBoard, outputNumber, 0.5f) }),
                    "M42 drives the output under the number it was created with");
    }
}
