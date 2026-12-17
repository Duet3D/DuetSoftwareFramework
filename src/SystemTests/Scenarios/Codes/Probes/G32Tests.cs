using System;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Probes;

/// <summary>G32, running bed.g to probe the bed</summary>
/// <remarks>
/// RRF truth (GCodes2.cpp case 32, 3.7-dev): G32 refuses to start while a feed hold is active, waits for the machine to
/// stand still, lets go of the movement lock so that another input can jog Z during manual probing, and runs sys/bed.g
/// with the code's parameters as param.&lt;letter&gt; (DoFileMacroWithParameters). A missing bed.g is reported as a
/// warning, "Macro file bed.g not found". What bed.g does, probing with G30, belongs to G30
/// </remarks>
[TestFixture]
[GCode("G32")]
public class G32Tests : BenchFixture
{
    /// <summary>A Z probe on the second gpIn input of <see cref="Machines.DriverBoard"/>, with no offsets</summary>
    private static readonly string Probe = $"""
        M558 K0 P8 C"{Expansion.GpioIn(Machines.DriverBoard, 4)}" H1 F300 T1200
        G31 K0 P500 X0 Y0 Z0
        """;

    /// <summary>G32 runs bed.g</summary>
    /// <remarks>
    /// RRF truth: case 32 runs bed.g through DoFileMacroWithParameters. Regression: g32-run-bed-macro, where G32 runs a
    /// bed.g of two G30 probe points. Seen on the emulation bench: G32 answers nothing and bed.g has run once
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task G32RunsBedG()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global ran = 0")
                                             .WithSd(sd => sd.WriteSys("bed.g", "set global.ran = global.ran + 1\n"))
                                             .StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync("G32");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsNotError);
            Assert.That(await bench.Host.GlobalAsync("ran"), Is.EqualTo(1), "bed.g ran once, before G32 answered");
        });
    }

    /// <summary>Without bed.g, G32 warns that the macro is missing</summary>
    /// <remarks>
    /// RRF truth: DoFileMacro with reportMissing reports "Macro file bed.g not found" as a warning. For a code from the
    /// SBC it pushes the warning into that code's response (GCodes.cpp, PushFlag), which is the case DSF stands for. The
    /// emulation bench runs RRF standalone, where the warning goes out as a message of its own and G32 answers nothing.
    /// The check is on the file's name, as the rest of the wording is the macro runner's
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task WithoutBedGG32Warns()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        Assert.That(await bench.Host.ExecuteCodeAsync("G32"), Reply.IsWarning("bed.g"));
    }

    /// <summary>G32 waits for the queued moves to finish before it runs bed.g</summary>
    /// <remarks>
    /// RRF truth: case 32 calls LockCurrentMovementSystemAndWaitForStandstill before running the macro. The timeline is
    /// held so the queued move cannot finish, then let run
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task G32WaitsForStandstillBeforeRunningBedG()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global ran = 0")
                                             .SteppedBy(timeline)
                                             .WithSd(sd => sd.WriteSys("bed.g", "set global.ran = global.ran + 1\n"))
                                             .StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));
        await bench.Host.ExecuteCodeAsync("G1 X10 F600");

        Task<string> g32 = bench.Host.ExecuteCodeAsync("G32");
        await Task.Delay(StandstillWaits.Settle);
        int ranWhileMoving = await bench.Host.GlobalAsync("ran");
        string reply = await timeline.WhileRunningAsync(() => g32);

        Assert.Multiple(async () =>
        {
            Assert.That(ranWhileMoving, Is.Zero, "bed.g did not run while the X move was still to run");
            Assert.That(reply, Reply.IsNotError);
            Assert.That(await bench.Host.GlobalAsync("ran"), Is.EqualTo(1), "bed.g ran once the machine stood still");
        });
    }

    /// <summary>bed.g sees G32's parameters as param.&lt;letter&gt;</summary>
    /// <remarks>
    /// RRF truth: DoFileMacroWithParameters adds each parameter of G32 to the macro's variables (GCodeBuffer::AddParameters).
    /// Seen on the emulation bench: after G32 S5 X10, bed.g had set the globals to 5 and 10
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task BedGSeesG32sParameters()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global s = 0\nglobal x = 0\n")
                                             .WithSd(sd => sd.WriteSys("bed.g", "set global.s = param.S\nset global.x = param.X\n"))
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("G32 S5 X10");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("s"), Is.EqualTo(5));
            Assert.That(await bench.Host.GlobalAsync("x"), Is.EqualTo(10));
        });
    }

    /// <summary>A parameter whose value is not a number, string or expression is refused, and bed.g does not run</summary>
    /// <remarks>
    /// RRF truth: StringParser::AddParameters throws "invalid value for parameter" when a value starts with anything but a
    /// digit, quote, brace, point or sign. Seen on the emulation bench: G32 Xa is "invalid value for parameter ''" and
    /// bed.g does not run. Only the refusal is checked, as the wording is the parser's
    /// </remarks>
    [Test]
    public async Task AnInvalidParameterValueIsRefused()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global ran = 0")
                                             .WithSd(sd => sd.WriteSys("bed.g", "set global.ran = global.ran + 1\n"))
                                             .StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync("G32 Xa");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await bench.Host.GlobalAsync("ran"), Is.Zero, "bed.g did not run");
        });
    }

    /// <summary>In a job, the code after G32 runs once bed.g has finished</summary>
    /// <remarks>RRF truth: the job's input runs bed.g as a macro of its own and goes on with the file when the macro ends</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task InAJobTheCodeAfterG32RunsOnceBedGHasFinished()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global ran = 0\nglobal seen = -1\n")
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("bed.g", "set global.ran = global.ran + 1\n");
                                                 sd.WriteGCode("job.gcode", "G32\nset global.seen = global.ran\n");
                                             })
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.Host.WaitForModelAsync(model => model.Job.LastFileName, "0:/gcodes/job.gcode", "the job to end");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);

        Assert.That(await bench.Host.GlobalAsync("seen"), Is.EqualTo(1), "the line after G32 saw bed.g's effect");
    }

    /// <summary>While bed.g runs, another input can move the machine, as manual probing needs</summary>
    /// <remarks>
    /// RRF truth: case 32 calls UnlockAll before running bed.g, so that another input can jog Z while bed.g waits for a
    /// manual probe. Here bed.g waits in a loop for a global, while Telnet moves X and then sets the global. The emulation
    /// bench sends every step on one channel, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task WhileBedGRunsAnotherInputCanMove()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global started = 0\nglobal hold = true\n")
                                             .WithSd(sd => sd.WriteSys("bed.g", "set global.started = 1\nwhile global.hold && iterations < 100000\n  set global.started = 1\n"))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("G90", DuetAPI.CodeChannel.Telnet);

        Task<string> g32 = bench.Host.ExecuteCodeAsync("G32");
        await bench.Host.WaitForGlobalAsync("started", 1);
        string jog = await bench.Host.ExecuteCodeAsync("G1 X5 F6000", DuetAPI.CodeChannel.Telnet).WaitAsync(TimeSpan.FromSeconds(10));
        await bench.Host.ExecuteCodeAsync("set global.hold = false", DuetAPI.CodeChannel.Telnet);
        string reply = await g32.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Multiple(() =>
        {
            Assert.That(jog, Reply.IsEmpty, "Telnet moved X while bed.g was running");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(5 * Machines.XyStepsPerMm));
            Assert.That(reply, Reply.IsNotError);
        });
    }

    /// <summary>G32 is refused while a feed hold is active, and bed.g does not run</summary>
    /// <remarks>
    /// RRF truth (3.7): case 32 starts with CheckMovementNotHeld, which refuses with "Movement is not allowed while a feed
    /// hold is active" when the code does not come from the job or a macro. The hold comes from an M581.1 K3 trigger. Only
    /// the refusal is checked, not its wording
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task G32IsRefusedDuringAFeedHold()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global hold = false\nglobal ran = 0\n")
                                             .WithSd(sd => sd.WriteSys("bed.g", "set global.ran = global.ran + 1\n"))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581.1 T6 K3 P\"global.hold\" R0");
        await bench.Host.ExecuteCodeAsync("set global.hold = true");
        await Task.Delay(StandstillWaits.Settle);

        string reply = await bench.Host.ExecuteCodeAsync("G32");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await bench.Host.GlobalAsync("ran"), Is.Zero, "bed.g did not run");
        });
    }

    /// <summary>In a macro, G32 waits for a feed hold to be released and then runs bed.g</summary>
    /// <remarks>
    /// RRF truth (3.7): CheckMovementNotHeld answers notFinished rather than an error when the code comes from a macro, so
    /// G32 is tried again until the hold ends. The hold comes from M25.1 and is released by M24 from another input
    /// (GCodes2.cpp case 24, ReleaseFeedHold). The emulation bench sends every step on one channel, so this rests on the
    /// source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task InAMacroG32WaitsForAFeedHoldToBeReleased()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global ran = 0")
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("bed.g", "set global.ran = global.ran + 1\n");
                                                 sd.WriteSys("level.g", "G32\n");
                                             })
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M25.1");

        Task<string> macro = bench.Host.ExecuteCodeAsync("M98 P\"level.g\"");
        await Task.Delay(StandstillWaits.Settle);
        int ranWhileHeld = await bench.Host.GlobalAsync("ran");
        bool finishedWhileHeld = macro.IsCompleted;
        string release = await bench.Host.ExecuteCodeAsync("M24", DuetAPI.CodeChannel.Telnet);
        string reply = await macro.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(async () =>
        {
            Assert.That(ranWhileHeld, Is.Zero, "bed.g did not run while the hold was active");
            Assert.That(finishedWhileHeld, Is.False, "and the macro waited rather than failing");
            Assert.That(release, Reply.IsNotError, "M24 released the hold");
            Assert.That(reply, Reply.IsNotError);
            Assert.That(await bench.Host.GlobalAsync("ran"), Is.EqualTo(1), "bed.g ran once the hold was released");
        });
    }

    /// <summary>In a job, G32 is not refused during a feed hold and runs bed.g</summary>
    /// <remarks>
    /// RRF truth (3.7): CheckMovementNotHeld passes codes from the file being printed (gb.IsFileChannel), so the job's G32
    /// goes on to wait for standstill, which a machine at rest has reached, and runs bed.g. Only bed.g's moves would be
    /// held. The hold comes from M25.1, which is refused inside the job itself, so it is set from the HTTP input before the
    /// job starts. The emulation bench does not run jobs here, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task InAJobG32IsNotRefusedDuringAFeedHold()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global ran = 0\nglobal seen = -1\n")
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("bed.g", "set global.ran = global.ran + 1\n");
                                                 sd.WriteGCode("job.gcode", "G32\nset global.seen = global.ran\n");
                                             })
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M25.1");

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.Host.WaitForGlobalAsync("seen", 1);

        Assert.That(await bench.Host.GlobalAsync("ran"), Is.EqualTo(1), "bed.g ran once although the hold was active");
    }

    /// <summary>A job paused while bed.g runs goes back to its G32 on resuming, and bed.g runs again from its start</summary>
    /// <remarks>
    /// RRF truth: DoFileMacro saves the file position of a macro started straight from the job (SavePrintingFilePosition),
    /// and an asynchronous pause in that macro takes the saved position as the point to resume from and pops the macro
    /// (DoAsynchronousPause), as bed.g cannot be restarted where it stopped. The pause comes from an M581.1 pause trigger
    /// while bed.g waits in a loop for a global. The emulation bench does not run jobs here, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task APauseInBedGResumesAtG32()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed,
                                                   "global ran = 0\nglobal hold = true\nglobal fire = false\nglobal seen = -1\n")
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("bed.g", "set global.ran = global.ran + 1\nwhile global.hold && iterations < 100000\n  set global.seen = -1\n");
                                                 sd.WriteGCode("job.gcode", "G32\nset global.seen = global.ran\n");
                                             })
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581.1 T1 P\"global.fire\" R0");

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.Host.WaitForGlobalAsync("ran", 1);
        await bench.Host.ExecuteCodeAsync("set global.fire = true", DuetAPI.CodeChannel.Telnet);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await bench.Host.ExecuteCodeAsync("set global.fire = false", DuetAPI.CodeChannel.Telnet);
        await bench.Host.ExecuteCodeAsync("set global.hold = false", DuetAPI.CodeChannel.Telnet);
        await bench.Host.ExecuteCodeAsync("M24", DuetAPI.CodeChannel.Telnet);
        await bench.Host.WaitForGlobalAsync("seen", 2);

        Assert.That(await bench.Host.GlobalAsync("ran"), Is.EqualTo(2), "bed.g ran again from its start, and the line after G32 ran after it");
    }

    /// <summary>A job paused by M25 while bed.g runs pauses once bed.g has finished, and does not run it again</summary>
    /// <remarks>
    /// RRF truth: M25 (GCodes2.cpp case 25) defers the pause while the job is in a macro that cannot be restarted, which
    /// bed.g is, and CheckForDeferredPause runs it when the macro ends, before the job's next line. So the job pauses at the
    /// line after G32 and carries on from there. bed.g waits in a loop for a global while M25 is sent. The emulation bench
    /// does not run jobs here, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task M25DuringBedGPausesAfterG32()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global ran = 0\nglobal hold = true\nglobal seen = -1\n")
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("bed.g", "set global.ran = global.ran + 1\nwhile global.hold && iterations < 100000\n  set global.ran = global.ran\n");
                                                 sd.WriteGCode("job.gcode", "G32\nset global.seen = global.ran\n");
                                             })
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.Host.WaitForGlobalAsync("ran", 1);
        string pause = await bench.Host.ExecuteCodeAsync("M25");
        await Task.Delay(StandstillWaits.Settle);
        MachineStatus statusWhileBedGRan = await bench.Host.ReadModelAsync(model => model.State.Status);
        await bench.Host.ExecuteCodeAsync("set global.hold = false");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        int seenWhilePaused = await bench.Host.GlobalAsync("seen");
        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForGlobalAsync("seen", 1);

        Assert.Multiple(async () =>
        {
            Assert.That(pause, Reply.IsNotError);
            Assert.That(statusWhileBedGRan, Is.Not.EqualTo(MachineStatus.Paused), "the pause waited for bed.g to finish");
            Assert.That(seenWhilePaused, Is.EqualTo(-1), "the job paused before the line after G32");
            Assert.That(await bench.Host.GlobalAsync("ran"), Is.EqualTo(1), "resuming did not run bed.g again");
        });
    }

    /// <summary>An error in bed.g ends it there, and G32 reports the error</summary>
    /// <remarks>
    /// RRF truth: an error in a macro aborts the macro and is reported against the code that started it. Seen on the
    /// emulation bench: with a bed.g whose second line reads an unknown variable, G32 is "in file bed.g line 2 column 17:
    /// meta command: unknown variable 'nope'", and the line after it does not run. Only the refusal is checked, as the
    /// wording is the expression parser's
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnErrorInBedGEndsItAndG32ReportsIt()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global ran = 0\nglobal after = 0\n")
                                             .WithSd(sd => sd.WriteSys("bed.g", "set global.ran = 1\necho global.nope\nset global.after = 1\n"))
                                             .StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync("G32");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await bench.Host.GlobalAsync("ran"), Is.EqualTo(1), "bed.g started");
            Assert.That(await bench.Host.GlobalAsync("after"), Is.Zero, "and stopped at the error");
        });
    }

    /// <summary>G32 waits while another input holds the movement lock, and runs bed.g once it lets go</summary>
    /// <remarks>
    /// RRF truth: case 32 calls LockCurrentMovementSystemAndWaitForStandstill, which waits for the lock. G28 takes the
    /// movement lock before running homeall.g and keeps it until homing ends, so G32 from another input waits for that.
    /// homeall.g waits in a loop for a global, which a third input clears. The emulation bench sends every step on one
    /// channel, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task G32WaitsForAnotherInputToReleaseTheMovementLock()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, "global ran = 0\nglobal homing = 0\nglobal hold = true\n")
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("homeall.g", "set global.homing = 1\nwhile global.hold && iterations < 100000\n  set global.homing = 1\nG92 X0 Y0 Z0\n");
                                                 sd.WriteSys("bed.g", "set global.ran = global.ran + 1\n");
                                             })
                                             .StartAsync();

        Task<string> homing = bench.Host.ExecuteCodeAsync("G28", DuetAPI.CodeChannel.Telnet);
        await bench.Host.WaitForGlobalAsync("homing", 1);
        Task<string> g32 = bench.Host.ExecuteCodeAsync("G32");
        await Task.Delay(StandstillWaits.Settle);
        int ranWhileHoming = await bench.Host.GlobalAsync("ran");
        await bench.Host.ExecuteCodeAsync("set global.hold = false", DuetAPI.CodeChannel.USB);
        string homed = await homing.WaitAsync(TimeSpan.FromSeconds(20));
        string reply = await g32.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Multiple(async () =>
        {
            Assert.That(ranWhileHoming, Is.Zero, "bed.g did not run while G28 held the movement lock");
            Assert.That(homed, Reply.IsNotError);
            Assert.That(reply, Reply.IsNotError);
            Assert.That(await bench.Host.GlobalAsync("ran"), Is.EqualTo(1), "bed.g ran once homing had ended");
        });
    }

    /// <summary>A bed.g of G30 probe points with S-1 reports the heights it recorded</summary>
    /// <remarks>
    /// RRF truth: bed.g's G30 P lines record a height per point, and the last with S-1 reports them as "G32 bed probe
    /// heights: ..." without calibrating (G30Tests covers G30 itself). Here the heights are given, so nothing is probed.
    /// Regression: g32-run-bed-macro, a bed.g of two G30 points ending in S-1. Seen on the emulation bench: G32 answers
    /// "G32 bed probe heights: 0.300 -0.200, mean 0.050, deviation from mean 0.250"
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ABedGOfProbePointsReportsTheHeights()
    {
        const string report = "G32 bed probe heights: 0.300 -0.200, mean 0.050, deviation from mean 0.250";
        await using Bench bench = await Bench.With(Machines.Xyz, Probe, Machines.Xyz.Homed)
                                             .WithSd(sd => sd.WriteSys("bed.g", "G30 P0 X10 Y20 Z0.3\nG30 P1 X30 Y40 Z-0.2 S-1\n"))
                                             .StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("G32"), Reply.IsSuccess(report));
    }
}
