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
/// the trigger time or, without one, at the present (EndstopHitDetails::SetAction), and clocksAllowed
/// BasicDriverPositionRevertMillis. The expansion board winds back whatever it took beyond that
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

    /// <summary>The longest a stop report may take to reach DuetControlServer, in step clocks</summary>
    private const uint ReportLatencyAllowance = (uint)MotionLimits.StepClockRate;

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
    /// <param name="withTimestamp">Whether the stop carries the time the switch closed</param>
    /// <returns>The master step clock when the stop was reported</returns>
    private static async Task<uint> CloseSwitchAsync(Bench bench, ScheduledMove move, bool withTimestamp)
    {
        uint closesAt = move.WhenReaching(SwitchAt);
        await bench.CanMaster.WaitUntilAsync(() => (int)(bench.CanMaster.Clock.MasterClock - closesAt) > 0, 20_000,
                                             $"the move reaching {SwitchAt} mm");
        uint reportedAt = bench.CanMaster.Clock.MasterClock;
        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteEndstops.HandleFor(0), active: true);
        bench.CanMaster.InjectMotionStopped(withTimestamp ? closesAt : 0, move.MoveId, (Machines.DriverBoard, Machines.XDriver));
        return reportedAt;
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
    /// A stop that says when the switch closed winds the driver back to the steps it had taken then,
    /// and homes the axis from there
    /// </summary>
    [Test]
    public async Task HomingStopWithATimestampRevertsToWhereTheSwitchClosed()
    {
        await using Bench bench = await StartAsync();
        await WaitForClockSyncAsync(bench);

        (Task<string> homing, ScheduledMove move) = await StartSearchAsync(bench, 1);
        await CloseSwitchAsync(bench, move, withTimestamp: true);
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
        await WaitForClockSyncAsync(bench);

        (Task<string> search, ScheduledMove move) = await StartSearchAsync(bench, 4);
        await CloseSwitchAsync(bench, move, withTimestamp: true);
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
        await WaitForClockSyncAsync(bench);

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
    /// A stop without a timestamp winds the driver back to where it was when the stop was reported,
    /// not to where its last finished phase of the move left it
    /// </summary>
    [Test]
    public async Task StopWithoutATimestampRevertsToWhereTheDriveWasWhenReported()
    {
        await using Bench bench = await StartAsync();
        await WaitForClockSyncAsync(bench);

        (Task<string> search, ScheduledMove move) = await StartSearchAsync(bench, 4);
        uint reportedAt = await CloseSwitchAsync(bench, move, withTimestamp: false);
        Assert.That(await search, Reply.IsEmpty, "the move ends at the switch");

        CanMessageRevertPosition revert = TheRevert(bench);
        double stepsWhenReported = move.DistanceWhileCruisingAt(reportedAt) * Machines.XyStepsPerMm;
        double stepsSoonAfter = move.DistanceWhileCruisingAt(reportedAt + ReportLatencyAllowance) * Machines.XyStepsPerMm;
        Assert.That(-revert.FinalStepCounts[0], Is.InRange(stepsWhenReported - 1, stepsSoonAfter),
                    "the steps X had taken by the time the stop reached DuetControlServer");
        Assert.That(await XStepsAsync(bench), Is.EqualTo(revert.FinalStepCounts[0]).Within(0.01),
                    "move.axes[0].userPosition is where the board was wound back to");
    }
}
