using System.Linq;
using System.Threading.Tasks;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Motion;
using DuetControlServer.Motion.Native;
using NUnit.Framework;
using static SystemTests.Scenarios.Codes.Probes.ProbeSetup;

namespace SystemTests.Scenarios.Behaviour.Moves;

/// <summary>
/// The wind-back after an endstop stops a move: what the board carrying the stopped driver is told,
/// and where the machine believes it is afterwards
/// </summary>
/// <remarks>
/// RRF CanMotion::GetUrgentMessage sends RevertPosition with finalStepCounts the net steps the
/// driver had taken when the endstop fired (DriveMovement::GetNetStepsTakenThisMove), evaluated at
/// the trigger time, and clocksAllowed BasicDriverPositionRevertMillis. The expansion board winds back whatever it took beyond that
/// (Move::RevertPosition)
/// </remarks>
[TestFixture]
public class EndstopRevertTests : BenchFixture
{
    /// <summary>Speed of the moves that run into the switch, mm/s</summary>
    private const float SearchSpeed = 10.0f;

    /// <summary>How far the moves would go if nothing stopped them, mm</summary>
    private const float SearchTravel = 100.0f;

    /// <summary>How far into a move the switch closes, mm; well inside its constant-speed phase</summary>
    private const float SwitchAt = 25.0f;

    private static Task<Bench> StartAsync()
        => Bench.With(Machines.X, XEndstopLine).StartRelativeAsync();

    /// <summary>Start a move that runs towards the X switch, and wait for it to be scheduled</summary>
    private static async Task<(Task<string> Code, ScheduledMove Move)> StartSearchAsync(Bench bench, int moveType,
                                                                                         float speed = SearchSpeed)
    {
        Task<string> code = bench.Host.ExecuteCodeAsync($"G1 H{moveType} X{-SearchTravel} F{speed * 60}");
        ScheduledMove move = (await bench.WaitForMovesAsync(1, "the move towards the switch")).Last();
        Assert.That(move.Has(ScheduleMoveFlags.CheckEndstops), "the move watches the switch");
        return (code, move);
    }

    /// <summary>Wait until the switch closes, then report it and the stop as the controller would</summary>
    /// <param name="bench">The bench</param>
    /// <param name="move">The move the switch stops</param>
    private static async Task CloseSwitchAsync(Bench bench, ScheduledMove move)
    {
        uint closesAt = move.WhenReaching(SwitchAt);
        await bench.CanMaster.WaitUntilAsync(() => (int)(bench.CanMaster.Clock.MasterClock - closesAt) > 0, 20_000,
                                             $"the move reaching {SwitchAt} mm");
        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteEndstops.HandleFor(0), active: true);
        bench.CanMaster.InjectMotionStopped(closesAt, move.MoveId, (Machines.DriverBoard, Machines.XDriver));
    }

    /// <summary>The one RevertPosition sent, checked for the board, driver and duration</summary>
    private static CanMessageRevertPosition TheRevert(Bench bench)
    {
        var reverts = bench.CanMaster.CanMessages<CanMessageRevertPosition>();
        Assert.That(reverts, Has.Count.EqualTo(1), "one RevertPosition for the one board whose driver stopped");
        Assert.Multiple(() =>
        {
            Assert.That(reverts[0].Board, Is.EqualTo(Machines.DriverBoard), "sent to the board carrying X's driver");
            Assert.That(reverts[0].Message.WhichDrives, Is.EqualTo(1u << Machines.XDriver), "naming X's driver alone");
            Assert.That(reverts[0].Message.ClocksAllowed,
                        Is.EqualTo((uint)(EndstopCorrection.BasicRevertMillis * MotionLimits.StepClockRate / 1000)),
                        "RRF's BasicDriverPositionRevertMillis to wind back in");
        });
        return reverts[0].Message;
    }

    /// <summary>X's user position in microsteps</summary>
    private static async Task<float> XStepsAsync(Bench bench)
        => await bench.Host.ReadModelAsync(model => model.Move.Axes[0].UserPosition ?? float.NaN) * Machines.XyStepsPerMm;

    /// <summary>
    /// An endstop move after an input-shaped move is not sent until the boards have run the shaped
    /// move's shaping tail
    /// </summary>
    /// <remarks>
    /// An expansion board counts the steps a revert is measured against from the moment the drive was
    /// last idle (Duet3Expansion Move.cpp, positionAtMoveStart), so an endstop move that reaches it
    /// while the previous move's shaped tail is still running would have that tail counted as part of
    /// it, and the revert would wind the motor back by the whole previous move. RRF holds the endstop
    /// move back until no drive has motion pending, which includes the shaping tail
    /// (Move::WaitingForAllMovesFinished)
    /// </remarks>
    [Test]
    public async Task EndstopMoveAfterAShapedMoveWaitsForTheShapingTail()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.X, XEndstopLine, "M593 P\"zvd\" F40").SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G91"));

        float tailSeconds = await bench.Host.ReadModelAsync(model => model.Move.Shaping.Delays[^1]);
        uint tail = (uint)(tailSeconds * MotionLimits.StepClockRate);
        Assert.That(tail, Is.GreaterThan(0u), "the ZVD shaper spreads a move over a tail");

        await bench.Host.ExecuteCodeAsync($"G1 X{SearchTravel / 2}");
        Task<string> homing = bench.Host.ExecuteCodeAsync($"G1 H1 X{-SearchTravel / 20} F{SearchSpeed * 60}");
        await timeline.RunUntilAsync(() => Task.FromResult(bench.CanMaster.ScheduledMoves().Count > 0), "the shaped move being sent");
        ScheduledMove shaped = bench.CanMaster.ScheduledMoves()[0];
        Assert.That(shaped.Has(ScheduleMoveFlags.UseInputShaping), "the move before the endstop move is shaped");

        uint midTail = shaped.StartTime + shaped.TotalClocks + (tail / 2);
        await timeline.RunUntilAsync(() => Task.FromResult((int)(bench.CanMaster.Clock.MasterClock - midTail) >= 0),
                                     "the shaped move's tail being half run");
        await Task.Delay(StandstillWaits.Settle);
        Assert.That(bench.CanMaster.ScheduledMoves(), Has.Count.EqualTo(1),
                    "the endstop move is held back while the boards are still running the shaped move's tail");

        await timeline.RunUntilAsync(() => Task.FromResult(bench.CanMaster.ScheduledMoves().Count > 1), "the endstop move being sent");
        Assert.That((int)(bench.CanMaster.Clock.MasterClock - (shaped.StartTime + shaped.TotalClocks + tail)), Is.GreaterThanOrEqualTo(0),
                    "the endstop move is sent once the shaped move's tail has run");
        await timeline.WhileRunningAsync(() => homing);
    }

    /// <summary>
    /// A stop that says when the switch closed winds the driver back to the steps it had taken then,
    /// and homes the axis from there
    /// </summary>
    [Test]
    public async Task HomingStopWithATimestampRevertsToWhereTheSwitchClosed()
    {
        await using Bench bench = await StartAsync();
        (Task<string> homing, ScheduledMove move) = await StartSearchAsync(bench, 1);
        await CloseSwitchAsync(bench, move);
        Assert.That(await homing, Reply.IsEmpty, "the homing move ends at the switch");

        CanMessageRevertPosition revert = TheRevert(bench);
        Assert.That(revert.FinalStepCounts[0], Is.EqualTo(-SwitchAt * Machines.XyStepsPerMm).Within(1),
                    "the steps X had taken when the switch closed, in the move's direction");

        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].Homed), Is.True, "X is homed");
        Assert.That(await XStepsAsync(bench), Is.Zero, "X is at its switch, the low end of the axis");
        Assert.That(await bench.Host.SettledNumberAsync(model => model.Move.Axes[0].MachinePosition, 0.0), Is.Zero.Within(1e-3),
                    "move.axes[0].machinePosition is the homed position too");

        var next = await bench.RunMoveAsync("G1 X10");
        Assert.That(next.Steps(Machines.XDriver), Is.EqualTo(10 * Machines.XyStepsPerMm),
                    "the next move is planned from where the board was wound back to");
    }

    /// <summary>
    /// A move that is not homing leaves the axis where the board was told it stopped
    /// </summary>
    [Test]
    public async Task StopWithATimestampLeavesTheAxisWhereTheBoardWasWoundBackTo()
    {
        await using Bench bench = await StartAsync();
        (Task<string> search, ScheduledMove move) = await StartSearchAsync(bench, 4);
        await CloseSwitchAsync(bench, move);
        Assert.That(await search, Reply.IsEmpty, "the move ends at the switch");

        CanMessageRevertPosition revert = TheRevert(bench);
        Assert.That(revert.FinalStepCounts[0], Is.EqualTo(-SwitchAt * Machines.XyStepsPerMm).Within(1),
                    "the steps X had taken when the switch closed");
        Assert.That(await XStepsAsync(bench), Is.EqualTo(revert.FinalStepCounts[0]).Within(0.01),
                    "move.axes[0].userPosition is where the board was wound back to");
    }

    /// <summary>
    /// A switch that closes while the move is still accelerating, reported once the move is running at
    /// constant speed, winds the driver back to where the switch closed rather than to where the
    /// acceleration ended
    /// </summary>
    [Test]
    public async Task StopReportedAfterTheMoveHasLeftThePhaseItFiredInRevertsToWhereTheSwitchClosed()
    {
        const float speed = 100.0f, closesAt = 4.0f, reportedAt = 15.0f;
        await using Bench bench = await StartAsync();
        (Task<string> search, ScheduledMove move) = await StartSearchAsync(bench, 4, speed);
        Assert.That(move.Header.AccelDistance, Is.InRange(closesAt, reportedAt),
                    "the switch closes while X accelerates, and the stop is reported once it no longer does");
        uint whenClosed = move.WhenReaching(closesAt), whenReported = move.WhenReaching(reportedAt);
        await bench.CanMaster.WaitUntilAsync(() => (int)(bench.CanMaster.Clock.MasterClock - whenReported) > 0, 20_000,
                                             $"the move reaching {reportedAt} mm");
        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteEndstops.HandleFor(0), active: true);
        bench.CanMaster.InjectMotionStopped(whenClosed, move.MoveId, (Machines.DriverBoard, Machines.XDriver));
        Assert.That(await search, Reply.IsEmpty, "the move ends at the switch");

        CanMessageRevertPosition revert = TheRevert(bench);
        Assert.That(revert.FinalStepCounts[0], Is.EqualTo(-closesAt * Machines.XyStepsPerMm).Within(1),
                    "the steps X had taken when the switch closed");
        Assert.That(await XStepsAsync(bench), Is.EqualTo(revert.FinalStepCounts[0]).Within(0.01),
                    "move.axes[0].userPosition is where the board was wound back to");
    }

    /// <summary>
    /// A switch that was already closed when the move arrived stops it at its start, which is the
    /// trigger time DuetCANMaster reports for it: the driver took no steps, and the axis stays where it
    /// was
    /// </summary>
    [Test]
    public async Task StopAtTheMoveStartRevertsToWhereTheMoveStarted()
    {
        await using Bench bench = await StartAsync();

        (Task<string> search, ScheduledMove move) = await StartSearchAsync(bench, 4);
        bench.CanMaster.InjectMotionStopped(move.Header.WhenToExecute, move.MoveId, (Machines.DriverBoard, Machines.XDriver));
        Assert.That(await search, Reply.IsEmpty, "the move ends at the switch");

        CanMessageRevertPosition revert = TheRevert(bench);
        Assert.That(revert.FinalStepCounts[0], Is.Zero, "X took no steps");
        Assert.That(await XStepsAsync(bench), Is.Zero, "move.axes[0].userPosition is where the move started");
    }
}
