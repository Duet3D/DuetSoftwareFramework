using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Motion;
using NUnit.Framework;
using SystemTests.Scenarios.Codes.Heat;

namespace SystemTests.Scenarios.Codes.Motion;

/// <summary>M400, waiting for the machine to stop</summary>
/// <remarks>
/// Partial: RRF's M400 (GCodes::ExecuteM400, GCodes5.cpp) also releases the axes and extruders the current motion system
/// owns that the current tool does not, unless S1 is given or a probing state is active. That only shows with more than
/// one motion system, so those scenarios wait for motion system locking (M596) to be done in DSF
/// </remarks>
[TestFixture]
[GCode("M400")]
public class M400Tests : BenchFixture
{
    /// <summary>
    /// M400 waits for the queued moves to finish, so afterwards the live machine position has
    /// reached the commanded target
    /// </summary>
    /// <remarks>RRF GCodes2.cpp case 400 locks the movement system and waits for standstill; the
    /// live position is Move.cpp machinePosition</remarks>
    [Test]
    public async Task M400WaitsForStandstill()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);

        await bench.Host.ExecuteCodeAsync("G91");
        await bench.Host.ExecuteCodeAsync("G1 X5 F6000");
        string reply = await bench.Host.ExecuteCodeAsync("M400");
        Assert.That(reply, Reply.IsEmpty, "M400 executes without error (RRF GCodes2.cpp case 400)");

        Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(5 * Machines.XyStepsPerMm),
                    "after M400 the whole 5 mm move has been sent (RRF GCodes2.cpp case 400)");
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].UserPosition), Is.EqualTo(5.0).Within(1e-3),
                    "after M400 move.axes[0].userPosition is at the target (RRF Move.cpp userPosition)");
        await bench.WaitForMachinePositionAsync(0, 5.0);
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].MachinePosition), Is.EqualTo(5.0).Within(1e-3),
                    "after M400 move.axes[0].machinePosition settles at the target (RRF Move.cpp machinePosition)");
    }

    /// <summary>M400 does not answer while a queued move is still to run</summary>
    /// <remarks>
    /// RRF truth: ExecuteM400 (GCodes5.cpp) returns notFinished until LockCurrentMovementSystemAndWaitForStandstill succeeds.
    /// Regression: m400-wait-for-moves-to-finish, whose M400 answers only after two seconds of travel
    /// </remarks>
    [Test]
    public async Task M400WaitsForAQueuedMove()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed).SteppedBy(timeline).StartAsync();

        (bool answeredWhileMoving, string reply) = await bench.RunWhileAMoveIsQueuedAsync(timeline, "M400");

        Assert.Multiple(() =>
        {
            Assert.That(answeredWhileMoving, Is.False, "M400 waited for the queued X move");
            Assert.That(reply, Reply.IsEmpty);
        });
    }

    /// <summary>M400 waits for the moves another channel queued, not only its own</summary>
    /// <remarks>
    /// RRF truth: LockCurrentMovementSystemAndWaitForStandstill (GCodes.cpp) waits until the motion system's whole queue has
    /// run, whichever input queued the moves; with one motion system that is every move. The emulation bench sends every step
    /// on one channel, so this rests on the source
    /// </remarks>
    [Test]
    public async Task M400WaitsForAnotherChannelsMove()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed).SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90", DuetAPI.CodeChannel.Telnet));
        await bench.Host.ExecuteCodeAsync("G1 X10 F600", DuetAPI.CodeChannel.Telnet);

        Task<string> m400 = bench.Host.ExecuteCodeAsync("M400");
        await Task.Delay(StandstillWaits.Settle);
        bool answeredWhileMoving = m400.IsCompleted;
        string reply = await timeline.WhileRunningAsync(() => m400);

        Assert.Multiple(() =>
        {
            Assert.That(answeredWhileMoving, Is.False, "M400 on HTTP waited for the move Telnet queued");
            Assert.That(reply, Reply.IsEmpty);
        });
    }

    /// <summary>M400 waits for a move that only extrudes</summary>
    /// <remarks>
    /// RRF truth: the standstill M400 waits for covers every drive of the motion system, extruders included. Seen on the
    /// emulation bench: after G1 E20 F300, M400 answers once the extruder has reached 20
    /// </remarks>
    [Test]
    public async Task M400WaitsForAnExtruderOnlyMove()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, "M83", Machines.Xyze.Homed).SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));
        await bench.Host.ExecuteCodeAsync("G1 E20 F300");

        Task<string> m400 = bench.Host.ExecuteCodeAsync("M400");
        await Task.Delay(StandstillWaits.Settle);
        bool answeredWhileExtruding = m400.IsCompleted;
        string reply = await timeline.WhileRunningAsync(() => m400);

        Assert.Multiple(() =>
        {
            Assert.That(answeredWhileExtruding, Is.False, "M400 waited for the extrusion");
            Assert.That(reply, Reply.IsEmpty);
        });
    }

    /// <summary>With nothing moving, M400 answers at once</summary>
    /// <remarks>
    /// RRF truth: LockCurrentMovementSystemAndWaitForStandstill succeeds at once when nothing is queued. Seen on the emulation
    /// bench: M400 with nothing moving answers with nothing
    /// </remarks>
    [Test]
    public async Task WithNothingMovingM400AnswersAtOnce()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed).SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));

        Task<string> m400 = bench.Host.ExecuteCodeAsync("M400");
        await Task.Delay(StandstillWaits.Settle);
        bool answeredAtOnce = m400.IsCompleted;
        string reply = await timeline.WhileRunningAsync(() => m400);

        Assert.Multiple(() =>
        {
            Assert.That(answeredAtOnce, Is.True, "nothing to wait for, so the frozen timeline does not hold M400 back");
            Assert.That(reply, Reply.IsEmpty);
        });
    }

    /// <summary>While M400 waits, a move another channel sends is held back until M400 has answered</summary>
    /// <remarks>
    /// RRF truth: LockMovementSystemAndWaitForStandstill (GCodes.cpp) takes the motion system's movement lock before it
    /// waits, so no other input can add moves until M400 is done. The emulation bench sends every step on one channel, so
    /// this rests on the source
    /// </remarks>
    [Test]
    public async Task WhileM400WaitsAnotherChannelCannotAddAMove()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed).SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90", DuetAPI.CodeChannel.Telnet));
        await bench.Host.ExecuteCodeAsync("G1 X10 F600");

        Task<string> m400 = bench.Host.ExecuteCodeAsync("M400");
        await Task.Delay(StandstillWaits.Settle);
        Task<string> telnetMove = bench.Host.ExecuteCodeAsync("G1 Y10 F600", DuetAPI.CodeChannel.Telnet);
        await Task.Delay(StandstillWaits.Settle);
        bool m400AnsweredWhileMoving = m400.IsCompleted;
        int yStepsWhileM400Waits = bench.CanMaster.ScheduledSteps(Machines.YDriver);

        string reply = await timeline.WhileRunningAsync(() => m400);
        string telnetReply = await timeline.WhileRunningAsync(() => telnetMove);
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M400"));

        Assert.Multiple(() =>
        {
            Assert.That(m400AnsweredWhileMoving, Is.False, "M400 waited for the X move");
            Assert.That(yStepsWhileM400Waits, Is.Zero, "the Telnet move was not sent while M400 waited");
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(telnetReply, Reply.IsEmpty);
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.YDriver), Is.EqualTo(10 * Machines.XyStepsPerMm),
                        "the Telnet move ran once M400 had answered");
        });
    }

    /// <summary>In a job, M400 waits for a code that is held back until the move before it has been made</summary>
    /// <remarks>
    /// RRF truth: in a job, M106 is queued to run when the move before it ends (GCodeQueue::ShouldQueueMCode, called from
    /// GCodes2.cpp HandleMcode), and LockMovementSystemAndWaitForStandstill also waits until the code queue is idle. So when
    /// the move after the M400 is sent, the fan has been set. The emulation bench cannot hold a move part way, so this rests
    /// on the source
    /// </remarks>
    [Test]
    public async Task InAJobM400WaitsForACodeHeldBackBehindAMove()
    {
        const string job = "G91\nG1 X20 F600\nM106 S1\nM400\nG1 Y20 F600\nG90\n";
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, $"M950 F0 C\"{Expansion.Out(Machines.DriverBoard, 3)}\" Q500", Machines.Xyz.Homed)
                                             .WithSd(sd => sd.WriteGCode("job.gcode", job))
                                             .SteppedBy(timeline)
                                             .StartAsync();

        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\""));
        await timeline.RunUntilAsync(() => Task.FromResult(bench.CanMaster.ScheduledSteps(Machines.YDriver) != 0),
                                     "the move after M400 being sent");

        Assert.That(await bench.Host.ReadModelAsync(model => model.Fans[0]!.RequestedValue), Is.EqualTo(1.0).Within(1e-3),
                    "M106 had taken effect before the move after M400 was sent");
    }

    /// <summary>After a move that a switch stopped short, M400 leaves the position where the axis stopped</summary>
    /// <remarks>
    /// RRF truth: a move that watches endstops sets positionMayBeInaccurate (GCodes.cpp), and once the machine has stopped,
    /// LockMovementSystemAndWaitForStandstill reads the position back from the motors, so what follows M400 sees where the
    /// axis stopped, not the target. The emulation bench has no switch to fire part way along a move, so this rests on the
    /// source
    /// </remarks>
    [Test]
    public async Task AfterAMoveStoppedShortM400LeavesThePositionWhereItStopped()
    {
        const float firedAt = 10.0f;
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, $"M574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}\"")
                                             .StartRelativeAsync();
        Task<string> stopping = bench.Host.ExecuteCodeAsync("G1 H4 X-100 F3000");

        await bench.CanMaster.WaitUntilAsync(
            () => bench.CanMaster.ScheduledMoves().Any(m => m.Has(ScheduleMoveFlags.CheckEndstops)), 20_000, "the move arriving armed");
        ScheduledMove move = bench.CanMaster.ScheduledMoves().First(m => m.Has(ScheduleMoveFlags.CheckEndstops));
        uint fired = move.WhenReaching(firedAt);
        await bench.CanMaster.WaitUntilAsync(() => (int)(bench.CanMaster.Clock.MasterClock - fired) > 0, 20_000,
                                             $"the move reaching {firedAt} mm");
        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteEndstops.HandleFor(0), active: true);
        bench.CanMaster.InjectMotionStopped(fired, move.MoveId, move.Drivers.Select(d => (d.BoardAddress, d.DriverNumber)).ToArray());

        string reply = await bench.Host.ExecuteCodeAsync("M400");
        float? userX = await bench.Host.ReadModelAsync(model => model.Move.Axes[0].UserPosition);

        Assert.Multiple(async () =>
        {
            Assert.That(await stopping, Reply.IsEmpty);
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(userX, Is.EqualTo(-firedAt).Within(1.0 / Machines.XyStepsPerMm), "X is where the switch stopped it");
        });
    }

    /// <summary>After a pause stops a job part way along a move, M400 leaves the position where the machine stopped</summary>
    /// <remarks>
    /// RRF truth: a pause sets positionMayBeInaccurate (GCodes::DoPause, GCodes.cpp), and once the machine has stopped,
    /// LockMovementSystemAndWaitForStandstill reads the position back from the motors, so what follows M400 sees where the
    /// machine stopped, not the end of the interrupted move. The pause.g here does not park, so that position is still the
    /// one to read. The emulation bench cannot pause at a chosen point, so this rests on the source
    /// </remarks>
    [Test]
    public async Task AfterAPauseM400LeavesThePositionWhereTheMachineStopped()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xye, Machines.Segmented, Machines.Xye.Homed)
                                             .SteppedBy(timeline)
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("pause.g", "; no parking move\n");
                                                 sd.WriteGCode("job.gcode", "G90\nG1 X400 F6000\n");
                                             }).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\""));
        await bench.RunToPositionAsync(timeline, axis: 0, position: 100);
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M25"));
        await timeline.WhileRunningAsync(() => bench.Host.WaitForStatusAsync(MachineStatus.Paused));

        string reply = await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M400"));
        float? userX = await bench.Host.ReadModelAsync(model => model.Move.Axes[0].UserPosition);
        double rest = await bench.Host.SettledNumberAsync(model => model.Move.Axes[0].MachinePosition, userX ?? double.NaN, tolerance: 0.05);

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(userX, Is.EqualTo(rest).Within(0.05), "X is where the machine stopped");
            Assert.That(rest, Is.InRange(100.0, 399.0), "and the pause stopped it inside the move, not at its end");
        });
    }

    /// <summary>An emergency stop ends an M400 that is waiting for a move</summary>
    /// <remarks>
    /// RRF truth: M112 runs GCodes::EmergencyStop, which aborts every input (AbortPrint for each GCodeBuffer) and stops the
    /// motion, so nothing is left for M400 to wait for. The emulation bench cannot hold a move part way, so this rests on the
    /// source
    /// </remarks>
    [Test]
    public async Task AnEmergencyStopEndsAWaitingM400()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed).SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));
        await bench.Host.ExecuteCodeAsync("G1 X10 F600");

        Task<string> m400 = bench.Host.ExecuteCodeAsync("M400");
        await Task.Delay(StandstillWaits.Settle);
        bool answeredWhileMoving = m400.IsCompleted;
        await bench.Host.ExecuteCodeAsync("M112", DuetAPI.CodeChannel.Telnet);
        Task ended = m400.ContinueWith(_ => { }, TaskScheduler.Default);
        bool endedAfterTheStop = await Task.WhenAny(ended, Task.Delay(TimeSpan.FromSeconds(10))) == ended;

        Assert.Multiple(() =>
        {
            Assert.That(answeredWhileMoving, Is.False, "M400 was waiting for the move");
            Assert.That(endedAfterTheStop, Is.True, "M112 ended the wait, with the move still frozen part way");
        });
    }

    /// <summary>A job paused while its M400 waits can be cancelled, and nothing after the M400 runs</summary>
    /// <remarks>
    /// RRF truth: a pause discards the job's queued moves and its codes from the first one not yet done, which includes a
    /// waiting M400 (GCodes::DoPause), and M0 while paused stops the print (GCodes::StopPrint). The emulation bench cannot
    /// pause at a chosen point, so this rests on the source
    /// </remarks>
    [Test]
    public async Task AJobPausedAtItsM400CanBeCancelled()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xye, Machines.Segmented, Machines.Xye.Homed)
                                             .SteppedBy(timeline)
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("pause.g", "; no parking move\n");
                                                 sd.WriteGCode("job.gcode", "G90\nG1 X400 F6000\nM400\nG1 Y10 F6000\n");
                                             }).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\""));
        await bench.RunToPositionAsync(timeline, axis: 0, position: 100);
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M25"));
        await timeline.WhileRunningAsync(() => bench.Host.WaitForStatusAsync(MachineStatus.Paused));

        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M0"));
        await timeline.WhileRunningAsync(() => bench.Host.WaitForStatusAsync(MachineStatus.Idle));

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Job.LastFileCancelled), Is.True, "the job was cancelled");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.YDriver), Is.Zero, "the move after the M400 never ran");
        });
    }

    /// <summary>In a macro a job calls, M400 waits for a code that is held back until the move before it has been made</summary>
    /// <remarks>
    /// RRF truth: codes are queued behind moves whenever the input is running a file (GCodeBuffer::CanQueueCodes), a macro
    /// as much as the job, and LockMovementSystemAndWaitForStandstill waits until the code queue is idle. The emulation
    /// bench cannot hold a move part way, so this rests on the source
    /// </remarks>
    [Test]
    public async Task InAMacroAJobCallsM400WaitsForACodeHeldBackBehindAMove()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, $"M950 F0 C\"{Expansion.Out(Machines.DriverBoard, 3)}\" Q500", Machines.Xyz.Homed)
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteMacro("sub.g", "G91\nG1 X20 F600\nM106 S1\nM400\nG1 Y20 F600\nG90\n");
                                                 sd.WriteGCode("job.gcode", "M98 P\"0:/macros/sub.g\"\n");
                                             })
                                             .SteppedBy(timeline)
                                             .StartAsync();

        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\""));
        await timeline.RunUntilAsync(() => Task.FromResult(bench.CanMaster.ScheduledSteps(Machines.YDriver) != 0),
                                     "the move after M400 being sent");

        Assert.That(await bench.Host.ReadModelAsync(model => model.Fans[0]!.RequestedValue), Is.EqualTo(1.0).Within(1e-3),
                    "M106 had taken effect before the move after M400 was sent");
    }

    /// <summary>M400 waits for motion only, not for heaters to reach their targets</summary>
    /// <remarks>
    /// RRF truth: ExecuteM400 waits for the motion system to stop and nothing else; waiting for temperatures is M109, M116
    /// and M190's job. This rests on the source
    /// </remarks>
    [Test]
    public async Task M400DoesNotWaitForHeaters()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, HeatSetup.HeatConfig, "T0", Machines.Xyz.Homed);
        Assert.That(await bench.Host.ExecuteCodeAsync("M104 S200"), Reply.IsEmpty);

        Task<string> m400 = bench.Host.ExecuteCodeAsync("M400");
        bool answered = await Task.WhenAny(m400, Task.Delay(TimeSpan.FromSeconds(5))) == m400;

        Assert.Multiple(async () =>
        {
            Assert.That(answered, Is.True, "M400 did not wait for the tool heater");
            Assert.That(await m400, Reply.IsEmpty);
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[1]!.Current), Is.LessThan(200.0),
                        "the heater was still below its target");
        });
    }

    /// <summary>After an ordinary move, M400 keeps the exact commanded position rather than one rounded to whole motor steps</summary>
    /// <remarks>
    /// RRF truth: LockMovementSystemAndWaitForStandstill (GCodes.cpp) reads the position back from the motors only when the
    /// last move may have stopped short; after an ordinary move the commanded coordinates are exact, and reading them back
    /// would round them to motor steps (which in CNC mode makes a following G2/G3 fail its arc radius check). Seen on the
    /// emulation bench at 80 steps/mm: after G1 X10.003 and M400, move.axes[0].userPosition is 10.003 and M114 reports
    /// X:10.003
    /// </remarks>
    [Test]
    public async Task AfterAnOrdinaryMoveM400KeepsTheExactCommandedPosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G90");
        await bench.Host.ExecuteCodeAsync("G1 X10.003 F6000");

        string reply = await bench.Host.ExecuteCodeAsync("M400");
        float? userX = await bench.Host.ReadModelAsync(model => model.Move.Axes[0].UserPosition);
        string m114 = await bench.Host.ExecuteCodeAsync("M114");

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(userX, Is.EqualTo(10.003).Within(1e-4), "not rounded to the 10.000 of 800 whole steps");
            Assert.That(m114, Does.StartWith("X:10.003 "));
        });
    }

    /// <summary>Once M400 has answered, the reported machine position is where the motors are, without waiting for an update</summary>
    /// <remarks>
    /// RRF truth: LockMovementSystemAndWaitForStandstill calls RefreshMachineCoordinates(true), because the coordinates
    /// reported at standstill must be exact rather than up to an update old. Seen on the emulation bench at 80 steps/mm: an
    /// echo straight after G1 X10.003 and M400 reports a machine position of 10.000, the 800 whole steps the motors made
    /// </remarks>
    [Test]
    public async Task AfterM400TheMachinePositionIsCurrentAtOnce()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G90");
        await bench.Host.ExecuteCodeAsync("G1 X10.003 F6000");

        await bench.Host.ExecuteCodeAsync("M400");
        float? machineX = await bench.Host.ReadModelAsync(model => model.Move.Axes[0].MachinePosition);

        Assert.That(machineX, Is.EqualTo(10.0).Within(1e-3), "the 800 steps made, read straight after M400");
    }

    /// <summary>M400 waits for every segment of a segmented move, not only those already sent</summary>
    /// <remarks>
    /// RRF truth: LockMovementSystemAndWaitForStandstill first waits until the last move has been fully passed to the
    /// movement queue (segmentsLeft is 0), then for the queue to empty. Seen on the emulation bench with M669 S50 T0.2
    /// (this scenario segments at 100 a second): after G1 X200 F6000 and M400, the user and machine positions of X are
    /// both 200
    /// </remarks>
    [Test]
    public async Task M400WaitsForEverySegmentOfASegmentedMove()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Segmented, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G90");
        await bench.Host.ExecuteCodeAsync("G1 X200 F6000");

        string reply = await bench.Host.ExecuteCodeAsync("M400");
        int steps = bench.CanMaster.ScheduledSteps(Machines.XDriver);
        float? userX = await bench.Host.ReadModelAsync(model => model.Move.Axes[0].UserPosition);

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(steps, Is.EqualTo(200 * Machines.XyStepsPerMm), "every segment had been sent when M400 answered");
            Assert.That(userX, Is.EqualTo(200.0).Within(1e-3));
        });
    }

    /// <summary>M400 takes S0 and S1, and ignores a parameter it does not use</summary>
    /// <remarks>
    /// RRF truth: ExecuteM400 reads S with TryGetLimitedUIValue('S', ..., 2), so 0 and 1 are taken, and a fraction is read as its
    /// whole part; P is never read. S1 keeps the axes the motion system owns, which only shows with several motion systems.
    /// Regression: m400-release-axes, where M400 S1 answers with nothing. Seen on the emulation bench: M400 S0, M400 S1,
    /// M400 S1.5 and M400 P3 all answer with nothing
    /// </remarks>
    [TestCase("M400 S0")]
    [TestCase("M400 S1")]
    [TestCase("M400 S1.5")]
    [TestCase("M400 P3")]
    public async Task M400TakesS0AndS1(string code)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsEmpty);
    }

    /// <summary>M400 refuses an S above 1, and a negative one</summary>
    /// <remarks>
    /// RRF truth: TryGetLimitedUIValue('S', ..., 2) refuses 2 and above as too high. It reads S with StrToU32, which takes
    /// no sign, so S-1 is refused as well. Seen on the emulation bench: M400 S2 is "parameter 'S' too high" and M400 S-1 is
    /// "expected number after 'S'". That second wording comes from the parser stopping at the minus sign, not from a
    /// judgement that -1 is not a number, so only the refusal is checked: DSF may word it as a range error
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task M400RefusesAnSOtherThan0Or1()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        string tooHigh = await bench.Host.ExecuteCodeAsync("M400 S2");
        string negative = await bench.Host.ExecuteCodeAsync("M400 S-1");

        Assert.Multiple(() =>
        {
            Assert.That(tooHigh, Reply.IsError(CodeErrors.ParameterTooHigh('S')));
            Assert.That(negative, Reply.IsError(), "a negative S is refused");
        });
    }
}
