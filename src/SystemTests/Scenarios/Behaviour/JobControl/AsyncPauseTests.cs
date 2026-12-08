using System;
using System.Linq;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using NUnit.Framework;
using static System.FormattableString;

namespace SystemTests.Scenarios.Behaviour.JobControl;

/// <summary>
/// Asynchronous pauses: M25 from the console while the job runs, which is the feedhold path. The
/// motion engine stops at the first boundary it can still stop at, everything queued behind it is
/// purged, and the restore point names the interrupted code with the fraction already made of it,
/// so the resume completes the remainder and replays the purged moves. The scenarios assert the
/// composition end to end: whatever fraction the stop landed on, the job must finish at exactly
/// the positions and extrusion totals an unpaused run reaches
/// </summary>
[TestFixture]
[GCode("M24", "M25")]
public class AsyncPauseTests : BenchFixture
{
    /// <summary>
    /// Start the given job and pause it from the console once an axis has passed the given position
    /// </summary>
    private static async Task PauseMidJobAsync(Bench bench, string jobFile, int axis, double position)
    {
        await bench.Host.ExecuteCodeAsync($"M32 \"{jobFile}\"");
        await bench.RunToPositionAsync(axis, position);
        await bench.Host.ExecuteCodeAsync("M25");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
    }

    /// <summary>
    /// The plain pause: the head stops mid-move rather than finishing it, the restore point
    /// records the interrupted G1 and its unscaled feed rate, and after the resume nothing is
    /// skipped and nothing is doubled
    /// </summary>
    /// <remarks>
    /// RepRapFirmware's fast pause also stops part way along the move
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/DDARing.cpp#L615-L773">DDARing::PauseMoves</see>)
    /// </remarks>
    [Test]
    [Category("LongRunning")]
    public async Task PauseStopsMidMove()
    {
        const float feedrate = 50; // mm/s

        await using Bench bench = await Bench.With(Machines.Xye, JobMacros.Instrumented, Machines.Segmented, Machines.Xye.Homed)
                                             .WithSd(sd =>
            sd.WriteGCode("job.gcode", $"""
                G90
                G1 X80 F{feedrate * 60}
                G1 X80 Y30 F{2 * feedrate * 50}
                G1 X10 Y30 F{2 * feedrate * 50}
                G60 S3
                """)).StartAsync();

        await PauseMidJobAsync(bench, "0:/gcodes/job.gcode", axis: 0, position: 20);

        (double pausedX, double pausedY) = await bench.Host.RestorePointAsync(1);
        Assert.Multiple(async () =>
        {
            Assert.That(pausedX, Is.InRange(1.0, 79.0), "the head stopped mid-move, not at either end");
            Assert.That(pausedY, Is.Zero, "still on the first move's line");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.MotionSystems[0].RestorePoints[1].GCommandNumber), Is.EqualTo(1),
                        "the interrupted code is a G1");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.MotionSystems[0].RestorePoints[1].FeedRate), Is.EqualTo(feedrate * 60).Within(0.01),
                        "the interrupted move's feed rate as F gave it");
            Assert.That(await bench.Host.GlobalAsync("pauseRan"), Is.EqualTo(1), "ran pause.g");
        });

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("resumeRan"), Is.EqualTo(1), "resume.g ran once");
            Assert.That(await bench.Host.GlobalAsync("stopRan"), Is.EqualTo(1), "the job finished normally");
            Assert.That(await bench.Host.RestorePointAsync(3), Is.EqualTo((10.0, 30.0)),
                        "the interrupted move and the purged moves all completed");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(10 * Machines.XyStepsPerMm),
                        "the scheduled X steps net out at the final position");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.YDriver), Is.EqualTo(30 * Machines.XyStepsPerMm),
                        "and the Y steps");
        });
    }

    /// <summary>
    /// A pause an event causes stops mid-move as M25 from the console does, and the resume completes the job
    /// </summary>
    /// <remarks>
    /// An event's default pause takes the same path as <c>M25</c> in RepRapFirmware too
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1970-L1983">the event's pause</see>)
    /// </remarks>
    [Test]
    [Category("LongRunning")]
    public async Task AnEventPauseStopsMidMove()
    {
        await using Bench bench = await Bench.With(Machines.Xye, JobMacros.Instrumented, Machines.Segmented, Machines.Xye.Homed)
                                             .WithSd(sd =>
            sd.WriteGCode("job.gcode", """
                G90
                G1 X80 F3000
                G1 X80 Y30 F6000
                G1 X10 Y30 F6000
                G60 S3
                """)).StartAsync();

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.RunToPositionAsync(0, 20);
        await bench.Host.ExecuteCodeAsync($"M957 E\"filament_error\" D0 B{Machines.DriverBoard}");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);

        (double pausedX, double pausedY) = await bench.Host.RestorePointAsync(1);
        Assert.Multiple(async () =>
        {
            Assert.That(pausedX, Is.InRange(1.0, 79.0), "the head stopped mid-move, not at either end");
            Assert.That(pausedY, Is.Zero, "still on the first move's line");
            Assert.That(await bench.Host.GlobalAsync("pauseRan"), Is.EqualTo(1), "ran pause.g");
        });

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.RestorePointAsync(3), Is.EqualTo((10.0, 30.0)),
                        "the interrupted move and the purged moves all completed");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(10 * Machines.XyStepsPerMm));
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.YDriver), Is.EqualTo(30 * Machines.XyStepsPerMm));
        });
    }

    /// <summary>
    /// The distance mode the interrupted line was read with survives the resume. The job file is
    /// read ahead of the machine, so a G90 further down the file has already run by the time a
    /// stop lands, and rewinding the file position does not undo it. A line the file wrote as a
    /// relative distance would then be re-read as an absolute target, which sends the machine to
    /// the coordinate the word names instead of that far beyond where it is
    /// </summary>
    [Test]
    public async Task ResumeKeepsTheDistanceModeTheLineWasReadWith()
    {
        await using Bench bench = await Bench.With(Machines.Xye, JobMacros.Instrumented, Machines.Segmented, Machines.Xye.Homed)
                                             .WithSd(sd =>
            {
                // A pause.g that parks would move the head itself, and this scenario is about where
                // the job puts it
                sd.WriteSys("pause.g", "set global.pauseRan = global.pauseRan + 1\n");
                sd.WriteGCode("job.gcode", """
                    G91
                    G1 X50 F6000
                    G1 X50
                    G1 X50
                    G1 X50
                    G90
                    G60 S3
                    """);
            }).StartAsync();

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.CanMaster.WaitForSbcPacketAsync(SbcRequest.ScheduleMove);

        // Long enough that the read-ahead has reached the closing G90 and run it, and short enough
        // that the machine is still working through the relative moves
        await Task.Delay(TimeSpan.FromSeconds(1));
        await bench.Host.ExecuteCodeAsync("M25");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle, 60_000);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.RestorePointAsync(3), Is.EqualTo((200.0, 0.0)),
                        "the four relative 50 mm moves total 200 mm however the pause fell");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(200 * Machines.XyStepsPerMm),
                        "and the steps the boards were given say the same");
        });
    }

    /// <summary>
    /// The restore point records where the machine came to rest. A stop cannot recall a move whose
    /// segments are already on their way to the boards, so those moves carry the head on to the
    /// boundary the stop chose, and where the head is at the moment the stop is planned is not
    /// where it ends up. Recording the earlier position puts the restore point - and the
    /// interpreter position every later move is measured from - somewhere the head never stopped,
    /// so the resume travels from a place the machine is not at
    /// </summary>
    [Test]
    [Category("LongRunning")]
    public async Task RestorePointIsWhereTheMachineStopped()
    {
        await using Bench bench = await Bench.With(Machines.Xye, JobMacros.Instrumented, Machines.Xye.Homed)
                                             .WithSd(sd =>
        {
            // A pause.g that parks would move the head away before this could read where the stop
            // left it, so this scenario keeps the marker and drops the park
            sd.WriteSys("pause.g", "set global.pauseRan = global.pauseRan + 1\n");
            sd.WriteGCode("job.gcode", """
                G90
                G1 X190 F3000
                G1 X190 Y100 F6000
                G1 X10 Y100 F6000
                G60 S3
                """);
        }).StartAsync();

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.CanMaster.WaitForSbcPacketAsync(SbcRequest.ScheduleMove);
        await Task.Delay(TimeSpan.FromSeconds(1));

        await bench.Host.ExecuteCodeAsync("M25");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);

        // The machine has stopped and nothing has moved it since, so this is the position the
        // restore point is meant to hold. The live position is read from the engine every so often
        (double pausedX, double pausedY) = await bench.Host.RestorePointAsync(1);
        await bench.WaitForMachinePositionAsync(0, pausedX);
        await bench.WaitForMachinePositionAsync(1, pausedY);

        // And the interpreter agrees, so what the resume schedules is measured from the same place:
        // a planner that believed the head were elsewhere would make the rest of the job travel the
        // difference, and the step totals would no longer add up to where the job ends
        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(() =>
        {
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(10 * Machines.XyStepsPerMm),
                        "the scheduled X steps net out at the final position");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.YDriver), Is.EqualTo(100 * Machines.XyStepsPerMm),
                        "and the Y steps");
        });
    }

    /// <summary>
    /// M25 completes once pause.g has finished parking the head, not once the park move is queued
    /// </summary>
    /// <remarks>GCodes4.cpp pausing2 waits for standstill before it reports the pause</remarks>
    [Test]
    public async Task PausedIsReportedOnceThePauseMacrosMovesHaveRun()
    {
        const int parkX = 20;
        await using Bench bench = await Bench.With(Machines.Xye, JobMacros.Instrumented, Machines.Segmented, Machines.Xye.Homed)
                                             .WithSd(sd =>
        {
            sd.WriteSys("pause.g", Invariant($"G90\nG1 X{parkX} F6000\n"));
            sd.WriteGCode("job.gcode", "G91\nG1 X180 F6000\nG1 X-180\n");
        }).StartAsync();

        // Far enough past the park position that parking takes many moves
        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.WaitForMovesAsync(100, "most of the first line being sent");
        await bench.Host.ExecuteCodeAsync("M25");

        // Both are needed: a park still queued on the SBC has sent no move that could be unfinished
        ScheduledMove last = bench.CanMaster.ScheduledMoves()[^1];
        Assert.Multiple(() =>
        {
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(parkX * Machines.XyStepsPerMm),
                        "every move of the park has been sent, so the moves sent so far add up to the park position");
            Assert.That((int)(bench.CanMaster.Clock.MasterClock - (last.StartTime + last.TotalClocks)), Is.Positive,
                        "and the last of them has finished");
        });
    }

    /// <summary>
    /// The head goes back to the pause point however much resume.g queues: more moves than the ring
    /// holds leave it full when the move back is queued
    /// </summary>
    /// <remarks>GCodes4.cpp resuming1 waits for standstill, and resuming2 and resuming3 for the move back</remarks>
    [Test]
    [Category("LongRunning")]
    public async Task ResumeMovesBackAfterAResumeMacroThatFillsTheQueue()
    {
        const int resumeY = 120;
        await using Bench bench = await Bench.With(Machines.Xye, JobMacros.Instrumented, Machines.Segmented, Machines.Xye.Homed)
                                             .WithSd(sd =>
        {
            sd.WriteSys("resume.g", Invariant($"G90\nG1 Y{resumeY} F6000\n"));
            sd.WriteGCode("job.gcode", "G91\nG1 X80 F6000\nG1 X-80\n");
        }).StartAsync();

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.RunToPositionAsync(axis: 0, position: 20);
        await bench.Host.ExecuteCodeAsync("M25");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.That(bench.CanMaster.ScheduledMoves().Count(move => move.DriverFor(Machines.DriverBoard, Machines.YDriver)?.Steps == -resumeY * Machines.XyStepsPerMm),
                    Is.EqualTo(1), "one move takes Y from where resume.g left it back to the pause point");
    }

    /// <summary>
    /// The resume fraction applied to relative axis words and relative extrusion: a G91 word is a
    /// distance to travel, so the remainder is the word scaled by the fraction not yet made. If
    /// the scaling were wrong the square would not close and the extrusion total would drift
    /// </summary>
    [Test]
    [Category("LongRunning")]
    public async Task ResumeFractionScalesRelativeMoves()
    {
        await using Bench bench = await Bench.With(Machines.Xye, JobMacros.Instrumented, Machines.OneTool, Machines.Segmented, Machines.Xye.Homed)
                                             .WithSd(sd =>
            sd.WriteGCode("job.gcode", """
                G90
                G1 X10 Y10 F6000
                M83
                G91
                G1 X60 E10 F3000
                G1 Y60 E10 F6000
                G1 X-60 E10 F6000
                G1 Y-60 E10 F6000
                G90
                G60 S3
                """)).StartAsync();

        await PauseMidJobAsync(bench, "0:/gcodes/job.gcode", axis: 0, position: 20);
        (double pausedX, _) = await bench.Host.RestorePointAsync(1);
        Assert.That(pausedX, Is.InRange(10.5, 69.5), "the pause landed inside the first relative edge");

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.RestorePointAsync(3), Is.EqualTo((10.0, 10.0)),
                        "the relative square closed exactly: the interrupted word was scaled, not re-run whole");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(10 * Machines.XyStepsPerMm), "net X steps");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.YDriver), Is.EqualTo(10 * Machines.XyStepsPerMm), "net Y steps");
            Assert.That(bench.CanMaster.ScheduledExtrusion(Machines.EDriver), Is.EqualTo(40 * Machines.EStepsPerMm).Within(1e-2f),
                        "total extrusion equals an unpaused run's 40 mm");
        });
    }

    /// <summary>
    /// The resume fraction applied to absolute extrusion: an extruder has no start to move back
    /// to, so the M82 amount itself is scaled by the fraction not yet made. A wrong implementation
    /// either re-extrudes the whole line or skips the remainder
    /// </summary>
    [Test]
    public async Task ResumeFractionScalesAbsoluteExtrusion()
    {
        await using Bench bench = await Bench.With(Machines.Xye, JobMacros.Instrumented, Machines.OneTool, Machines.Segmented, Machines.Xye.Homed)
                                             .WithSd(sd =>
            sd.WriteGCode("job.gcode", """
                G90
                G1 X10 F6000
                M82
                G92 E0
                G1 X90 E20 F3000
                G60 S3
                """)).StartAsync();

        await PauseMidJobAsync(bench, "0:/gcodes/job.gcode", axis: 0, position: 30);
        (double pausedX, _) = await bench.Host.RestorePointAsync(1);
        Assert.That(pausedX, Is.InRange(10.5, 89.5), "the pause landed inside the extruding move");

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That((await bench.Host.RestorePointAsync(3)).X, Is.EqualTo(90.0), "the move completed");
            Assert.That(bench.CanMaster.ScheduledExtrusion(Machines.EDriver), Is.EqualTo(20 * Machines.EStepsPerMm).Within(1e-2f),
                        "total extrusion is exactly the absolute 20 mm: no blob, no gap");
        });
    }

    /// <summary>
    /// A pause inside an absolute extruding move records the virtual extruder position the line started from, which the
    /// resume measures the line's E from again
    /// </summary>
    /// <remarks>
    /// RRF DDARing::PauseMoves and DoAsynchronousPause record the interrupted move's moveStartVirtualExtruderPosition in
    /// the pause restore point (extruderPos), and MovementState::ResumeAfterPause puts it back
    /// </remarks>
    [Test]
    public async Task ThePauseRecordsTheExtruderPositionTheInterruptedLineStartedFrom()
    {
        await using Bench bench = await Bench.With(Machines.Xye, JobMacros.Instrumented, Machines.OneTool, Machines.Segmented, Machines.Xye.Homed)
                                             .WithSd(sd =>
            sd.WriteGCode("job.gcode", """
                G90
                M82
                G92 E0
                G1 X10 E5 F6000
                G1 X90 E25 F3000
                """)).StartAsync();

        await PauseMidJobAsync(bench, "0:/gcodes/job.gcode", axis: 0, position: 30);
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.MotionSystems[0].RestorePoints[1].ExtruderPos), Is.EqualTo(5.0f),
                    "the interrupted line started at E5");

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(bench.CanMaster.ScheduledExtrusion(Machines.EDriver), Is.EqualTo(25 * Machines.EStepsPerMm).Within(1e-2f),
                        "the job extruded its 25 mm");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.MotionSystems[0].VirtualEPos), Is.EqualTo(25.0f));
        });
    }

    /// <summary>
    /// A pause on a bare modal line: seeking throws the parser's modal state away, so the pause
    /// records the modal G command and the feed rate the line was read with, and the resume puts
    /// both back before re-reading the line
    /// </summary>
    [Test]
    [Category("LongRunning")]
    public async Task PauseOnBareModalLine()
    {
        await using Bench bench = await Bench.With(Machines.Xye, JobMacros.Instrumented, "M453", Machines.Segmented, Machines.Xye.Homed)
                                             .WithSd(sd =>
            sd.WriteGCode("job.gcode", """
                G90
                G1 X10 Y10 F6000
                G1 X60 Y10 F6000
                X60 Y60
                X10 Y60
                X10 Y10
                G60 S3
                """)).StartAsync();

        // Past the explicit G1 edge, into the bare lines
        await PauseMidJobAsync(bench, "0:/gcodes/job.gcode", axis: 1, position: 20);

        (double pausedX, double pausedY) = await bench.Host.RestorePointAsync(1);
        Assert.Multiple(async () =>
        {
            Assert.That(pausedY, Is.GreaterThan(10.5), "the pause landed on one of the bare modal lines");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.MotionSystems[0].RestorePoints[1].GCommandNumber), Is.EqualTo(1),
                        "the modal G command was recorded");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.MotionSystems[0].RestorePoints[1].FeedRate), Is.EqualTo(6000.0).Within(0.01),
                        "with the feed rate the line was read with");
        });

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("stopRan"), Is.EqualTo(1),
                        "the re-read bare line completed as a G1 and the job finished");
            Assert.That(await bench.Host.RestorePointAsync(3), Is.EqualTo((10.0, 10.0)), "the square closed");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(10 * Machines.XyStepsPerMm), "net X steps");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.YDriver), Is.EqualTo(10 * Machines.XyStepsPerMm), "net Y steps");
        });
    }

    /// <summary>
    /// The recorded feed rate is the one the line was read with, unscaled by M220: if the scaled
    /// rate were recorded, every pause under M220 would fold the factor into the file's own feed
    /// rate and the job would get slower each time
    /// </summary>
    [Test]
    [Category("LongRunning")]
    public async Task RecordedFeedRateIsUnscaledByM220()
    {
        await using Bench bench = await Bench.With(Machines.Xye, JobMacros.Instrumented, Machines.Xye.Homed)
                                             .WithSd(sd =>
            sd.WriteGCode("job.gcode", """
                G90
                G1 X10 Y10 F6000
                M220 S50
                G1 X60 Y10 F3000
                G1 X10 Y10 F3000
                M220 S100
                G60 S3
                """)).StartAsync();

        await PauseMidJobAsync(bench, "0:/gcodes/job.gcode", axis: 0, position: 20);

        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.MotionSystems[0].RestorePoints[1].FeedRate), Is.EqualTo(3000.0).Within(0.01),
                    "the recorded rate is the file's F3000, not the M220-scaled one");

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.That(await bench.Host.RestorePointAsync(3), Is.EqualTo((10.0, 10.0)), "the job completed");
    }

    /// <summary>
    /// Two pauses inside the same long line: the recorded fraction is a fraction of the whole
    /// code however many times the job has been stopped inside it, so the second stop composes
    /// with the first instead of repeating or cutting short part of the line
    /// </summary>
    [Test]
    [Category("LongRunning")]
    public async Task TwoPausesInsideOneLine()
    {
        await using Bench bench = await Bench.With(Machines.Xye, JobMacros.Instrumented, Machines.OneTool, Machines.Segmented, Machines.Xye.Homed)
                                             .WithSd(sd =>
            sd.WriteGCode("job.gcode", """
                G90
                G1 X5 Y20 F6000
                M83
                G1 X85 E8 F1500
                G60 S3
                """)).StartAsync();

        await PauseMidJobAsync(bench, "0:/gcodes/job.gcode", axis: 0, position: 20);
        (double firstStop, _) = await bench.Host.RestorePointAsync(1);
        Assert.That(firstStop, Is.InRange(5.5, 84.5), "the first pause landed inside the line");

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Processing);

        // And the second in what remains of the same line
        await bench.RunToPositionAsync(axis: 0, firstStop + 15);
        await bench.Host.ExecuteCodeAsync("M25");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        (double secondStop, _) = await bench.Host.RestorePointAsync(1);
        Assert.That(secondStop, Is.GreaterThan(firstStop), "the second stop is further along the same line");

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.RestorePointAsync(3), Is.EqualTo((85.0, 20.0)),
                        "the line still finished exactly at its target");
            Assert.That(bench.CanMaster.ScheduledExtrusion(Machines.EDriver), Is.EqualTo(8 * Machines.EStepsPerMm).Within(1e-2f),
                        "the extrusion over the whole line totals 8 mm regardless of the two stops");
        });
    }

    /// <summary>A pause does not wait for one stream of a forked job to get to a code that the other waits at</summary>
    /// <remarks>The first stream forks in a macro, so the second gets to the M226 first and waits there for it</remarks>
    [Test]
    public async Task PauseWhileOneStreamWaitsForTheOther()
    {
        await using Bench bench = await Bench.With(Machines.Xye, JobMacros.Instrumented, "global jobAfter = 0", Machines.Xye.Homed).WithSd(sd =>
        {
            sd.WriteMacro("fork.g", "M98 R1\nM606 S1\nset global.macroRuns = 1\nG4 P1500\n");
            sd.WriteGCode("job.gcode", "M98 P\"0:/macros/fork.g\"\nM226\nset global.jobAfter = 1\n");
        }).StartAsync();

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.Host.WaitForGlobalAsync("macroRuns", 1);
        await Task.Delay(250);
        await bench.Host.ExecuteCodeAsync("M25", timeoutMs: 5000);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.Zero);

        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForGlobalAsync("pauseRan", 2);
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.That(await bench.Host.GlobalAsync("jobAfter"), Is.EqualTo(1));
    }
}
