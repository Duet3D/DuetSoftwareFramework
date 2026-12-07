using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using DuetControlServer.Heat;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetAPI.ObjectModel;
using NUnit.Framework;
using SpindleManager = DuetControlServer.Spindles.SpindleManager;

namespace SystemTests.Scenarios.Codes.Spindles;

/// <summary>M3, M4 and M5, driving a spindle</summary>
[TestFixture]
[GCode("M3", "M4", "M5")]
public class M3M4M5Tests : BenchFixture
{
    /// <summary>Spindle 0 on board 1, then CNC mode so M3/M4/M5 have spindle semantics</summary>
    private static readonly string SpindleCncConfig = $"""
        M950 R0 C"{Expansion.Out(Machines.DriverBoard, 6)}"
        M453
        """;

    /// <summary>A second spindle, on its own output of board 1</summary>
    private static readonly string SecondSpindle = $"M950 R1 C\"{Expansion.Out(Machines.DriverBoard, 7)}\"";

    /// <summary>Tool 0 driving spindle 0, selected</summary>
    private const string CutterSelected = "M563 P0 S\"Cutter\" R0\nT0";

    /// <summary>The job file the job scenarios run</summary>
    private const string JobFile = "0:/gcodes/job.gcode";

    /// <summary>
    /// In CNC mode M3 runs the spindle forward, M4 reverse, and M5 stops it; M3 without P and
    /// without a spindle tool is refused
    /// </summary>
    /// <remarks>
    /// The M3/M4/M5 cases in GCodes2.cpp: S sets the configured RPM (spindles[].active), the state
    /// change propagates the RPM to spindles[].current (Spindle::SetState and Spindle::SetRpm),
    /// and M5 zeroes current while active keeps the configured value. Spindle 0 has only a PWM
    /// port, so Spindle::SetRpm writes that one port, mapping the default 60 to 10000 RPM range
    /// onto 0 to 1 and writing the idle PWM when stopped
    /// </remarks>
    [Test]
    public async Task SpindleControlCodesDriveSpindleState()
    {
        await using Bench bench = await Bench.StartAsync(SpindleCncConfig);
        DcsTestHost host = bench.Host;

        Assert.That(await host.ExecuteCodeAsync("M3 P0 S5000"), Reply.IsEmpty);
        Spindle? spindle = await host.ReadModelAsync(model => model.Spindles[0]);
        Assert.Multiple(() =>
        {
            Assert.That(spindle!.State, Is.EqualTo(SpindleState.Forward), "M3 sets spindles[0].state to forward (RRF GCodes2.cpp M3 case)");
            Assert.That(spindle!.Active, Is.EqualTo(5000), "M3 S sets spindles[0].active (RRF Spindle::SetConfiguredRpm)");
            Assert.That(spindle!.Current, Is.EqualTo(5000), "the state change applies the RPM to spindles[0].current (RRF Spindle::SetRpm)");
            Assert.That(Writes(bench), Is.EqualTo(new[] { Write(PwmPort, DefaultRangePwm(5000)) }), "the PWM port turns at 5000 RPM");
        });

        bench.CanMaster.ClearCapture();
        Assert.That(await host.ExecuteCodeAsync("M4 P0 S6000"), Reply.IsEmpty);
        spindle = await host.ReadModelAsync(model => model.Spindles[0]);
        Assert.Multiple(() =>
        {
            Assert.That(spindle!.State, Is.EqualTo(SpindleState.Reverse), "M4 sets spindles[0].state to reverse (RRF GCodes2.cpp M4 case)");
            Assert.That(spindle!.Active, Is.EqualTo(6000), "M4 S sets spindles[0].active (RRF Spindle::SetConfiguredRpm)");
            Assert.That(spindle!.Current, Is.EqualTo(6000), "the state change applies the RPM to spindles[0].current (RRF Spindle::SetRpm)");
            Assert.That(Writes(bench), Is.EqualTo(new[] { Write(PwmPort, DefaultRangePwm(6000)) }), "the PWM port turns at 6000 RPM");
        });

        bench.CanMaster.ClearCapture();
        Assert.That(await host.ExecuteCodeAsync("M5"), Reply.IsEmpty);
        spindle = await host.ReadModelAsync(model => model.Spindles[0]);
        Assert.Multiple(() =>
        {
            Assert.That(spindle!.State, Is.EqualTo(SpindleState.Stopped), "M5 without P stops every configured spindle (RRF GCodes2.cpp M5 case)");
            Assert.That(spindle!.Current, Is.EqualTo(0), "a stopped spindle's current RPM is 0 (RRF Spindle::SetRpm)");
            Assert.That(spindle!.Active, Is.EqualTo(6000), "M5 keeps the configured RPM in spindles[0].active (RRF Spindle::SetState)");
            Assert.That(Writes(bench), Is.EqualTo(new[] { Write(PwmPort, SpindleManager.DefaultIdlePwm) }), "the PWM port goes to the idle PWM");
        });

        bench.CanMaster.ClearCapture();
        string reply = await host.ExecuteCodeAsync("M3 S5000");
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError("No P parameter and no active tool with spindle"),
                        "M3 without P and without a spindle tool is refused (RRF GCodes2.cpp M3 case)");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "and drives nothing");
        });
    }

    /// <summary>Without M453 the machine is in FFF mode, where M3, M4 and M5 drive a spindle exactly as in CNC mode</summary>
    /// <remarks>GCodes2.cpp cases 3, 4 and 5 branch only on <c>machineType == MachineType::laser</c></remarks>
    [Test]
    public async Task InFffModeTheCodesDriveASpindleAsInCncMode()
    {
        await using Bench bench = await Bench.StartAsync(ThreePortSpindle(0, mode: string.Empty));
        DcsTestHost host = bench.Host;
        Assert.That(await host.ReadModelAsync(model => model.State.MachineMode), Is.EqualTo(MachineMode.FFF));

        Assert.That(await host.ExecuteCodeAsync("M3 P0 S6000"), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => model.Spindles[0]!.State), Is.EqualTo(SpindleState.Forward));
            Assert.That(await host.ReadModelAsync(model => model.Spindles[0]!.Current), Is.EqualTo(6000));
            Assert.That(Writes(bench), Is.EqualTo(new[] { Write(ReversePort, 0.0f), Write(PwmPort, 0.5f), Write(OnOffPort, 1.0f) }));
        });

        bench.CanMaster.ClearCapture();
        Assert.That(await host.ExecuteCodeAsync("M4 P0"), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => model.Spindles[0]!.State), Is.EqualTo(SpindleState.Reverse));
            Assert.That(Writes(bench), Is.EqualTo(new[] { Write(ReversePort, 1.0f), Write(PwmPort, 0.5f), Write(OnOffPort, 1.0f) }));
        });

        bench.CanMaster.ClearCapture();
        Assert.That(await host.ExecuteCodeAsync("M5"), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => model.Spindles[0]!.State), Is.EqualTo(SpindleState.Stopped));
            Assert.That(await host.ReadModelAsync(model => model.Spindles[0]!.Current), Is.EqualTo(0));
            Assert.That(Writes(bench), Is.EqualTo(new[] { Write(OnOffPort, 0.0f), Write(ReversePort, 0.0f), Write(PwmPort, 0.0f) }));
        });
    }

    /// <summary>
    /// A tool with a spindle: selecting it stops the spindle, M3 S drives it and records the RPM
    /// on the tool, M568 F changes the RPM, and deselecting stops the spindle again
    /// </summary>
    /// <remarks>
    /// GCodes::ManageTool R attaches the spindle; Tool::Activate and Tool::Standby stop it on
    /// select and deselect (Tool.cpp, following NIST M6); the M3 case calls Tool::SetSpindleRpm
    /// for the current tool, which sets tools[].spindleRpm and the spindle's configured RPM; M568 F
    /// goes through the same Tool::SetSpindleRpm (GCodes::SetOrReportOffsets code 568)
    /// </remarks>
    [Test]
    public async Task SpindleToolSelectionAndRpm()
    {
        await using Bench bench = await Bench.StartAsync(SpindleCncConfig + "\nM563 P0 S\"Cutter\" R0\n");
        DcsTestHost host = bench.Host;

        Assert.That(await host.ReadModelAsync(model => model.Tools[0]!.Spindle), Is.EqualTo(0), "M563 R0 sets tools[0].spindle (RRF GCodes::ManageTool)");

        await host.ExecuteCodeAsync("T0");
        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => model.Spindles[0]!.State), Is.EqualTo(SpindleState.Stopped), "selecting a spindle tool stops the spindle (RRF Tool::Activate)");
            Assert.That(await host.ReadModelAsync(model => model.Spindles[0]!.Active), Is.EqualTo(0), "selecting restores the tool's configured RPM, still 0 (RRF Tool::Activate)");
        });

        await host.ExecuteCodeAsync("M3 S5000");
        Spindle? spindle = await host.ReadModelAsync(model => model.Spindles[0]);
        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => model.Tools[0]!.SpindleRpm), Is.EqualTo(5000), "M3 S on the current tool sets tools[0].spindleRpm (RRF Tool::SetSpindleRpm)");
            Assert.That(spindle!.Active, Is.EqualTo(5000), "the tool RPM reaches spindles[0].active (RRF Spindle::SetConfiguredRpm)");
            Assert.That(spindle!.State, Is.EqualTo(SpindleState.Forward), "M3 runs the spindle forward (RRF GCodes2.cpp M3 case)");
            Assert.That(spindle!.Current, Is.EqualTo(5000), "the running spindle turns at the set RPM (RRF Spindle::SetRpm)");
        });

        await host.ExecuteCodeAsync("M568 P0 F3000");
        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => model.Tools[0]!.SpindleRpm), Is.EqualTo(3000), "M568 F sets tools[0].spindleRpm (RRF SetOrReportOffsets code 568)");
            Assert.That(await host.ReadModelAsync(model => model.Spindles[0]!.Active), Is.EqualTo(3000), "M568 F on the current tool updates spindles[0].active (RRF Tool::SetSpindleRpm)");
            Assert.That(await host.ReadModelAsync(model => model.Spindles[0]!.Current), Is.EqualTo(3000), "the running spindle follows the new RPM (RRF Spindle::SetConfiguredRpm with updateCurrentRpm)");
        });

        await host.ExecuteCodeAsync("T-1");
        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => model.Spindles[0]!.State), Is.EqualTo(SpindleState.Stopped), "deselecting a spindle tool stops the spindle (RRF Tool::Standby)");
            Assert.That(await host.ReadModelAsync(model => model.Spindles[0]!.Current), Is.EqualTo(0), "a stopped spindle's current RPM is 0 (RRF Spindle::SetRpm)");
            Assert.That(await host.ReadModelAsync(model => model.Tools[0]!.SpindleRpm), Is.EqualTo(3000), "the tool keeps its RPM for the next selection (RRF Tool::Standby)");
        });
    }

    /// <summary>M3 or M4 with S, and a speed outside the default 60 to 10000 RPM range of the current tool's spindle</summary>
    private static readonly object[] OutOfRangeToolSpeeds =
    [
        new object[] { "M3", SpindleManager.DefaultMinRpm - 1 },
        new object[] { "M3", SpindleManager.DefaultMaxRpm + 1 },
        new object[] { "M4", SpindleManager.DefaultMinRpm - 1 },
        new object[] { "M4", SpindleManager.DefaultMaxRpm + 1 },
    ];

    /// <summary>
    /// A speed outside the range of the current tool's spindle is refused, and the spindle is not
    /// started: neither the tool nor the spindle takes the speed, and no output is written
    /// </summary>
    /// <remarks>
    /// The M3 case passes S for the current tool's spindle to Tool::SetSpindleRpm, which throws
    /// "Requested spindle RPM out of range" when Spindle::IsValidRpm fails, before the M3 case
    /// reaches Spindle::SetState. A spindle that is not the tool's is not checked: see
    /// <see cref="ASpeedOutsideTheRangeIsLimitedToIt"/>
    /// </remarks>
    [TestCaseSource(nameof(OutOfRangeToolSpeeds))]
    public async Task AnOutOfRangeSpeedForTheToolsSpindleIsRefused(string code, int rpm)
    {
        await using Bench bench = await Bench.StartAsync(SpindleCncConfig, CutterSelected);

        string reply = await bench.Host.ExecuteCodeAsync(string.Create(CultureInfo.InvariantCulture, $"{code} S{rpm}"));
        Spindle? spindle = await bench.Host.ReadModelAsync(model => model.Spindles[0]);
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("Requested spindle RPM out of range"));
            Assert.That(spindle!.State, Is.EqualTo(SpindleState.Stopped), "the spindle is not started");
            Assert.That(spindle!.Active, Is.EqualTo(0), "spindles[0].active keeps its speed");
            Assert.That(spindle!.Current, Is.EqualTo(0));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Tools[0]!.SpindleRpm), Is.EqualTo(0), "tools[0].spindleRpm keeps its speed");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }

    /// <summary>
    /// M3 S0 on the current tool's spindle stops its outputs but leaves it in the forward state at
    /// speed 0, and the tool's speed becomes 0
    /// </summary>
    /// <remarks>
    /// Tool::SetSpindleRpm with 0 sets the tool's RPM to 0 and calls Spindle::SetState(stopped),
    /// then SetConfiguredRpm(0); the M3 case then calls Spindle::SetState(forward), whose
    /// Spindle::SetRpm(0) writes the stopped outputs a second time and leaves currentRpm at 0
    /// </remarks>
    [Test]
    public async Task M3S0OnTheToolsSpindleStopsItsOutputsInTheForwardState()
    {
        await using Bench bench = await Bench.StartAsync(ThreePortSpindle(0), CutterSelected);
        Assert.That(await bench.Host.ExecuteCodeAsync("M3 S6000"), Reply.IsEmpty);

        bench.CanMaster.ClearCapture();
        Assert.That(await bench.Host.ExecuteCodeAsync("M3 S0"), Reply.IsEmpty);
        Spindle? spindle = await bench.Host.ReadModelAsync(model => model.Spindles[0]);
        (byte, int, bool, float)[] stop = [Write(OnOffPort, 0.0f), Write(ReversePort, 0.0f), Write(PwmPort, 0.0f)];
        Assert.Multiple(async () =>
        {
            Assert.That(spindle!.State, Is.EqualTo(SpindleState.Forward), "spindles[0].state is forward (the M3 case's Spindle::SetState)");
            Assert.That(spindle!.Active, Is.EqualTo(0), "spindles[0].active is 0 (Tool::SetSpindleRpm)");
            Assert.That(spindle!.Current, Is.EqualTo(0), "and spindles[0].current 0 (Spindle::SetRpm)");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Tools[0]!.SpindleRpm), Is.EqualTo(0), "tools[0].spindleRpm is 0");
            Assert.That(Writes(bench), Is.EqualTo(stop.Concat(stop).ToArray()),
                        "the outputs are written stopped by Tool::SetSpindleRpm and again by Spindle::SetState(forward)");
        });
    }

    /// <summary>M3 P naming a spindle that is not the current tool's runs that spindle and leaves the tool's speed alone</summary>
    /// <remarks>
    /// The M3 case calls Tool::SetSpindleRpm only when the slot is the current tool's spindle, and
    /// otherwise Spindle::SetConfiguredRpm on the named spindle
    /// </remarks>
    [Test]
    public async Task M3NamingAnotherSpindleLeavesTheToolsSpeed()
    {
        await using Bench bench = await Bench.StartAsync(SpindleCncConfig, SecondSpindle, CutterSelected);

        Assert.That(await bench.Host.ExecuteCodeAsync("M3 P1 S7000"), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Tools[0]!.SpindleRpm), Is.EqualTo(0), "tools[0].spindleRpm is unchanged");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.State), Is.EqualTo(SpindleState.Stopped), "the tool's spindle stays stopped");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Active), Is.EqualTo(0));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[1]!.State), Is.EqualTo(SpindleState.Forward));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[1]!.Active), Is.EqualTo(7000));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[1]!.Current), Is.EqualTo(7000));
            Assert.That(Writes(bench), Is.EqualTo(new[] { Write(SecondSpindlePwmPort, DefaultRangePwm(7000)) }), "only spindle 1's output is written");
        });
    }

    /// <summary>M3 or M4 without S, and the state it leaves the tool's spindle in</summary>
    private static readonly object[] CodesWithoutS =
    [
        new object[] { "M3", SpindleState.Forward },
        new object[] { "M4", SpindleState.Reverse },
    ];

    /// <summary>M3 or M4 without S or P runs the current tool's spindle at the tool's speed</summary>
    /// <remarks>
    /// Tool::Activate restores the tool's RPM to the spindle with Spindle::SetConfiguredRpm, and the
    /// M3 case without S calls Spindle::SetState, which runs at the configured RPM
    /// </remarks>
    [TestCaseSource(nameof(CodesWithoutS))]
    public async Task WithoutSTheToolsSpindleRunsAtTheToolsSpeed(string code, SpindleState state)
    {
        const int toolRpm = 4000;
        await using Bench bench = await Bench.StartAsync(SpindleCncConfig, $"M563 P0 S\"Cutter\" R0\nM568 P0 F{toolRpm}\nT0");
        Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Active), Is.EqualTo(toolRpm), "selecting the tool restored its speed");

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsEmpty);
        Spindle? spindle = await bench.Host.ReadModelAsync(model => model.Spindles[0]);
        Assert.Multiple(() =>
        {
            Assert.That(spindle!.State, Is.EqualTo(state));
            Assert.That(spindle!.Current, Is.EqualTo(toolRpm));
            Assert.That(Writes(bench), Is.EqualTo(new[] { Write(PwmPort, DefaultRangePwm(toolRpm)) }));
        });
    }

    /// <summary>M5 without P while a spindle tool is selected stops only that tool's spindle</summary>
    /// <remarks>The M5 case takes the current tool's spindle when there is no P, and stops every spindle only when there is neither</remarks>
    [Test]
    public async Task M5WithASpindleToolStopsOnlyItsSpindle()
    {
        await using Bench bench = await Bench.StartAsync(SpindleCncConfig, SecondSpindle, CutterSelected);
        await bench.Host.ExecuteCodeAsync("M3 P1 S7000");
        await bench.Host.ExecuteCodeAsync("M3 S5000");

        bench.CanMaster.ClearCapture();
        Assert.That(await bench.Host.ExecuteCodeAsync("M5"), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.State), Is.EqualTo(SpindleState.Stopped), "the tool's spindle stops");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[1]!.State), Is.EqualTo(SpindleState.Forward), "spindle 1 keeps running");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[1]!.Current), Is.EqualTo(7000));
            Assert.That(Writes(bench), Is.EqualTo(new[] { Write(PwmPort, SpindleManager.DefaultIdlePwm) }), "only spindle 0's output is written");
        });
    }

    /// <summary>M5 P naming a spindle that is not configured does nothing</summary>
    /// <remarks>The M5 case sets the state only when <c>GetState() != SpindleState::unconfigured</c></remarks>
    [Test]
    public async Task M5OnAnUnconfiguredSpindleDoesNothing()
    {
        await using Bench bench = await Bench.StartAsync(SpindleCncConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M5 P1"), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles.ElementAtOrDefault(1)?.State ?? SpindleState.Unconfigured),
                        Is.EqualTo(SpindleState.Unconfigured));
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }

    /// <summary>
    /// M3 P naming a spindle that is not configured sets its state and speeds, with RRF's default
    /// range, and writes nothing since it has no ports
    /// </summary>
    /// <remarks>
    /// The M3 case calls Spindle::SetConfiguredRpm and Spindle::SetState on the spindle whatever its
    /// state; Spindle::SetRpm limits the speed to the constructor's default range and writes to
    /// ports that are not valid, which does nothing
    /// </remarks>
    [Test]
    public async Task M3OnAnUnconfiguredSpindleSetsItsState()
    {
        await using Bench bench = await Bench.StartAsync(SpindleCncConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M3 P1 S5000"), Reply.IsEmpty);
        Spindle? spindle = await bench.Host.ReadModelAsync(model => model.Spindles.ElementAtOrDefault(1));
        Assert.Multiple(() =>
        {
            Assert.That(spindle?.State, Is.EqualTo(SpindleState.Forward));
            Assert.That(spindle?.Active, Is.EqualTo(5000));
            Assert.That(spindle?.Current, Is.EqualTo(5000));
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }

    /// <summary>
    /// A board that refuses one of a spindle's writes fails the code with its error, and the
    /// spindle's later outputs are not written
    /// </summary>
    /// <remarks>
    /// RRF drives a spindle only through local ports (Spindle's PwmPort members), so it has no remote
    /// write to refuse; DSF's spindle ports are on expansion boards, and SpindleManager.DriveAsync
    /// stops at the first refused port so that the on/off output is never turned on after a
    /// direction or speed write failed
    /// </remarks>
    [Test]
    public async Task ABoardRefusingASpindleWriteFailsTheCode()
    {
        const string refusal = "output is not configured";
        await using Bench bench = await Bench.StartAsync(ThreePortSpindle(0));
        bench.CanMaster.ReportWith<CanMessageWriteGpio>(refusal, CodeResult.Error);

        string reply = await bench.Host.ExecuteCodeAsync("M3 P0 S6000");
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(refusal));
            Assert.That(Writes(bench), Is.EqualTo(new[] { Write(ReversePort, 0.0f) }), "nothing is written after the refused direction output");
        });
    }

    /// <summary>The code a job runs between two moves, whether the spindle is running before the job, and the state it leaves</summary>
    private static readonly object[] DeferredCodes =
    [
        new object[] { "M3 P0 S5000", false, SpindleState.Forward },
        new object[] { "M4 P0 S5000", false, SpindleState.Reverse },
        new object[] { "M5 P0", true, SpindleState.Stopped },
    ];

    /// <summary>
    /// M3, M4 and M5 in a job take effect when the moves before them have been made, without
    /// holding up the moves after them
    /// </summary>
    /// <remarks>
    /// GCodeQueue::ShouldQueueCode queues M3, M4 and M5 outside laser mode, so the file's spindle
    /// changes are synchronised with its motion
    /// </remarks>
    [TestCaseSource(nameof(DeferredCodes))]
    public async Task InAJobTheCodesWaitForTheMovesBeforeThem(string code, bool runningBefore, SpindleState after)
    {
        const double moveLength = 20.0, positionLag = 1.0;
        SpindleState before = runningBefore ? SpindleState.Forward : SpindleState.Stopped;
        string job = string.Create(CultureInfo.InvariantCulture, $"G91\nG1 X{moveLength} F600\n{code}\nG1 X{moveLength} F600\nG90\n");
        ConfigPart[] running = runningBefore ? ["M3 P0 S5000"] : [];
        await using Bench bench = await Bench.With([Machines.Xye, SpindleCncConfig, .. running, Machines.Xye.Homed])
                                             .WithSd(sd => sd.WriteGCode("job.gcode", job))
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync($"M32 \"{JobFile}\"");
        await bench.RunToPositionAsync(axis: 0, position: moveLength / 2);
        Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.State), Is.EqualTo(before),
                    $"{code} has not taken effect half way along the move before it");

        await bench.Host.WaitForModelAsync(model => model.Spindles[0]!.State, after, "spindles[0].state");
        // The reported position trails the machine by up to a model update, hence the margin
        Assert.That(await bench.Host.MachinePositionAsync(0), Is.GreaterThanOrEqualTo(moveLength - positionLag),
                    $"{code} took effect once the move before it was made");

        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.That(await bench.Host.MachinePositionAsync(0), Is.EqualTo(2 * moveLength).Within(1e-3), "the job made the move after it");
    }

    /// <summary>A job that is aborted in CNC mode stops every spindle</summary>
    /// <remarks>GCodes::StopPrint with StopPrintReason::abort stops every spindle when machineType is cnc (GCodes.cpp), reached from the abort command through GCodes::AbortPrint</remarks>
    [Test]
    public async Task AnAbortedJobInCncModeStopsTheSpindles()
    {
        await using Bench bench = await Bench.With(SpindleCncConfig, SecondSpindle)
                                             .WithSd(sd => sd.WriteGCode("job.gcode", "M3 P0 S5000\nM4 P1 S6000\nabort\n"))
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync($"M32 \"{JobFile}\"");
        await bench.Host.WaitForModelAsync(model => model.Job.LastFileAborted, true, "job.lastFileAborted");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.State), Is.EqualTo(SpindleState.Stopped));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Current), Is.EqualTo(0));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[1]!.State), Is.EqualTo(SpindleState.Stopped));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[1]!.Current), Is.EqualTo(0));
            Assert.That(Writes(bench).TakeLast(2), Is.EquivalentTo(new[] { Write(PwmPort, SpindleManager.DefaultIdlePwm), Write(SecondSpindlePwmPort, SpindleManager.DefaultIdlePwm) }),
                        "both spindles' outputs are written stopped");
        });
    }

    /// <summary>A job that is aborted in FFF mode leaves the spindles as they are</summary>
    /// <remarks>GCodes::StopPrint with StopPrintReason::abort stops spindles only when machineType is cnc; its default case does nothing</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnAbortedJobInFffModeLeavesTheSpindles()
    {
        await using Bench bench = await Bench.With($"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 6)}\"")
                                             .WithSd(sd => sd.WriteGCode("job.gcode", "M3 P0 S5000\nabort\n"))
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync($"M32 \"{JobFile}\"");
        await bench.Host.WaitForModelAsync(model => model.Job.LastFileAborted, true, "job.lastFileAborted");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.State), Is.EqualTo(SpindleState.Forward));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Current), Is.EqualTo(5000));
            Assert.That(Writes(bench), Is.EqualTo(new[] { Write(PwmPort, DefaultRangePwm(5000)) }), "only the job's M3 wrote the output");
        });
    }

    /// <summary>
    /// Pausing a job leaves a running spindle running, and resuming does not restore a spindle that
    /// was stopped while paused
    /// </summary>
    /// <remarks>
    /// GCodes::DoPause and the resume sequence (GCodes.cpp) do not touch the spindles, and the
    /// restore point holds no spindle state; stopping and restarting a spindle across a pause is
    /// left to pause.g and resume.g
    /// </remarks>
    [Test]
    public async Task PausingLeavesTheSpindleAndResumingRestoresNothing()
    {
        await using Bench bench = await Bench.With(Machines.Xye, SpindleCncConfig, Machines.Xye.Homed)
                                             .WithSd(sd => sd.WriteGCode("job.gcode", "M3 P0 S5000\n" + JobDriving.FillerMoves(feed: 600)))
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync($"M32 \"{JobFile}\"");
        await bench.Host.WaitForModelAsync(model => model.Spindles[0]!.State, SpindleState.Forward, "spindles[0].state");
        await bench.CanMaster.WaitUntilAsync(() => Writes(bench).Length > 0, what: "the job's M3 writing the spindle output");

        bench.CanMaster.ClearCapture();
        await bench.Host.ExecuteCodeAsync("M25");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.State), Is.EqualTo(SpindleState.Forward), "the pause leaves the spindle running");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Current), Is.EqualTo(5000));
            Assert.That(Writes(bench), Is.Empty, "and does not write its output");
        });

        Assert.That(await bench.Host.ExecuteCodeAsync("M5"), Reply.IsEmpty);
        bench.CanMaster.ClearCapture();
        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.State), Is.EqualTo(SpindleState.Stopped), "resuming does not restart the spindle");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Current), Is.EqualTo(0));
            Assert.That(Writes(bench), Is.Empty, "nor write its output");
        });
    }

    /// <summary>The PWM output of spindle 0, the first of its ports</summary>
    private static int PwmPort => SpindleManager.PortNumberFor(0, 0);

    /// <summary>The on/off (or forward) output of spindle 0</summary>
    private static int OnOffPort => SpindleManager.PortNumberFor(0, 1);

    /// <summary>The direction (or reverse) output of spindle 0</summary>
    private static int ReversePort => SpindleManager.PortNumberFor(0, 2);

    /// <summary>The PWM output of spindle 1</summary>
    private static int SecondSpindlePwmPort => SpindleManager.PortNumberFor(1, 0);

    /// <summary>Spindle 0 with a PWM, on/off and direction port, running 1000 to 11000 RPM, then the machine mode</summary>
    private static string ThreePortSpindle(int type, string mode = "M453")
        => $"M950 R0 C\"{Expansion.Out(Machines.DriverBoard, 4)}+{Expansion.LocalOut(5)}+{Expansion.LocalOut(6)}\" L1000:11000 T{type}\n{mode}";

    /// <summary>The PWM a spindle configured without L or K turns at for a speed (Spindle::SetRpm)</summary>
    private static float DefaultRangePwm(int rpm)
        => (float)(rpm - SpindleManager.DefaultMinRpm) / (SpindleManager.DefaultMaxRpm - SpindleManager.DefaultMinRpm)
           * (SpindleManager.DefaultMaxPwm - SpindleManager.DefaultMinPwm) + SpindleManager.DefaultMinPwm;

    /// <summary>A write of an output of <see cref="Machines.DriverBoard"/>, as <see cref="Writes"/> gives it</summary>
    private static (byte Board, int Port, bool IsServo, float Pwm) Write(int port, float pwm)
        => (Machines.DriverBoard, port, false, MathF.Round(pwm, 3));

    /// <summary>The outputs the spindles' boards were told to write, in order, with the PWM to three places</summary>
    private static (byte Board, int Port, bool IsServo, float Pwm)[] Writes(Bench bench)
        => [.. bench.CanMaster.CanMessages<CanMessageWriteGpio>().Select(m => (m.Board, (int)m.Message.PortNumber, m.Message.IsServo, MathF.Round(m.Message.Pwm, 3)))];

    /// <summary>
    /// Forward sets the direction first, then the speed, then turns the spindle on; reverse sets the
    /// direction output; stopping turns the spindle off before anything else and leaves the idle PWM
    /// </summary>
    /// <remarks>
    /// Spindle::SetRpm: the PWM is the RPM's place in the L range mapped onto the K range, here
    /// (6000 - 1000) / (11000 - 1000) = 0.5
    /// </remarks>
    [Test]
    public async Task AnEnableDirectionSpindleWritesItsPortsInOrder()
    {
        await using Bench bench = await Bench.StartAsync(ThreePortSpindle(0));

        Assert.That(await bench.Host.ExecuteCodeAsync("M3 P0 S6000"), Reply.IsEmpty);
        Assert.That(Writes(bench), Is.EqualTo(new[] { Write(ReversePort, 0.0f), Write(PwmPort, 0.5f), Write(OnOffPort, 1.0f) }));

        bench.CanMaster.ClearCapture();
        Assert.That(await bench.Host.ExecuteCodeAsync("M4 P0"), Reply.IsEmpty, "M4 without S runs at the configured speed");
        Assert.That(Writes(bench), Is.EqualTo(new[] { Write(ReversePort, 1.0f), Write(PwmPort, 0.5f), Write(OnOffPort, 1.0f) }));

        bench.CanMaster.ClearCapture();
        Assert.That(await bench.Host.ExecuteCodeAsync("M5 P0"), Reply.IsEmpty);
        Assert.That(Writes(bench), Is.EqualTo(new[] { Write(OnOffPort, 0.0f), Write(ReversePort, 0.0f), Write(PwmPort, 0.0f) }));
    }

    /// <summary>A forward/reverse spindle turns its forward output off to run in reverse</summary>
    /// <remarks>Spindle::SetRpm: <c>onOffPort.WriteDigital(type != SpindleType::fwdRev)</c> in reverse</remarks>
    [Test]
    public async Task AForwardReverseSpindleRunsInReverseOnItsReverseOutput()
    {
        await using Bench bench = await Bench.StartAsync(ThreePortSpindle(1));

        Assert.That(await bench.Host.ExecuteCodeAsync("M4 P0 S6000"), Reply.IsEmpty);
        Assert.That(Writes(bench), Is.EqualTo(new[] { Write(ReversePort, 1.0f), Write(PwmPort, 0.5f), Write(OnOffPort, 0.0f) }));
    }

    /// <summary>A speed outside the spindle's range turns it at the nearest end of the range, and is kept as asked</summary>
    /// <remarks>Spindle::SetConfiguredRpm keeps the RPM, and Spindle::SetRpm constrains what it turns at</remarks>
    [Test]
    public async Task ASpeedOutsideTheRangeIsLimitedToIt()
    {
        await using Bench bench = await Bench.StartAsync(ThreePortSpindle(0));

        await bench.Host.ExecuteCodeAsync("M3 P0 S20000");
        Spindle? spindle = await bench.Host.ReadModelAsync(model => model.Spindles[0]);
        Assert.Multiple(() =>
        {
            Assert.That(spindle!.Active, Is.EqualTo(20000), "spindles[0].active is what was asked for");
            Assert.That(spindle!.Current, Is.EqualTo(11000), "and spindles[0].current the top of the range");
            Assert.That(Writes(bench), Does.Contain(Write(PwmPort, 1.0f)), "at full PWM");
        });
    }

    /// <summary>A spindle number past MaxSpindles is refused</summary>
    /// <remarks>GCodes2.cpp cases 3, 4 and 5: <c>GetLimitedUIValue('P', MaxSpindles)</c></remarks>
    [TestCase("M3")]
    [TestCase("M4")]
    [TestCase("M5")]
    public async Task ASpindleNumberPastTheLimitIsRefused(string code)
    {
        await using Bench bench = await Bench.StartAsync(SpindleCncConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync($"{code} P{SpindleManager.MaxSpindles} S1000"),
                    Reply.IsError(CodeErrors.ParameterTooHigh('P')));
        Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
    }
}
