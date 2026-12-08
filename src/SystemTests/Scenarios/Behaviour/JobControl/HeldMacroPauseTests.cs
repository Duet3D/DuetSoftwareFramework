using System;
using System.Linq;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using NUnit.Framework;

namespace SystemTests.Scenarios.Behaviour.JobControl;

/// <summary>
/// Pauses that stop the job inside a macro and carry on in it after the resume: a pause a restartable
/// macro of the job asks for, M25 in any macro of the job, and the default pause of an event raised while
/// the job is in a macro that cannot be restarted
/// </summary>
/// <remarks>
/// RRF GCodes::DoSynchronousPause (GCodes.cpp) keeps the machine state of the macro. M25 reaches it without
/// the CanRestartMacro check of M226, M600 and M601 (GCodes2.cpp). The event pause is a difference from RRF
/// </remarks>
[TestFixture]
[GCode("M25", "M26", "M98", "M226", "M600", "M601", "M957")]
public class HeldMacroPauseTests : BenchFixture
{
    /// <summary>How long a job that must not read on is given to prove otherwise</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(250);

    /// <summary>Globals that count how far the job and its macros got</summary>
    private const string Progress = """
        global afterPause = 0
        global macroEnd = 0
        global jobAfter = 0
        """;

    /// <summary>A job that calls a macro and has a line to run after it</summary>
    private const string CallingJob = """
        G90
        G1 X20 Y20 F6000
        M98 P"0:/macros/outer.g"
        set global.jobAfter = global.jobAfter + 1
        G1 X10 Y10 F6000
        G60 S3
        """;

    /// <summary>A macro with a code in the middle and something to see on both sides of it</summary>
    private static string MacroAround(string code, string head = "") => $"""
        {head}
        set global.macroRuns = global.macroRuns + 1
        G90
        G1 X50 Y20 F6000
        {code}
        set global.afterPause = global.afterPause + 1
        G1 X50 Y50 F6000
        set global.macroEnd = global.macroEnd + 1
        """;

    private static Task<Bench> StartAsync(string macro, string job = CallingJob, params ConfigPart[] parts)
        => Bench.With([Machines.Xye, JobMacros.Instrumented, Progress, .. parts, Machines.Xye.Homed]).WithSd(sd =>
        {
            sd.WriteMacro("outer.g", macro);
            sd.WriteGCode("job.gcode", job);
        }).StartAsync();

    private static Task<string> StartJobAsync(Bench bench) => bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");

    private static async Task ResumeToTheEndAsync(Bench bench)
    {
        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
    }

    /// <summary>The job is paused inside its macro, with nothing behind the pause run</summary>
    private static Task AssertPausedInMacroAsync(Bench bench, int pauses = 1) => Assert.MultipleAsync(async () =>
    {
        Assert.That(await bench.Host.RestorePointAsync(1), Is.EqualTo((50.0, 20.0)), "the pause point is inside the macro");
        Assert.That(await bench.Host.GlobalAsync("afterPause"), Is.Zero, "the code after the pause has not run");
        Assert.That(await bench.Host.GlobalAsync("pauseRan"), Is.EqualTo(pauses), "pause.g ran");
        Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.Zero, "the job is not out of the macro");
    });

    /// <summary>The macro ran once from start to end and the job finished after it</summary>
    private static Task AssertMacroRanOnceAsync(Bench bench) => Assert.MultipleAsync(async () =>
    {
        Assert.That(await bench.Host.GlobalAsync("macroRuns"), Is.EqualTo(1), "the macro is not run again");
        Assert.That(await bench.Host.GlobalAsync("afterPause"), Is.EqualTo(1), "the code after the pause ran once");
        Assert.That(await bench.Host.GlobalAsync("macroEnd"), Is.EqualTo(1), "the macro ran to its end");
        Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(1), "the job carried on after the macro");
        Assert.That(await bench.Host.GlobalAsync("stopRan"), Is.EqualTo(1), "the job ended normally");
        Assert.That(await bench.Host.RestorePointAsync(3), Is.EqualTo((10.0, 10.0)), "at its final position");
        Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(10 * Machines.XyStepsPerMm), "X steps");
        Assert.That(bench.CanMaster.ScheduledSteps(Machines.YDriver), Is.EqualTo(10 * Machines.XyStepsPerMm), "Y steps");
    });

    /// <summary>A pause the macro asks for lands on its line, and the resume carries on at the next</summary>
    [TestCase("M25", "", TestName = "{m}(M25, plain macro)")]
    [TestCase("M25", "M98 R1", TestName = "{m}(M25, restartable macro)")]
    [TestCase("M226", "M98 R1", TestName = "{m}(M226, restartable macro)")]
    [TestCase("M601", "M98 R1", TestName = "{m}(M601, restartable macro)")]
    public async Task PauseAskedForByTheMacro(string code, string head)
    {
        await using Bench bench = await StartAsync(MacroAround(code, head));

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await AssertPausedInMacroAsync(bench);

        await ResumeToTheEndAsync(bench);
        await AssertMacroRanOnceAsync(bench);
    }

    /// <summary>M600 in a restartable macro runs filament-change.g</summary>
    [Test]
    public async Task M600InARestartableMacro()
    {
        await using Bench bench = await StartAsync(MacroAround("M600", "M98 R1"));

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        Assert.That(await bench.Host.GlobalAsync("filChangeRan"), Is.EqualTo(1));
        await AssertPausedInMacroAsync(bench, pauses: 0);

        await ResumeToTheEndAsync(bench);
        await AssertMacroRanOnceAsync(bench);
    }

    /// <summary>M226, M600 and M601 in a macro that cannot be restarted wait for its end (RRF GCodes2.cpp case 226)</summary>
    [TestCase("M226")]
    [TestCase("M600")]
    [TestCase("M601")]
    public async Task OtherPausesWaitForAPlainMacro(string code)
    {
        await using Bench bench = await StartAsync(MacroAround(code));

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.RestorePointAsync(1), Is.EqualTo((50.0, 50.0)), "the pause follows the macro");
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.Zero, "and precedes the code after it");
        });

        await ResumeToTheEndAsync(bench);
        await AssertMacroRanOnceAsync(bench);
    }

    /// <summary>The pause macro may move and call macros although the macro of the job is held</summary>
    [Test]
    public async Task PauseMacroCallsAMacro()
    {
        await using Bench bench = await StartAsync(MacroAround("M25"), parts: "global nested = 0");
        bench.Host.Sd.WriteMacro("nested.g", "set global.nested = global.nested + 1\nG1 X5 F6000\n");
        bench.Host.Sd.WriteSys("pause.g", "set global.pauseRan = global.pauseRan + 1\nM98 P\"0:/macros/nested.g\"\n");

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        Assert.That(await bench.Host.GlobalAsync("nested"), Is.EqualTo(1));
        await AssertPausedInMacroAsync(bench);

        await ResumeToTheEndAsync(bench);
        await AssertMacroRanOnceAsync(bench);
    }

    /// <summary>A macro that pauses twice is paused twice</summary>
    [Test]
    public async Task PausesTwice()
    {
        await using Bench bench = await StartAsync(MacroAround("M25") + "\nM25\nset global.macroEnd = 2");

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await AssertPausedInMacroAsync(bench);

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForPauseAtAsync(50.0, 50.0);
        Assert.That(await bench.Host.GlobalAsync("macroEnd"), Is.EqualTo(1), "the code after the second M25 has not run");

        await ResumeToTheEndAsync(bench);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("macroEnd"), Is.EqualTo(2));
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(1));
            Assert.That(await bench.Host.GlobalAsync("pauseRan"), Is.EqualTo(2));
        });
    }

    /// <summary>The macro that called the macro that paused is held too, and carries on after it</summary>
    [Test]
    public async Task NestedMacro()
    {
        await using Bench bench = await StartAsync("""
            set global.macroRuns = global.macroRuns + 1
            M98 P"0:/macros/inner.g"
            set global.macroEnd = global.macroEnd + 1
            """);
        bench.Host.Sd.WriteMacro("inner.g", "G90\nG1 X50 Y20 F6000\nM25\nset global.afterPause = global.afterPause + 1\n");

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await AssertPausedInMacroAsync(bench);
        Assert.That(await bench.Host.GlobalAsync("macroEnd"), Is.Zero);

        await ResumeToTheEndAsync(bench);
        await AssertMacroRanOnceAsync(bench);
    }

    /// <summary>A pause on the last line of a macro leaves the job inside it, so nothing after the call runs</summary>
    [Test]
    public async Task PauseOnTheLastLine()
    {
        await using Bench bench = await StartAsync("set global.macroRuns = global.macroRuns + 1\nG90\nG1 X50 Y20 F6000\nM25\n", """
            G90
            M98 P"0:/macros/outer.g"
            if global.macroRuns == 1
                set global.jobAfter = global.jobAfter + 1
            """);

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await AssertPausedInMacroAsync(bench);

        await ResumeToTheEndAsync(bench);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("macroRuns"), Is.EqualTo(1));
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(1));
            Assert.That(await bench.Host.GlobalAsync("stopRan"), Is.EqualTo(1));
        });
    }

    /// <summary>A condition behind the pause is evaluated after the resume</summary>
    [TestCase("if global.resumeRan == 1", TestName = "{m}(if)")]
    [TestCase("while iterations < global.resumeRan", TestName = "{m}(while)")]
    public async Task ConditionBehindThePause(string condition)
    {
        await using Bench bench = await StartAsync($"""
            set global.macroRuns = global.macroRuns + 1
            G90
            G1 X50 Y20 F6000
            M25
            {condition}
                set global.afterPause = global.afterPause + 1
            """);

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await AssertPausedInMacroAsync(bench);

        await ResumeToTheEndAsync(bench);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("afterPause"), Is.EqualTo(1));
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(1));
        });
    }

    /// <summary>The macro keeps its local variables, its loop and its modes across the pause</summary>
    [Test]
    public async Task MacroKeepsItsState()
    {
        await using Bench bench = await StartAsync("""
            set global.macroRuns = global.macroRuns + 1
            var x = 0
            G90
            G1 X50 Y20 F6000
            G91
            while iterations < 3
                set var.x = var.x + 1
                if iterations == 1
                    M25
                G1 X1
            set global.afterPause = var.x
            """);

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        Assert.That(await bench.Host.RestorePointAsync(1), Is.EqualTo((51.0, 20.0)), "one iteration of the loop was made");

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForGlobalAsync("afterPause", 3);
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(10 * Machines.XyStepsPerMm), "X steps");
        Assert.That(await bench.Host.GlobalAsync("macroRuns"), Is.EqualTo(1));
    }

    /// <summary>Cancelling a job that is paused in a macro drops the macro, and another job can run</summary>
    [Test]
    public async Task CancelWhilePausedInAMacro()
    {
        await using Bench bench = await StartAsync(MacroAround("M25"));
        bench.Host.Sd.WriteGCode("second.gcode", "set global.jobAfter = 5\n");

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await bench.Host.ExecuteCodeAsync("M0");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("cancelRan"), Is.EqualTo(1));
            Assert.That(await bench.Host.GlobalAsync("afterPause"), Is.Zero, "the rest of the macro is dropped");
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.Zero);
            Assert.That(await bench.Host.ReadModelAsync(model => model.Inputs[CodeChannel.File]!.StackDepth), Is.Zero, "the macro's level is popped");
        });

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/second.gcode\"");
        await bench.Host.WaitForGlobalAsync("jobAfter", 5);
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
    }

    /// <summary>An abort in the pause macro ends the job, with the macro it was paused in</summary>
    [Test]
    public async Task AbortInThePauseMacro()
    {
        await using Bench bench = await StartAsync(MacroAround("M25"));
        bench.Host.Sd.WriteSys("pause.g", "set global.pauseRan = global.pauseRan + 1\nabort\n");

        await StartJobAsync(bench);
        await bench.Host.WaitForGlobalAsync("pauseRan", 1);
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("afterPause"), Is.Zero, "the rest of the macro is dropped");
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.Zero);
            Assert.That(await bench.Host.ReadModelAsync(model => model.Inputs[CodeChannel.File]!.StackDepth), Is.Zero, "the macro's level is popped");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Job.LastFileAborted), Is.True);
        });
    }

    /// <summary>A macro that is resumed after an event may end the job with M0, and the next job is not held</summary>
    [Test]
    public async Task M0InAMacroAfterAnEventPause()
    {
        await using Bench bench = await StartAsync("set global.macroRuns = global.macroRuns + 1\nG4 P500\nM0\n");
        bench.Host.Sd.WriteGCode("second.gcode", "M98 P\"0:/macros/second.g\"\n");
        bench.Host.Sd.WriteMacro("second.g", "set global.jobAfter = 5\n");

        await StartJobAsync(bench);
        await bench.Host.WaitForGlobalAsync("macroRuns", 1);
        await bench.Host.ExecuteCodeAsync("M957 E\"heater_fault\" D0 B1");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await ResumeToTheEndAsync(bench);
        Assert.That(await bench.Host.GlobalAsync("stopRan"), Is.EqualTo(1));

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/second.gcode\"");
        await bench.Host.WaitForGlobalAsync("jobAfter", 5);
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
    }

    /// <summary>M26 while the job is paused in a macro drops the macro and moves the job</summary>
    [Test]
    public async Task M26WhilePausedInAMacro()
    {
        const string Head = "G90\nM98 P\"0:/macros/outer.g\"\nset global.macroEnd = 5\n";
        await using Bench bench = await StartAsync(MacroAround("M25"), Head + "set global.jobAfter = global.jobAfter + 1\n");

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await bench.Host.ExecuteCodeAsync($"M26 S{Head.Length}");
        Assert.That(await bench.Host.ExecuteCodeAsync("M27"), Reply.IsSuccess($"byte {Head.Length}/"), "the job stands at the offset at once");

        await ResumeToTheEndAsync(bench);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("afterPause"), Is.Zero, "the rest of the macro is dropped");
            Assert.That(await bench.Host.GlobalAsync("macroEnd"), Is.Zero, "nothing before the offset is run");
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(1), "the job carried on at the offset");
        });
    }

    /// <summary>A job that M26 moved out of the macro it is paused in can be cancelled</summary>
    [Test]
    public async Task CancelAfterM26WhilePausedInAMacro()
    {
        await using Bench bench = await StartAsync(MacroAround("M25"));

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await bench.Host.ExecuteCodeAsync("M26 S0");
        await bench.Host.ExecuteCodeAsync("M0");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("cancelRan"), Is.EqualTo(1));
            Assert.That(await bench.Host.GlobalAsync("afterPause"), Is.Zero);
            Assert.That(await bench.Host.GlobalAsync("macroRuns"), Is.EqualTo(1));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Inputs[CodeChannel.File]!.StackDepth), Is.Zero, "the macro's level is popped");
        });
    }

    /// <summary>M26 drops an M600 that waits for the end of the macro with the macro, so a later pause is made</summary>
    [Test]
    public async Task M26DropsTheM600OfTheMacro()
    {
        const string Head = "G90\nM98 P\"0:/macros/outer.g\"\n";
        await using Bench bench = await StartAsync(MacroAround("M600\nM25"),
                                                   Head + "M98 P\"0:/macros/second.g\"\nset global.jobAfter = global.jobAfter + 1\n");
        bench.Host.Sd.WriteMacro("second.g", "set global.macroEnd = 7\nG4 P500\nset global.macroEnd = 8\n");

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await bench.Host.ExecuteCodeAsync($"M26 S{Head.Length}");
        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForGlobalAsync("macroEnd", 7);
        Assert.That(await bench.Host.ExecuteCodeAsync("M25"), Reply.IsEmpty, "the M25 is deferred to the end of the second macro");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("macroEnd"), Is.EqualTo(8));
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.Zero);
            Assert.That(await bench.Host.GlobalAsync("pauseRan"), Is.EqualTo(2));
            Assert.That(await bench.Host.GlobalAsync("filChangeRan"), Is.Zero);
        });

        await ResumeToTheEndAsync(bench);
        Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(1));
    }

    /// <summary>What a macro has behind its M25 to fail at once when the M25 has completed: a line that cannot be parsed, just out of reach of the read-ahead</summary>
    private static readonly string UnreadableOnceThePauseIsMade
        = string.Concat(Enumerable.Repeat("G4 P0\n", new DuetControlServer.Settings().BufferedMacroCodes - 1)) + "G1 X{1\n";

    /// <summary>A macro that fails while the job is paused in it ends, and the job stays paused and carries on behind it</summary>
    /// <param name="after">What the job has behind the macro</param>
    [TestCase("set global.jobAfter = global.jobAfter + 1\n")]
    [TestCase("")]
    public async Task MacroEndsWhileTheJobIsPaused(string after)
    {
        await using Bench bench = await StartAsync($"set global.macroRuns = 1\nG90\nG1 X50 Y20 F6000\nM25\n{UnreadableOnceThePauseIsMade}",
                                                   $"G90\nM98 P\"0:/macros/outer.g\"\n{after}");

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await bench.Host.WaitForModelAsync(model => model.Inputs[CodeChannel.File]!.StackDepth, 0, "the macro has ended");
        await Task.Delay(Settle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.Zero, "the job does not read on");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.Status), Is.EqualTo(MachineStatus.Paused));
        });

        await ResumeToTheEndAsync(bench);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("macroRuns"), Is.EqualTo(1));
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(after.Length > 0 ? 1 : 0));
            Assert.That(await bench.Host.GlobalAsync("stopRan"), Is.EqualTo(1), "the job ended normally");
        });
    }

    /// <summary>An M600 that waits for a macro which fails while the job is paused in it is made when the job is resumed</summary>
    [Test]
    public async Task MacroWithAPendingM600EndsWhileTheJobIsPaused()
    {
        await using Bench bench = await StartAsync($"set global.macroRuns = 1\nG90\nG1 X50 Y20 F6000\nM600\nM25\n{UnreadableOnceThePauseIsMade}");

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await bench.Host.WaitForModelAsync(model => model.Inputs[CodeChannel.File]!.StackDepth, 0, "the macro has ended");

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForGlobalAsync("filChangeRan", 1);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.Zero);

        await ResumeToTheEndAsync(bench);
        Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(1));
    }

    /// <summary>M25 in a tool change macro pauses in it, other inputs can move meanwhile, and the resume ends the tool change</summary>
    /// <remarks>RRF releases the locks of a paused file (GCodes::StartNextGCode)</remarks>
    [Test]
    public async Task PauseInAToolChangeMacro()
    {
        await using Bench bench = await StartAsync("", """
            G90
            G1 X20 Y20 F6000
            T0
            set global.jobAfter = global.jobAfter + 1
            """, "M563 P0 D0\nglobal postRan = 0");
        bench.Host.Sd.WriteSys("tpre0.g", MacroAround("M25"));
        bench.Host.Sd.WriteSys("tpost0.g", "set global.postRan = global.postRan + 1\n");

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await AssertPausedInMacroAsync(bench);
        Assert.That(await bench.Host.ExecuteCodeAsync("G1 X30 F6000"), Reply.IsEmpty, "another input may move");

        await ResumeToTheEndAsync(bench);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("macroEnd"), Is.EqualTo(1), "tpre0.g ran to its end");
            Assert.That(await bench.Host.GlobalAsync("postRan"), Is.EqualTo(1), "tpost0.g ran");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.CurrentTool), Is.Zero, "the tool is selected");
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(1));
        });
    }

    /// <summary>A move that waits for the resume to move the head back is made after the tool change, not before its macro carries on</summary>
    [Test]
    public async Task AMoveDuringTheResumeWaitsForTheToolChange()
    {
        await using Bench bench = await StartAsync("", """
            G90
            G1 X20 Y20 F6000
            T0
            set global.jobAfter = global.jobAfter + 1
            """, "M563 P0 D0");
        bench.Host.Sd.WriteSys("tpre0.g", "set global.macroRuns = 1\nG90\nG1 X50 Y20 F6000\nM25\nG91\nG1 X10\nG60 S3\nG90\n");

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        Task<string> resume = bench.Host.ExecuteCodeAsync("M24", CodeChannel.Telnet);
        await bench.Host.WaitForGlobalAsync("resumeRan", 1);
        await bench.Host.ExecuteCodeAsync("G1 X100 F6000");
        await resume;
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.RestorePointAsync(3), Is.EqualTo((60.0, 20.0)), "the macro carried on at the pause point");
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(1));
        });
    }

    /// <summary>A driver error keeps the pause from moving the machine, whichever request the pause begins with</summary>
    /// <param name="first">Event raised first</param>
    /// <param name="second">Event raised before the macro has come to rest</param>
    [TestCase("heater_fault", "driver_error")]
    [TestCase("driver_error", "heater_fault")]
    public async Task DriverErrorAndAnotherEvent(string first, string second)
    {
        await using Bench bench = await StartAsync(MacroAround("G4 P800"));

        await StartJobAsync(bench);
        await bench.Host.WaitForGlobalAsync("macroRuns", 1);
        await bench.Host.ExecuteCodeAsync($"M957 E\"{first}\" D0 B1");
        await bench.Host.ExecuteCodeAsync($"M957 E\"{second}\" D0 B1");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await AssertPausedInMacroAsync(bench, pauses: 0);

        await ResumeToTheEndAsync(bench);
        await AssertMacroRanOnceAsync(bench);
    }

    /// <summary>A driver error that waits for a tool change keeps the M25 of its macro from moving the machine</summary>
    [Test]
    public async Task DriverErrorBeforeTheM25OfAToolChangeMacro()
    {
        await using Bench bench = await StartAsync("", """
            G90
            T0
            set global.jobAfter = global.jobAfter + 1
            """, "M563 P0 D0");
        bench.Host.Sd.WriteSys("tpre0.g", MacroAround("G4 P800\nM25"));

        await StartJobAsync(bench);
        await bench.Host.WaitForGlobalAsync("macroRuns", 1);
        await bench.Host.ExecuteCodeAsync("M957 E\"driver_error\" D0 B1");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await AssertPausedInMacroAsync(bench, pauses: 0);

        await ResumeToTheEndAsync(bench);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("macroEnd"), Is.EqualTo(1));
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(1), "the pause served both requests");
        });
    }

    /// <summary>An event pauses the job in a plain macro, where the moves queued so far end, and the resume carries on in it</summary>
    /// <remarks>
    /// RepRapFirmware's event pause does not hold a macro that cannot be restarted. If it can drop moves the macro
    /// has queued, they are lost: a move read from a macro has no place in the job file
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodeBuffer/GCodeBuffer.cpp#L1345-L1348">GetJobFilePosition</see>),
    /// so there is nothing to rewind to and the resume reads on in the macro after them
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L1159-L1171">DoAsynchronousPause</see>). If it cannot drop any, it
    /// leaves the macro, and the resume reads the job file again from the <c>M98</c> that called it, which runs
    /// the macro a second time
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L1116-L1140">DoAsynchronousPause</see>,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L3584-L3590">DoFileMacro</see>). Either way codes of a macro not written
    /// to be restarted are skipped or repeated. DSF runs out the queue and holds the macro at its next code
    /// instead. Which of the two RepRapFirmware does in this test has not been checked on the emulation bench
    /// (rrf-differences.md section 7)
    /// </remarks>
    [TestCase("heater_fault", 1)]
    [TestCase("filament_error", 1)]
    [TestCase("driver_error", 0)]
    [RrfDifference]
    public async Task EventInAPlainMacro(string eventName, int pauses)
    {
        await using Bench bench = await StartAsync(MacroAround("G4 P500"));

        await StartJobAsync(bench);
        await bench.Host.WaitForGlobalAsync("macroRuns", 1);
        await bench.Host.ExecuteCodeAsync($"M957 E\"{eventName}\" D0 B1");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await AssertPausedInMacroAsync(bench, pauses);

        await ResumeToTheEndAsync(bench);
        await AssertMacroRanOnceAsync(bench);
    }

    /// <summary>The job carries on reading after a macro an event paused it in, in the loop that called the macro</summary>
    [Test]
    public async Task EventInAMacroCalledInALoop()
    {
        await using Bench bench = await StartAsync("set global.macroRuns = global.macroRuns + 1\nG90\nG4 P300\nset global.macroEnd = global.macroEnd + 1\n", """
            while iterations < 3
                M98 P"0:/macros/outer.g"
                set global.jobAfter = iterations + 1
            G1 X10 Y10 F6000
            G60 S3
            """);

        await StartJobAsync(bench);
        await bench.Host.WaitForGlobalAsync("macroRuns", 2);
        await bench.Host.ExecuteCodeAsync("M957 E\"heater_fault\" D0 B1");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("macroEnd"), Is.EqualTo(1));
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(1));
        });

        await ResumeToTheEndAsync(bench);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("macroRuns"), Is.EqualTo(3));
            Assert.That(await bench.Host.GlobalAsync("macroEnd"), Is.EqualTo(3));
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(3));
            Assert.That(await bench.Host.RestorePointAsync(3), Is.EqualTo((10.0, 10.0)));
        });
    }

    /// <summary>An event in a restartable macro stops the machine at once, and the resume runs the macro again</summary>
    [Test]
    public async Task EventInARestartableMacro()
    {
        await using Bench bench = await StartAsync(MacroAround("G4 P500", "M98 R1"));

        await StartJobAsync(bench);
        await bench.Host.WaitForGlobalAsync("macroRuns", 1);
        await bench.Host.ExecuteCodeAsync("M957 E\"heater_fault\" D0 B1");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        Assert.That(await bench.Host.GlobalAsync("afterPause"), Is.Zero);

        await ResumeToTheEndAsync(bench);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("macroRuns"), Is.EqualTo(2));
            Assert.That(await bench.Host.GlobalAsync("macroEnd"), Is.EqualTo(1));
        });
    }

    /// <summary>An event during a tool change pauses after it, because the tool change holds the movement lock</summary>
    /// <remarks>RRF GCodes::DoAsynchronousPause waits for the lock too (LockAllMovement)</remarks>
    [Test]
    public async Task EventDuringAToolChange()
    {
        await using Bench bench = await StartAsync("", """
            G90
            T0
            set global.jobAfter = global.jobAfter + 1
            """, "M563 P0 D0\nglobal postRan = 0");
        bench.Host.Sd.WriteSys("tpre0.g", MacroAround("G4 P500"));
        bench.Host.Sd.WriteSys("tpost0.g", "set global.postRan = global.postRan + 1\n");

        await StartJobAsync(bench);
        await bench.Host.WaitForGlobalAsync("macroRuns", 1);
        await bench.Host.ExecuteCodeAsync("M957 E\"heater_fault\" D0 B1");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("postRan"), Is.EqualTo(1), "the tool change was completed");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.CurrentTool), Is.Zero);
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.Zero);
            Assert.That(await bench.Host.GlobalAsync("pauseRan"), Is.EqualTo(1));
        });

        await ResumeToTheEndAsync(bench);
        Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(1));
    }

    /// <summary>One pause serves an M25 that waits for the macro and an event that does not</summary>
    /// <remarks>
    /// RepRapFirmware holds back an <c>M25</c> sent while the job is in a macro that cannot be restarted, as an
    /// <c>M226</c> to run when the macro ends, and does not answer the <c>M25</c> until then
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes2.cpp#L1304-L1316">M25</see>). Only running it or stopping the job clears
    /// it (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L1234-L1241">CheckForDeferredPause</see>), so after an event has paused
    /// the job in the macro and the user has resumed it, the job pauses a second time at the end of the macro.
    /// DSF answers the <c>M25</c> with the event's pause, which has already done what it asked; pausing again
    /// would undo the resume (rrf-differences.md section 7)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task EventWhileAnM25IsPending()
    {
        await using Bench bench = await StartAsync(MacroAround("G4 P500"));

        await StartJobAsync(bench);
        await bench.Host.WaitForGlobalAsync("macroRuns", 1);
        Task<string> pending = bench.Host.ExecuteCodeAsync("M25");
        await bench.Host.ExecuteCodeAsync("M957 E\"heater_fault\" D0 B1", CodeChannel.Telnet);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        Assert.That(await pending, Reply.IsEmpty, "the M25 is answered when the job pauses");
        await AssertPausedInMacroAsync(bench);

        await ResumeToTheEndAsync(bench);
        await AssertMacroRanOnceAsync(bench);
    }

    /// <summary>An event that pauses the job in a macro leaves an M600 that waits for the macro to the end of it</summary>
    /// <remarks>
    /// This is the exception to the rule that one pause serves every request made before it, and here DSF does
    /// what RepRapFirmware does: an <c>M600</c> in a macro that cannot be restarted is held back until the macro
    /// ends (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes2.cpp#L1255-L1283">M600</see>), an event's pause in between does not
    /// clear it, and it runs filament-change.g when the macro ends. What differs is the event's pause itself:
    /// RepRapFirmware does not hold the macro, as <see cref="EventInAPlainMacro"/> describes, where DSF does
    /// (rrf-differences.md section 7)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task EventWhileAnM600IsPending()
    {
        await using Bench bench = await StartAsync(MacroAround("M600\nset global.macroRuns = 2\nG4 P500\nset global.macroRuns = 1"));

        await StartJobAsync(bench);
        await bench.Host.WaitForGlobalAsync("macroRuns", 2);
        await bench.Host.ExecuteCodeAsync("M957 E\"heater_fault\" D0 B1");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await AssertPausedInMacroAsync(bench);

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForPauseAtAsync(50.0, 50.0);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("filChangeRan"), Is.EqualTo(1));
            Assert.That(await bench.Host.GlobalAsync("pauseRan"), Is.EqualTo(1));
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.Zero);
        });

        await ResumeToTheEndAsync(bench);
        await AssertMacroRanOnceAsync(bench);
    }

    /// <summary>An M600 takes the place of an M25 that waits for the same macro, and one pause serves both</summary>
    /// <remarks>
    /// RepRapFirmware holds back an <c>M25</c> sent while the job is in a macro that cannot be restarted, as an
    /// <c>M226</c> to run when the macro ends (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes2.cpp#L1304-L1316">M25</see>). When
    /// the macro's own <c>M600</c> is held back the same way, RepRapFirmware keeps the request it already has,
    /// although its comment says a filament change takes priority
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes2.cpp#L1264-L1273">M600</see>), so it runs pause.g where the macro asked for
    /// filament-change.g. DSF follows the comment: the <c>M600</c> replaces the pending <c>M25</c>, and one
    /// filament change pause serves both (rrf-differences.md section 7)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M600ReplacesAPendingM25()
    {
        await using Bench bench = await StartAsync(MacroAround("G4 P500\nM600"));

        await StartJobAsync(bench);
        await bench.Host.WaitForGlobalAsync("macroRuns", 1);
        Task<string> pending = bench.Host.ExecuteCodeAsync("M25");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        Assert.Multiple(async () =>
        {
            Assert.That(await pending, Reply.IsEmpty, "the M25 is answered when the job pauses");
            Assert.That(await bench.Host.GlobalAsync("filChangeRan"), Is.EqualTo(1));
            Assert.That(await bench.Host.GlobalAsync("pauseRan"), Is.Zero);
            Assert.That(await bench.Host.RestorePointAsync(1), Is.EqualTo((50.0, 50.0)));
        });

        await ResumeToTheEndAsync(bench);
        await AssertMacroRanOnceAsync(bench);
    }

    /// <summary>A pause in a macro that both streams of a forked job are in holds it on both of them</summary>
    [TestCase("M25", "")]
    [TestCase("M226", "M98 R1")]
    public async Task ForkedJob(string code, string head)
    {
        await using Bench bench = await StartAsync($"""
            {head}
            set global.macroRuns = global.macroRuns + 1
            {code}
            G4 P100
            set global.afterPause = global.afterPause + 1
            """, """
            M606 S1
            M98 P"0:/macros/outer.g"
            set global.jobAfter = global.jobAfter + 1
            """);

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await Task.Delay(Settle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("afterPause"), Is.Zero, "neither stream carries on");
            Assert.That(await bench.Host.GlobalAsync("pauseRan"), Is.EqualTo(1));
        });

        int macroRuns = await bench.Host.GlobalAsync("macroRuns");
        await ResumeToTheEndAsync(bench);
        Assert.Multiple(async () =>
        {
            // The streams count in the same globals, so a count may be one less than the runs
            Assert.That(await bench.Host.GlobalAsync("macroRuns"), Is.EqualTo(macroRuns), "the macro is not run again");
            Assert.That(await bench.Host.GlobalAsync("afterPause"), Is.Positive);
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.Positive);
            Assert.That(await bench.Host.GlobalAsync("stopRan"), Is.EqualTo(1));
        });
    }

    /// <summary>Cancelling a forked job that is paused in a macro drops the macro of both streams</summary>
    [Test]
    public async Task CancelAForkedJob()
    {
        await using Bench bench = await StartAsync("set global.macroRuns = global.macroRuns + 1\nM25\nG4 P100\nset global.afterPause = global.afterPause + 1\n", """
            M606 S1
            M98 P"0:/macros/outer.g"
            set global.jobAfter = global.jobAfter + 1
            """);

        await StartJobAsync(bench);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await bench.Host.ExecuteCodeAsync("M0");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("afterPause"), Is.Zero);
            Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.Zero);
            Assert.That(await bench.Host.ReadModelAsync(model => model.Inputs[CodeChannel.File]!.StackDepth), Is.Zero);
            Assert.That(await bench.Host.ReadModelAsync(model => model.Inputs[CodeChannel.File2]!.StackDepth), Is.Zero);
        });
    }
}
