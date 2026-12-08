using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Motion;
using DuetControlServer.Motion.Native;
using NUnit.Framework;
using SystemTests.Scenarios.Codes.Probes;

namespace SystemTests.Scenarios.Behaviour.Moves;

/// <summary>
/// What a move that watches an input carries: the CheckEndstops flag, and per driver the input to
/// stop on and what a trigger on it stops.
/// </summary>
/// <remarks>
/// <para>
/// The controller does the stopping, because it is the only place close enough to the bus for the
/// latency to be acceptable, so everything it needs has to be in the move: the board and handle of
/// the input, the group the driver belongs to, and the action. These scenarios check that what
/// <c>EndstopArming</c> decided is what the link carried.
/// </para>
/// <para>
/// An endstop move is never segmented - RepRapFirmware runs a move of a type other than 0 in one
/// piece - so these run once rather than under both segmentation settings;
/// <see cref="ScheduleMoveSegmentationTests"/> is where that is asserted. Stall endstops (M574 S3
/// and S4) are out of scope here and belong with the stall detection plan
/// </para>
/// </remarks>
[TestFixture]
public class ScheduleMoveEndstopTests : BenchFixture
{
    private const byte XDriver = Machines.XDriver, YDriver = Machines.YDriver;

    /// <summary>The second and third motors of the gantry scenarios, beside X's own driver</summary>
    private const byte SecondXDriver = 4, ThirdXDriver = 5;

    /// <summary>X on three motors, which is a gantry each of whose sides can be squared on its own</summary>
    private static readonly string GantryConfig = $"M569 P{Expansion.Driver(Machines.DriverBoard, SecondXDriver)} S1\nM569 P{Expansion.Driver(Machines.DriverBoard, ThirdXDriver)} S1\nM584 X{Expansion.Driver(Machines.DriverBoard, XDriver)}:{Expansion.Driver(Machines.DriverBoard, SecondXDriver)}:{Expansion.Driver(Machines.DriverBoard, ThirdXDriver)}";

    /// <summary>Wait for the move that watches an input, which is the one an endstop or probe armed</summary>
    private static async Task<ScheduledMove> WaitForArmedMoveAsync(Bench bench, string what)
    {
        await bench.CanMaster.WaitUntilAsync(
            () => bench.CanMaster.ScheduledMoves().Any(move => move.Has(ScheduleMoveFlags.CheckEndstops)), 20_000, what);
        return bench.CanMaster.ScheduledMoves().First(move => move.Has(ScheduleMoveFlags.CheckEndstops));
    }

    /// <summary>The driver record of a driver of the one board these scenarios configure</summary>
    private static ScheduleMoveDriver DriverOf(ScheduledMove move, byte driver)
    {
        ScheduleMoveDriver? record = move.DriverFor(Machines.DriverBoard, driver);
        Assert.That(record, Is.Not.Null, $"driver {Machines.DriverBoard}.{driver} is named in the move");
        return record!.Value;
    }

    /// <summary>
    /// A homing move on X and Y, each with a switch, is flagged to check endstops and tells each driver which switch
    /// stops it and what that switch stops: X's driver X's switch, Y's driver Y's, each its own axis
    /// </summary>
    /// <remarks>
    /// RepRapFirmware watches the switches itself: an expansion board reports a switch change to the main board, which
    /// then tells the boards to stop
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L269-L280">SwitchEndstop::HandleRemoteInputChange</see>,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Move.cpp#L2921-L3005">Move::CheckEndstops</see>), so the moves it sends say nothing about
    /// switches. DSF runs on an SBC, too far from the CAN bus to stop a move in time, so DuetCANMaster does the
    /// stopping, and each move it is sent names, per driver, the switch's board and handle, what a trigger stops and
    /// the group the driver belongs to (rrf-differences.md section 2)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task HomingMoveIsFlaggedAndTellsEachDriveWhichSwitchStopsIt()
    {
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, $"M574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}\"\nM574 Y1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 1)}\"")
                                             .StartRelativeAsync();
        Task<string> homing = bench.Host.ExecuteCodeAsync("G1 H1 X-250 Y-250 F3000");

        ScheduledMove move = await WaitForArmedMoveAsync(bench, "the homing move arriving armed");
        ScheduleMoveDriver x = DriverOf(move, XDriver), y = DriverOf(move, YDriver);

        Assert.Multiple(() =>
        {
            Assert.That((ScheduleMoveFlags)move.Header.Flags,
                        Is.EqualTo(ScheduleMoveFlags.CheckEndstops | ScheduleMoveFlags.LastPacket),
                        "the controller has to arm its stop list, and a homing move is not shaped");
            Assert.That(x.StopOnBoard, Is.EqualTo(Machines.DriverBoard), "the board carrying X's switch");
            Assert.That(x.StopOnHandle, Is.EqualTo(RemoteEndstops.HandleFor(0).All), "X's endstop handle");
            Assert.That(y.StopOnHandle, Is.EqualTo(RemoteEndstops.HandleFor(1).All),
                        "and Y's own, so one move can home both axes on their own switches");
            Assert.That((StopAction)x.StopAction, Is.EqualTo(StopAction.Group),
                        "one switch for the whole axis stops the whole axis");
            Assert.That((StopAction)y.StopAction, Is.EqualTo(StopAction.Group));
            Assert.That(x.StopGroup, Is.Zero, "the group is the logical drive, which for X is 0");
            Assert.That(y.StopGroup, Is.EqualTo(1), "and for Y is 1, so X's switch does not stop Y");
            Assert.That(x.Steps, Is.EqualTo(-250 * Machines.XyStepsPerMm),
                        "the move runs the full commanded distance; the switch is what ends it early");
        });

        bench.StopMove(move);
        await homing;
    }

    [Test]
    public async Task GantryWithASwitchPerMotorStopsEachMotorOnItsOwnSwitch()
    {
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, GantryConfig + $"\nM574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}+{Expansion.GpioIn(Machines.DriverBoard, 1)}+{Expansion.GpioIn(Machines.DriverBoard, 2)}\"")
                                             .StartRelativeAsync();
        Task<string> homing = bench.Host.ExecuteCodeAsync("G1 H1 X-250 F3000");

        ScheduledMove move = await WaitForArmedMoveAsync(bench, "the homing move arriving armed");
        byte[] drivers = [XDriver, SecondXDriver, ThirdXDriver];

        Assert.Multiple(() =>
        {
            for (int i = 0; i < drivers.Length; i++)
            {
                ScheduleMoveDriver record = DriverOf(move, drivers[i]);
                Assert.That(record.StopOnHandle, Is.EqualTo(RemoteEndstops.HandleFor(0, i).All),
                            $"motor {i} of the axis watches switch {i} of its endstop");
                Assert.That((StopAction)record.StopAction, Is.EqualTo(StopAction.Driver),
                            "each motor runs on to its own switch, which is what squares the gantry");
                Assert.That(record.StopGroup, Is.Zero, "they all belong to the one drive, so the last one stops it");
                Assert.That(record.Steps, Is.EqualTo(-250 * Machines.XyStepsPerMm));
            }
        });

        bench.StopMove(move);
        await homing;
    }

    [Test]
    public async Task MotorAlreadyOnItsSwitchIsCommandedNoStepsWhileTheRestMove()
    {
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, GantryConfig + $"\nM574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}+{Expansion.GpioIn(Machines.DriverBoard, 1)}+{Expansion.GpioIn(Machines.DriverBoard, 2)}\"")
                                             .StartRelativeAsync();

        // The middle motor is already down when the homing move starts, which is a skewed gantry
        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteEndstops.HandleFor(0, 1), active: true);
        await bench.Host.WaitForModelAsync(model => model.Sensors.Endstops[0]!.Triggered, true,
                                           "sensors.endstops[0].triggered");
        Task<string> homing = bench.Host.ExecuteCodeAsync("G1 H1 X-250 F3000");

        ScheduledMove move = await WaitForArmedMoveAsync(bench, "the homing move arriving armed");

        Assert.Multiple(() =>
        {
            Assert.That(DriverOf(move, SecondXDriver).Steps, Is.Zero,
                        "the motor sitting on its switch has nowhere useful to go");
            Assert.That(DriverOf(move, SecondXDriver).StopOnHandle, Is.EqualTo(RemoteEndstops.HandleFor(0, 1).All),
                        "it is still named, so it is still enabled and the controller knows not to stop it twice");
            Assert.That(DriverOf(move, XDriver).Steps, Is.EqualTo(-250 * Machines.XyStepsPerMm),
                        "the sides that are not down still run on, which is what squares the gantry");
            Assert.That(DriverOf(move, ThirdXDriver).Steps, Is.EqualTo(-250 * Machines.XyStepsPerMm));
        });

        bench.StopMove(move);
        await homing;
    }

    [Test]
    public async Task AxisWithFewerSwitchesThanMotorsStopsAsAWhole()
    {
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, GantryConfig + $"\nM574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}+{Expansion.GpioIn(Machines.DriverBoard, 1)}\"")
                                             .StartRelativeAsync();
        Task<string> homing = bench.Host.ExecuteCodeAsync("G1 H1 X-250 F3000");

        ScheduledMove move = await WaitForArmedMoveAsync(bench, "the homing move arriving armed");

        Assert.Multiple(() =>
        {
            foreach (byte driver in new[] { XDriver, SecondXDriver, ThirdXDriver })
            {
                ScheduleMoveDriver record = DriverOf(move, driver);
                Assert.That(record.StopOnHandle, Is.EqualTo(RemoteEndstops.HandleFor(0).All),
                            "with no switch of its own to run on to, every motor watches the one endstop");
                Assert.That((StopAction)record.StopAction, Is.EqualTo(StopAction.Group),
                            "so a trigger stops the whole drive rather than one motor of it");
                Assert.That(record.StopGroup, Is.Zero);
            }
        });

        bench.StopMove(move);
        await homing;
    }

    [Test]
    public async Task CoupledGeometryStopsEveryDriveOfTheSet()
    {
        // On a CoreXY, holding X still needs both motors, so X's switch has to stop both
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, $"M669 K1\nM574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}\"")
                                             .StartRelativeAsync();
        Task<string> homing = bench.Host.ExecuteCodeAsync("G1 H1 X-250 F3000");

        ScheduledMove move = await WaitForArmedMoveAsync(bench, "the homing move arriving armed");

        Assert.Multiple(() =>
        {
            foreach (byte driver in new[] { XDriver, YDriver })
            {
                ScheduleMoveDriver record = DriverOf(move, driver);
                Assert.That(record.StopOnHandle, Is.EqualTo(RemoteEndstops.HandleFor(0).All),
                            "both motors of the pair watch X's switch");
                Assert.That((StopAction)record.StopAction, Is.EqualTo(StopAction.Group),
                            "stopping one of them would drag the head diagonally into the switch");
                Assert.That(record.StopGroup, Is.Zero, "the group is X, whose endstop they are watching");
            }
        });

        bench.StopMove(move);
        await homing;
    }

    [Test]
    public async Task ProbingMoveWatchesTheProbeAndStopsEverything()
    {
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, $"M558 K0 P8 C\"{Expansion.GpioIn(Machines.DriverBoard, 2)}\" F300 H5")
                                             .StartRelativeAsync();
        Task<string> probing = bench.Host.ExecuteCodeAsync("G30");

        ScheduledMove dive = await WaitForArmedMoveAsync(bench, "the probing move arriving armed");
        ScheduleMoveDriver z = dive.Drivers.Single();

        Assert.Multiple(() =>
        {
            Assert.That((ScheduleMoveFlags)dive.Header.Flags,
                        Is.EqualTo(ScheduleMoveFlags.CheckEndstops | ScheduleMoveFlags.LastPacket));
            Assert.That(z.StopOnBoard, Is.EqualTo(Machines.DriverBoard), "the board carrying the probe");
            Assert.That(z.StopOnHandle, Is.EqualTo(RemoteProbes.HandleFor(0).All),
                        "a probe is watched under its own handle rather than an endstop's");
            Assert.That((StopAction)z.StopAction, Is.EqualTo(StopAction.All),
                        "there is one probe for the machine, so a touch stops the whole move");
            Assert.That(z.StopGroup, Is.EqualTo(ScheduleMovePacket.NoStopGroup),
                        "stopping everything needs no group to stop");
            Assert.That(z.Steps, Is.Negative, "the dive goes down towards the bed");
        });

        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteProbes.HandleFor(0), active: true);
        bench.StopMove(dive);
        await probing;
    }

    [Test]
    public async Task IndividualMotorMoveIsNotFlaggedAndWatchesNothing()
    {
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, $"M574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}\"")
                                             .StartRelativeAsync();

        // H2 moves the motors directly and deliberately ignores the endstops
        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G1 H2 X5 F600");

        ScheduledMove move = moves.Single();
        Assert.Multiple(() =>
        {
            Assert.That((ScheduleMoveFlags)move.Header.Flags, Is.EqualTo(ScheduleMoveFlags.LastPacket),
                        "nothing is watched, and an isolated move is not shaped either");
            Assert.That(move.Drivers.Single().Steps, Is.EqualTo(5 * Machines.XyStepsPerMm));
        });
        MoveCapture.AssertWatchesNothing(move.Drivers.Single(), "an H2 move stops on nothing");
    }

    /// <summary>
    /// The controller stops a move on a switch, and the position is put where the axis was when the switch fired, not
    /// where the report of the stop found it
    /// </summary>
    /// <remarks>
    /// RepRapFirmware decides on its main board: the expansion board's report of the switch carries the time it
    /// fired
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L269-L280">SwitchEndstop::HandleRemoteInputChange</see>),
    /// and the main board works out the steps each drive had made by then and has the boards stop and step back
    /// to that count
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Move.cpp#L3277-L3316">Move::StopAxisOrExtruder</see>).
    /// DSF runs on an SBC, too far from the CAN bus to stop a move in time, so DuetCANMaster stops the drivers
    /// itself and reports the step clock the switch fired at, from which DSF sets the position (endstops.md,
    /// rrf-differences.md section 2). Either way the axis ends where the switch fired: here the report arrives at
    /// 40 mm for a switch that fired at 10 mm, so a position taken from the report would be 30 mm out
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task AMoveStoppedByASwitchEndsWhereTheSwitchFired()
    {
        const float firedAt = 10.0f, reportedAt = 40.0f;
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, $"M574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}\"")
                                             .StartRelativeAsync();
        await ProbeSetup.WaitForClockSyncAsync(bench);
        Task<string> stopping = bench.Host.ExecuteCodeAsync("G1 H4 X-100 F3000");

        ScheduledMove move = await WaitForArmedMoveAsync(bench, "the move arriving armed");
        uint fired = ClockAt(move, firedAt), reported = ClockAt(move, reportedAt);
        await bench.CanMaster.WaitUntilAsync(() => (int)(bench.CanMaster.Clock.MasterClock - reported) > 0, 20_000,
                                             $"the move reaching {reportedAt} mm");
        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteEndstops.HandleFor(0), active: true);
        bench.CanMaster.InjectMotionStopped(fired, move.MoveId, move.Drivers.Select(d => (d.BoardAddress, d.DriverNumber)).ToArray());

        Assert.That(await stopping, Reply.IsEmpty);
        Assert.That(await bench.Host.SettledNumberAsync(model => model.Move.Axes[0].MachinePosition, -firedAt),
                    Is.EqualTo(-firedAt).Within(1.0 / Machines.XyStepsPerMm), "X is where the switch fired");
    }

    /// <summary>The step clock at which an armed move that starts from rest has covered a distance</summary>
    private static uint ClockAt(ScheduledMove move, float distance)
    {
        ScheduleMoveHeader header = move.Header;
        Assert.That(distance, Is.InRange(0.0f, header.DecelStartDistance), "the distance is reached before the move decelerates");
        double clocks = distance <= header.AccelDistance
            ? Math.Sqrt(2.0 * distance / header.Acceleration)
            : header.AccelClocks + ((distance - header.AccelDistance) / header.TopSpeed);
        return header.WhenToExecute + (uint)Math.Round(clocks);
    }

    /// <summary>
    /// Before a homing move, each remote switch's board is asked to watch the switch, and the state in its answer is
    /// the state the move starts from
    /// </summary>
    /// <remarks>
    /// RRF SwitchEndstop::PrimeAxis calls CanInterface::EnableHandle for every switch not on the main board: a
    /// ChangeInputMonitor with actionDoMonitor and a parameter of 0, whose reply's extra byte is the switch's state.
    /// The emulation bench shows one such request per switch before the homing move (docs/devel/KNOWN_BUGS.md, Endstops).
    /// Here the middle switch is pressed without its board having reported it, so only the answer can tell the move
    /// that its motor is already down
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task EachSwitchsBoardIsAskedForItsStateBeforeAHomingMove()
    {
        RemoteInputHandle pressed = RemoteEndstops.HandleFor(0, 1);
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, GantryConfig + $"\nM574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}+{Expansion.GpioIn(Machines.DriverBoard, 1)}+{Expansion.GpioIn(Machines.DriverBoard, 2)}\"")
                                             .WithController(canMaster => canMaster.OnCanMessage(
                (ushort)CanMessageType.ChangeInputMonitorV1, (fake, header, payload) =>
                {
                    CanMessageChangeInputMonitorV1 request = CanMessageSerializer.Deserialize<CanMessageChangeInputMonitorV1>(payload);
                    fake.InjectStandardReply(header, extra: request.Handle.All == pressed.All ? (byte)1 : (byte)0);
                }))
                                             .StartRelativeAsync();
        Task<string> homing = bench.Host.ExecuteCodeAsync("G1 H1 X-250 F3000");

        ScheduledMove move = await WaitForArmedMoveAsync(bench, "the homing move arriving armed");
        var requests = bench.CanMaster.CanMessages<CanMessageChangeInputMonitorV1>();
        Assert.Multiple(() =>
        {
            Assert.That(requests.Select(request => request.Board), Has.All.EqualTo(Machines.DriverBoard), "each switch's own board");
            Assert.That(requests.Select(request => request.Message.Handle.All),
                        Is.EquivalentTo(new[] { RemoteEndstops.HandleFor(0, 0).All, RemoteEndstops.HandleFor(0, 1).All, RemoteEndstops.HandleFor(0, 2).All }),
                        "one request per switch, before the move goes out");
            Assert.That(requests.Select(request => request.Message.Action), Has.All.EqualTo(CanMessageChangeInputMonitorV1.ActionDoMonitor));
            Assert.That(requests.Select(request => request.Message.Param), Has.All.Zero);
            Assert.That(DriverOf(move, SecondXDriver).Steps, Is.Zero, "the board said the middle switch is pressed");
            Assert.That(DriverOf(move, XDriver).Steps, Is.EqualTo(-250 * Machines.XyStepsPerMm));
            Assert.That(DriverOf(move, ThirdXDriver).Steps, Is.EqualTo(-250 * Machines.XyStepsPerMm));
        });

        bench.StopMove(move);
        await homing;
    }

    /// <summary>A board that refuses to watch a switch before a homing move fails the move with its reply, and nothing moves</summary>
    /// <remarks>
    /// RRF SwitchEndstop::PrimeAxis throws the reply of an EnableHandle that is not ok, before the move is queued. The
    /// refusal is Duet3Expansion's InputMonitor::Change for a handle the board does not have, which is what a board
    /// that reset and lost its monitors answers
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ABoardRefusingToWatchItsSwitchFailsTheHomingMove()
    {
        string refusal = $"Board {Machines.DriverBoard} does not have input handle {RemoteEndstops.HandleFor(0).All:x4}";
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, $"M574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}\"")
                                             .WithController(canMaster => canMaster.ReportWith<CanMessageChangeInputMonitorV1>(refusal, CodeResult.Error))
                                             .StartRelativeAsync();

        string reply = await bench.Host.ExecuteCodeAsync("G1 H1 X-10 F3000");

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(refusal));
            Assert.That(bench.CanMaster.CanMessages<CanMessageChangeInputMonitorV1>(), Has.Count.EqualTo(1), "the board was asked");
            Assert.That(bench.CanMaster.ScheduledMoves(), Is.Empty, "and the move never went out");
        });
    }

    /// <summary>
    /// A homing move on a probe standing in for the endstop has the probe's board report every 2 ms while it runs, and
    /// every 25 ms again once it has stopped
    /// </summary>
    /// <remarks>
    /// RepRapFirmware creates a remote probe reporting every 2 ms
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/RemoteZProbe.cpp#L168">RemoteZProbe::Create</see>),
    /// and switches it to 2 ms at the start of each probing move and to 25 ms at the end
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/RemoteZProbe.cpp#L94-L138">RemoteZProbe::SetProbing</see>),
    /// but leaves it alone when a homing move uses the probe as Z's endstop
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/ZProbeEndstop.cpp#L28-L34">ZProbeEndstop::PrimeAxis</see>).
    /// Such a homing move gets a report every 2 ms until the first G30 or G29, and every 25 ms after it. DSF asks
    /// for 2 ms before every move that may stop on the probe, homing included, and 25 ms otherwise
    /// (rrf-differences.md section 2.4)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task HomingOnAProbeHasItsBoardReportQuickly()
    {
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, $"M558 K0 P8 C\"{Expansion.GpioIn(Machines.DriverBoard, 2)}\" F300 H5\nM574 Z1 S2")
                                             .StartRelativeAsync();
        Task<string> homing = bench.Host.ExecuteCodeAsync("G1 H1 Z-250 F600");

        ScheduledMove move = await WaitForArmedMoveAsync(bench, "the homing move arriving armed");
        uint[] whileMoving = [.. bench.CanMaster.CanMessages<CanMessageChangeInputMonitorV1>().Select(change => change.Message.Param)];
        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteProbes.HandleFor(0), active: true);
        bench.StopMove(move);
        await homing;

        var changes = bench.CanMaster.CanMessages<CanMessageChangeInputMonitorV1>();
        Assert.Multiple(() =>
        {
            Assert.That(whileMoving, Is.EqualTo(new[] { ProbeArming.ActiveReportInterval }), "2 ms before the move goes out");
            Assert.That(changes.Select(change => change.Board), Has.All.EqualTo(Machines.DriverBoard));
            Assert.That(changes.Select(change => change.Message.Handle.All), Has.All.EqualTo(RemoteProbes.HandleFor(0).All));
            Assert.That(changes.Select(change => change.Message.Action), Has.All.EqualTo(CanMessageChangeInputMonitorV1.ActionChangeMinInterval));
            Assert.That(changes.Select(change => change.Message.Param),
                        Is.EqualTo(new[] { ProbeArming.ActiveReportInterval, ProbeArming.InactiveReportInterval }), "and 25 ms once it has stopped");
        });
    }
}
