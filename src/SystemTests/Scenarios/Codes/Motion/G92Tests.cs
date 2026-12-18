using System;
using System.Linq;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Motion;
using NUnit.Framework;
using SystemTests.Scenarios.Codes.Compensation;
using SystemTests.Scenarios.Codes.Probes;
using static System.FormattableString;

namespace SystemTests.Scenarios.Codes.Motion;

/// <summary>
/// G92, setting the position, asserted against RepRapFirmware's GCodes3.cpp SetPositions and the regression suite's
/// g92-set-user-position and g92-set-extruder-position references
/// </summary>
[TestFixture]
[GCode("G92")]
public class G92Tests : BenchFixture
{
    /// <summary>Tool 0's X and Y offsets, mm (G10 P0)</summary>
    private const float ToolXOffset = 10.0f, ToolYOffset = -5.0f;

    /// <summary>Tool 0 driving extruder 0 with offsets in X and Y, selected</summary>
    private static readonly ConfigPart OffsetTool = Invariant($"M563 P0 D0\nG10 P0 X{ToolXOffset} Y{ToolYOffset}\nT0");

    /// <summary>The M208 limits applied to positions, which every machine turns off</summary>
    private static readonly ConfigPart Limited = "M564 S1";

    /// <summary>An axis' user position</summary>
    private static Task<float?> UserPositionAsync(Bench bench, int axis)
        => bench.Host.ReadModelAsync(model => model.Move.Axes[axis].UserPosition);

    /// <summary>An axis' machine position once it has settled at the expected value, or its last reading</summary>
    private static Task<double> MachinePositionAsync(Bench bench, int axis, double expected)
        => bench.Host.SettledNumberAsync(model => model.Move.Axes[axis].MachinePosition, expected);

    /// <summary>
    /// An X or Y axis' step position once it has settled at the steps of the expected machine position, or its last
    /// reading
    /// </summary>
    private static Task<double> StepPositionAsync(Bench bench, int axis, double machinePosition)
        => bench.Host.SettledNumberAsync(model => model.Move.Axes[axis].StepPos, machinePosition * Machines.XyStepsPerMm);

    /// <summary>An axis' step position once it has settled at the expected count, or its last reading</summary>
    private static Task<double> StepsAsync(Bench bench, int axis, double steps)
        => bench.Host.SettledNumberAsync(model => model.Move.Axes[axis].StepPos, steps);

    /// <summary>Whether an axis counts as homed</summary>
    private static Task<bool> HomedAsync(Bench bench, int axis)
        => bench.Host.ReadModelAsync(model => model.Move.Axes[axis].Homed);

    /// <summary>move.motionSystems[0].userPosition, empty when there is no motion system</summary>
    private static Task<float[]> MotionSystemPositionAsync(Bench bench)
        => bench.Host.ReadModelAsync(
            model => model.Move.MotionSystems.Count > 0 ? [.. model.Move.MotionSystems[0].UserPosition] : Array.Empty<float>());

    /// <summary>
    /// G92 sets the current position without motion: the user position and, with no offsets in
    /// play, the machine position of the named axis take the given value and other axes keep theirs
    /// </summary>
    /// <remarks>RRF GCodes3.cpp SetPositions writes currentUserPosition for the axes mentioned;
    /// Move.cpp reports userPosition and machinePosition</remarks>
    [Test]
    public async Task G92SetsUserAndMachinePosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);

        Axis axis0 = await bench.Host.ReadModelAsync(model => model.Move.Axes[0]);
        Axis axis1 = await bench.Host.ReadModelAsync(model => model.Move.Axes[1]);

        await bench.Host.ExecuteCodeAsync("G1 X10 F6000");
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.Host.ExecuteCodeAsync("G92 X50");

        Assert.Multiple(() =>
        {
            Assert.That(axis0.UserPosition, Is.EqualTo(50.0).Within(1e-3),
                        "G92 X50 sets move.axes[0].userPosition (RRF GCodes3.cpp SetPositions)");
            Assert.That(axis1.UserPosition, Is.EqualTo(0.0).Within(1e-3),
                        "G92 X50 leaves move.axes[1].userPosition alone (RRF GCodes3.cpp SetPositions)");
        });
        await bench.WaitForMachinePositionAsync(0, 50.0);
        Assert.That(axis0.MachinePosition, Is.EqualTo(50.0).Within(1e-3),
                    "with no offsets G92 X50 sets move.axes[0].machinePosition too (RRF Move.cpp machinePosition)");
    }

    /// <summary>
    /// G92 naming several axes sets each of them, replies with nothing, sends nothing on the bus and marks the named
    /// axes homed
    /// </summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions, axesHomed |= Kinematics::AxesAssumedHomed. Reference g92-set-user-position:
    /// "G92 X10 Y10 Z5" replies with nothing, produces no CAN traffic and sets userPosition, machinePosition and homed
    /// </remarks>
    [Test]
    public async Task G92SetsSeveralAxesWithoutMoving()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);

        Assert.That(await bench.Host.ExecuteCodeAsync("G92 X10 Y20"), Reply.IsEmpty, "G92 replies with nothing");

        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(10.0f).Within(1e-3f), "move.axes[0].userPosition");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(20.0f).Within(1e-3f), "move.axes[1].userPosition");
            Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 1, 20.0), Is.EqualTo(20.0).Within(1e-3), "move.axes[1].machinePosition");
            Assert.That(await StepPositionAsync(bench, 0, 10.0), Is.EqualTo(10 * Machines.XyStepsPerMm), "move.axes[0].stepPos");
            Assert.That(await StepPositionAsync(bench, 1, 20.0), Is.EqualTo(20 * Machines.XyStepsPerMm), "move.axes[1].stepPos");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].Homed), Is.True, "move.axes[0].homed");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[1].Homed), Is.True, "move.axes[1].homed");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "G92 puts nothing on the bus");
        });
    }

    /// <summary>G92 reports the new position in the motion system's user position too</summary>
    /// <remarks>Reference g92-set-user-position: move.motionSystems[0].userPosition[0..2] follow the axes</remarks>
    [Test]
    public async Task G92SetsTheMotionSystemUserPosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);

        await bench.Host.ExecuteCodeAsync("G92 X10 Y20");

        float[] position = await MotionSystemPositionAsync(bench);
        Assert.That(position, Has.Length.GreaterThanOrEqualTo(2), "move.motionSystems[0].userPosition holds the axes");
        Assert.That(position[..2], Is.EqualTo(new[] { 10.0f, 20.0f }).Within(1e-3f), "move.motionSystems[0].userPosition");
    }

    /// <summary>
    /// The motion system's user position is the axes' user position, so the workplace origin and the tool offset
    /// move it as G92 sets it
    /// </summary>
    /// <remarks>
    /// RRF reports motionSystems[].userPosition from raw.coords, the head position in machine coordinates
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/RawMove.cpp#L34-L39">MovementState::objectModelArrayTable</see>),
    /// which is a bug (https://github.com/Duet3D/RepRapFirmware/issues/1352). On the emulation bench, after
    /// "G10 L2 P1 X20", "G92 X50" makes it 50 while move.axes[0].userPosition is 30; with "G10 P0 X5" and T0, "G92 X50"
    /// makes it 45; references g53-machine-coordinates, g68-rotate-coordinates and g29-probe-on-mapped-tool-carriage
    /// record RRF's value. DSF reports the axes' user positions
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task TheMotionSystemUserPositionIsTheAxesUserPosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, OffsetTool);
        await bench.Host.ExecuteCodeAsync("G10 L2 P1 X20 Y30");

        await bench.Host.ExecuteCodeAsync("G92 X50 Y60");

        float[] position = await MotionSystemPositionAsync(bench);
        Assert.That(position, Has.Length.GreaterThanOrEqualTo(2), "move.motionSystems[0].userPosition holds the axes");
        Assert.That(position[0], Is.EqualTo(30.0f).Within(1e-3f), "move.motionSystems[0].userPosition[0]");
        Assert.That(position[1], Is.EqualTo(30.0f).Within(1e-3f), "move.motionSystems[0].userPosition[1]");
        Assert.That(position[0], Is.EqualTo(await UserPositionAsync(bench, 0)).Within(1e-3f), "move.axes[0].userPosition");
        Assert.That(position[1], Is.EqualTo(await UserPositionAsync(bench, 1)).Within(1e-3f), "move.axes[1].userPosition");
    }

    /// <summary>Only the axes G92 names count as homed</summary>
    /// <remarks>RRF GCodes3.cpp SetPositions passes only axesIncluded to Kinematics::AxesAssumedHomed</remarks>
    [Test]
    public async Task G92HomesOnlyTheAxesItNames()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);

        await bench.Host.ExecuteCodeAsync("G92 X5");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].Homed), Is.True, "G92 X5 homes X");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[1].Homed), Is.False, "G92 X5 leaves Y not homed");
        });
    }

    /// <summary>G92 with no parameters changes nothing and replies with nothing</summary>
    /// <remarks>RRF GCodes3.cpp SetPositions with no axis or E returns ok having done nothing</remarks>
    [Test]
    public async Task BareG92ChangesNothing()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);
        await bench.Host.ExecuteCodeAsync("G92 X5");

        Assert.That(await bench.Host.ExecuteCodeAsync("G92"), Reply.IsEmpty, "bare G92 replies with nothing");
        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(5.0f).Within(1e-3f), "move.axes[0].userPosition is unchanged");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[1].Homed), Is.False, "move.axes[1].homed is unchanged");
        });
    }

    /// <summary>G92 values are in the channel's distance units</summary>
    /// <remarks>RRF GCodes3.cpp SetPositions reads gb.GetDistance(); on the emulation bench "G20" then "G92 X1" makes X 25.4</remarks>
    [Test]
    public async Task G92TakesTheChannelUnits()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);

        await bench.Host.ExecuteCodeAsync("G20");
        await bench.Host.ExecuteCodeAsync("G92 X1");

        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(25.4f).Within(1e-3f), "G92 X1 in inches is X25.4");
            Assert.That(await MachinePositionAsync(bench, 0, 25.4), Is.EqualTo(25.4).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await StepPositionAsync(bench, 0, 25.4), Is.EqualTo(Math.Round(25.4 * Machines.XyStepsPerMm)), "move.axes[0].stepPos");
        });
    }

    /// <summary>Under G20 a rotary axis' position stays in degrees, as a move takes it</summary>
    /// <remarks>
    /// RRF converts every axis' G92 value from inches under G20
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L95">GCodes::SetPositions</see>), while its moves take a rotary
    /// axis in degrees whatever G20 says
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2400-L2409">GCodes::DoStraightMove</see>). On the emulation bench
    /// "G20", "G92 A1" makes A 25.4°, and "G1 A2" then turns A by −23.4° (DECISIONS.md 30,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/issues/1366">RepRapFirmware#1366</see>). DSF takes it in degrees, as it does a G10 L2 origin
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task G92TakesARotaryAxisInDegreesUnderG20()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, Machines.RotaryA);
        int aAxis = await bench.Host.ReadModelAsync(model => model.Move.Axes.ToList().FindIndex(axis => axis.Letter == 'A'));

        await bench.Host.ExecuteCodeAsync("G20");
        await bench.Host.ExecuteCodeAsync("G92 A1");

        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, aAxis), Is.EqualTo(1.0f).Within(1e-3f), "G92 A1 in inches is A1°");
            Assert.That(await StepsAsync(bench, aAxis, Machines.AStepsPerDegree), Is.EqualTo(Machines.AStepsPerDegree), "A's stepPos is one degree's");
        });
    }

    /// <summary>A G92 refused for a value it cannot read changes no axis, whichever parameter it was</summary>
    /// <remarks>
    /// RRF assigns each axis' user position as it reads it
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L95-L97">GCodes::SetPositions</see>) and then throws reading E
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L105">GCodes3.cpp#L105</see>), so the motors are never told. On the
    /// emulation bench, after "G92 X0", the refused "G92 X10 E" leaves X's userPosition 10 and machinePosition 0, and
    /// "G1 X20" then moves X 20 mm (DECISIONS.md 31). DSF reads every value before setting any
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task G92RefusedForTheExtruderValueChangesNoAxis()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);
        await bench.Host.ExecuteCodeAsync("G92 X5");

        Assert.That(await bench.Host.ExecuteCodeAsync("G92 X10 E"), Reply.IsError(CodeErrors.ExpectedNumber('E')), "G92 X10 E is refused");
        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(5.0f).Within(1e-3f), "move.axes[0].userPosition is unchanged");
            Assert.That(await MachinePositionAsync(bench, 0, 5.0), Is.EqualTo(5.0).Within(1e-3), "move.axes[0].machinePosition is unchanged");
        });
    }

    /// <summary>G92 sets an absolute position in relative mode too</summary>
    /// <remarks>RRF GCodes3.cpp SetPositions assigns the value whatever axesRelative; on the emulation bench "G91" then "G92 Y3" makes Y 3</remarks>
    [Test]
    public async Task G92IsAbsoluteInRelativeMode()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);
        await bench.Host.ExecuteCodeAsync("G92 Y10");

        await bench.Host.ExecuteCodeAsync("G91");
        await bench.Host.ExecuteCodeAsync("G92 Y3");

        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(3.0f).Within(1e-3f), "G92 Y3 in G91 makes Y 3, not 13");
            Assert.That(await StepPositionAsync(bench, 1, 3.0), Is.EqualTo(3 * Machines.XyStepsPerMm), "move.axes[1].stepPos");
        });
    }

    /// <summary>
    /// G92 names a machine coordinate rather than one in the workplace: the machine position takes the value and the
    /// user position moves by the workplace's origin
    /// </summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions assigns currentUserPosition without the workplace offset; on the emulation bench,
    /// after "G10 L2 P1 X20", "G92 X50" makes machinePosition 50 and userPosition 30. The wiki says G92 takes the
    /// workplace offset into account; reported as an RRF bug in https://github.com/Duet3D/RepRapFirmware/issues/1353
    /// </remarks>
    [Test]
    public async Task G92IgnoresTheWorkplaceOrigin()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);
        await bench.Host.ExecuteCodeAsync("G10 L2 P1 X20");

        await bench.Host.ExecuteCodeAsync("G92 X50");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 50.0), Is.EqualTo(50.0).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await StepPositionAsync(bench, 0, 50.0), Is.EqualTo(50 * Machines.XyStepsPerMm), "move.axes[0].stepPos");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(30.0f).Within(1e-3f), "move.axes[0].userPosition");
        });
    }

    /// <summary>The position G92 sets is the one the next move starts from</summary>
    /// <remarks>RRF GCodes3.cpp SetPositions calls MovementState::SetNewPositionOfOwnedAxes, so G1 X60 after G92 X50 is a 10 mm move</remarks>
    [Test]
    public async Task TheNextMoveStartsFromTheNewPosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);

        await bench.Host.ExecuteCodeAsync("G92 X50");
        await bench.Host.ExecuteCodeAsync("G1 X60 F6000");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(10 * Machines.XyStepsPerMm),
                    "G1 X60 after G92 X50 moves X by 10 mm");
    }

    /// <summary>With a tool selected, G92 sets the tool's position: the machine position is offset by the tool offsets</summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions calls ToolOffsetTransform, which subtracts Tool::GetOffset; on the emulation bench,
    /// with "G10 P0 X10 Y-5" and T0, "G92 X50 Y50" makes userPosition 50, 50 and machinePosition 40, 55
    /// </remarks>
    [Test]
    public async Task G92AppliesTheToolOffsets()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, OffsetTool);

        await bench.Host.ExecuteCodeAsync("G92 X50 Y50");

        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(50.0f).Within(1e-3f), "move.axes[0].userPosition");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(50.0f).Within(1e-3f), "move.axes[1].userPosition");
            Assert.That(await MachinePositionAsync(bench, 0, 50.0 - ToolXOffset), Is.EqualTo(50.0 - ToolXOffset).Within(1e-3),
                        "move.axes[0].machinePosition is offset by the tool's X offset");
            Assert.That(await MachinePositionAsync(bench, 1, 50.0 - ToolYOffset), Is.EqualTo(50.0 - ToolYOffset).Within(1e-3),
                        "move.axes[1].machinePosition is offset by the tool's Y offset");
            Assert.That(await StepPositionAsync(bench, 0, 50.0 - ToolXOffset), Is.EqualTo((50 - ToolXOffset) * Machines.XyStepsPerMm),
                        "move.axes[0].stepPos follows the machine position");
            Assert.That(await StepPositionAsync(bench, 1, 50.0 - ToolYOffset), Is.EqualTo((50 - ToolYOffset) * Machines.XyStepsPerMm),
                        "move.axes[1].stepPos follows the machine position");
        });
    }

    /// <summary>With the M208 limits applied, G92 clamps a named axis to them, in both the machine and the user position</summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions calls Kinematics::LimitPosition with limitAxes, then ToolOffsetInverseTransform;
    /// on the emulation bench, with M564 S1, "G92 X500 Y-20" makes X 200 and Y 0
    /// </remarks>
    [Test]
    public async Task G92ClampsToTheAxisLimits()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, Limited);

        await bench.Host.ExecuteCodeAsync(Invariant($"G92 X{Machines.XyMax + 300} Y-20"));

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, Machines.XyMax), Is.EqualTo(Machines.XyMax).Within(1e-3), "X is clamped to its maximum");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(Machines.XyMax).Within(1e-3f), "move.axes[0].userPosition follows");
            Assert.That(await MachinePositionAsync(bench, 1, 0.0), Is.EqualTo(0.0).Within(1e-3), "Y is clamped to its minimum");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(0.0f).Within(1e-3f), "move.axes[1].userPosition follows");
            Assert.That(await StepPositionAsync(bench, 0, Machines.XyMax), Is.EqualTo(Machines.XyMax * Machines.XyStepsPerMm), "move.axes[0].stepPos follows");
            Assert.That(await StepPositionAsync(bench, 1, 0.0), Is.Zero, "move.axes[1].stepPos follows");
        });
    }

    /// <summary>The limits apply to the machine position, so with a tool selected the user position keeps the tool offset</summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions limits ms.raw.coords after ToolOffsetTransform; on the emulation bench, with M564 S1,
    /// "G10 P0 X10 Y-5" and T0, "G92 X500 Y-20" makes machinePosition 200, 0 and userPosition 210, -5
    /// </remarks>
    [Test]
    public async Task G92ClampsTheToolPositionToTheLimits()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, Limited, OffsetTool);

        await bench.Host.ExecuteCodeAsync(Invariant($"G92 X{Machines.XyMax + 300} Y-20"));

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, Machines.XyMax), Is.EqualTo(Machines.XyMax).Within(1e-3), "X is clamped to its maximum");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(Machines.XyMax + ToolXOffset).Within(1e-3f),
                        "move.axes[0].userPosition is the clamped position plus the tool's X offset");
            Assert.That(await MachinePositionAsync(bench, 1, 0.0), Is.EqualTo(0.0).Within(1e-3), "Y is clamped to its minimum");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(ToolYOffset).Within(1e-3f),
                        "move.axes[1].userPosition is the clamped position plus the tool's Y offset");
            Assert.That(await StepPositionAsync(bench, 0, Machines.XyMax), Is.EqualTo(Machines.XyMax * Machines.XyStepsPerMm), "move.axes[0].stepPos follows");
            Assert.That(await StepPositionAsync(bench, 1, 0.0), Is.Zero, "move.axes[1].stepPos follows");
        });
    }

    /// <summary>With the limits off, G92 takes a position outside them as it is</summary>
    /// <remarks>RRF Kinematics::LimitPosition leaves the coordinates alone without applyM208Limits; on the emulation bench, with M564 S0, "G92 X500" makes X 500</remarks>
    [Test]
    public async Task G92TakesAPositionOutsideTheLimitsWhenTheyAreOff()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);

        await bench.Host.ExecuteCodeAsync(Invariant($"G92 X{Machines.XyMax + 300}"));

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, Machines.XyMax + 300), Is.EqualTo(Machines.XyMax + 300).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(Machines.XyMax + 300).Within(1e-3f), "move.axes[0].userPosition");
            Assert.That(await StepPositionAsync(bench, 0, Machines.XyMax + 300), Is.EqualTo((Machines.XyMax + 300) * Machines.XyStepsPerMm),
                        "move.axes[0].stepPos");
        });
    }

    /// <summary>G92 naming an axis waits for the moves already queued to finish</summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions calls LockCurrentMovementSystemAndWaitForStandstill when any axis letter is present;
    /// on the emulation bench "G92 Y10" sent during a 5 s X move replies once the move has finished
    /// </remarks>
    [Test]
    public async Task G92NamingAnAxisWaitsForStandstill()
        => Assert.That(await AnswersWhileAMoveIsQueuedAsync("G92 Y5"), Is.False, "G92 Y5 waits for the X move, the timeline being frozen");

    /// <summary>G92 naming only E does not wait for the moves already queued, so that G92 E0 between moves leaves no seam</summary>
    /// <remarks>RRF GCodes3.cpp SetPositions waits for standstill only when an axis letter is present</remarks>
    [Test]
    public async Task G92ForEAloneDoesNotWait()
        => Assert.That(await AnswersWhileAMoveIsQueuedAsync("G92 E0"), Is.True, "G92 E0 answers without waiting for the X move");

    /// <summary>Whether the code answers while an X move is held queued by a frozen timeline</summary>
    private static async Task<bool> AnswersWhileAMoveIsQueuedAsync(string code)
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xye).SteppedBy(timeline).StartAsync();
        return (await bench.RunWhileAMoveIsQueuedAsync(timeline, code)).AnsweredWhileMoving;
    }

    /// <summary>G92 E sets the virtual extruder position, which an absolute E is then measured from</summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions writes latestVirtualExtruderPosition, reported by RawMove.cpp as
    /// move.motionSystems[0].virtualEPos and by Move.cpp as the deprecated move.virtualEPos;
    /// LoadExtrusionAndFeedrateFromGCode measures an absolute E from it. Reference g92-set-extruder-position:
    /// "G92 E0" after "G1 E5" takes virtualEPos from 5 to 0
    /// </remarks>
    [Test]
    public async Task G92ESetsTheVirtualExtruderPosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, Machines.OneTool, "M82");

        Assert.That(await bench.Host.ExecuteCodeAsync("G92 E5"), Reply.IsEmpty, "G92 E replies with nothing");
#pragma warning disable CS0618
        (float virtualEPos, float deprecatedVirtualEPos) = await bench.Host.ReadModelAsync(model =>
            (model.Move.MotionSystems.Count > 0 ? model.Move.MotionSystems[0].VirtualEPos : float.NaN, model.Move.VirtualEPos));
#pragma warning restore CS0618

        await bench.Host.ExecuteCodeAsync("G1 E7 F300");
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.Multiple(() =>
        {
            Assert.That(virtualEPos, Is.EqualTo(5.0f).Within(1e-3f), "move.motionSystems[0].virtualEPos");
            Assert.That(deprecatedVirtualEPos, Is.EqualTo(5.0f).Within(1e-3f), "the deprecated move.virtualEPos");
            Assert.That(bench.CanMaster.ScheduledExtrusion(Machines.EDriver), Is.EqualTo(2 * Machines.EStepsPerMm).Within(1e-2f),
                        "G1 E7 extrudes the 2 mm from E5");
        });
    }

    /// <summary>G92 E leaves the extruders' own positions alone and sends nothing on the bus</summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions changes only latestVirtualExtruderPosition. Reference g92-set-extruder-position:
    /// "G92 E0" after "G1 E5" produces no CAN traffic and leaves move.extruders[0].position and rawPosition at 5
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G92ELeavesTheExtruderPositionsAlone()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, Machines.OneTool);
        await bench.Host.ExecuteCodeAsync("M82");
        await bench.Host.ExecuteCodeAsync("G1 E5 F300");
        await bench.Host.ExecuteCodeAsync("M400");
        bench.CanMaster.ClearCapture();

        await bench.Host.ExecuteCodeAsync("G92 E0");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Extruders[0].Position), Is.EqualTo(5.0f).Within(1e-3f),
                        "move.extruders[0].position is unchanged");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Extruders[0].RawPosition), Is.EqualTo(5.0f).Within(1e-3f),
                        "move.extruders[0].rawPosition is unchanged");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "G92 E0 puts nothing on the bus");
        });
    }

    /// <summary>After G92 E0 an absolute E coordinate counts from 0 again, so the same target extrudes again</summary>
    /// <remarks>RRF GCodes3.cpp SetPositions resets latestVirtualExtruderPosition, which absolute E targets are measured from</remarks>
    [Test]
    public async Task G92E0RestartsAbsoluteExtrusion()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, Machines.OneTool);
        await bench.Host.ExecuteCodeAsync("M82");

        await bench.Host.ExecuteCodeAsync("G1 E5 F300");
        await bench.Host.ExecuteCodeAsync("G92 E0");
        await bench.Host.ExecuteCodeAsync("G1 E5 F300");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.That(bench.CanMaster.ScheduledExtrusion(Machines.EDriver), Is.EqualTo(10 * Machines.EStepsPerMm).Within(1e-2f),
                    "G1 E5 extrudes 5 mm both before and after G92 E0");
    }

    /// <summary>G92 E values are in the channel's distance units</summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions reads the E parameter with gb.GetDistance(); on the emulation bench "G20" then
    /// "G92 E1" makes move.motionSystems[0].virtualEPos 25.4
    /// </remarks>
    [Test]
    public async Task G92ETakesTheChannelUnits()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, Machines.OneTool);

        await bench.Host.ExecuteCodeAsync("G20");
        await bench.Host.ExecuteCodeAsync("G92 E1");

        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.MotionSystems.Count > 0 ? model.Move.MotionSystems[0].VirtualEPos : float.NaN),
                    Is.EqualTo(25.4f).Within(1e-3f), "G92 E1 in inches makes move.motionSystems[0].virtualEPos 25.4");
    }

    /// <summary>A parameter with no value is refused and changes nothing</summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions reads the value with gb.GetDistance(), which throws from CheckNumberFound; on the
    /// emulation bench "G92 X" is an error "expected number after 'X'"
    /// </remarks>
    [Test]
    public async Task G92RefusesAParameterWithoutAValue()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);
        await bench.Host.ExecuteCodeAsync("G92 X5");

        Assert.That(await bench.Host.ExecuteCodeAsync("G92 X"), Reply.IsError(CodeErrors.ExpectedNumber('X')), "G92 X is refused");
        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(5.0f).Within(1e-3f), "move.axes[0].userPosition is unchanged");
            Assert.That(await MachinePositionAsync(bench, 0, 5.0), Is.EqualTo(5.0).Within(1e-3), "move.axes[0].machinePosition is unchanged");
        });
    }

    /// <summary>A letter no axis has is ignored: G92 replies with nothing and changes nothing</summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions looks only at the letters of the visible axes; on the emulation bench "G92 V5"
    /// on a machine with no V replies with nothing and changes nothing
    /// </remarks>
    [Test]
    public async Task G92IgnoresALetterNoAxisHas()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);

        Assert.That(await bench.Host.ExecuteCodeAsync("G92 V5"), Reply.IsEmpty, "G92 V5 replies with nothing");
        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(0.0f).Within(1e-3f), "move.axes[0].userPosition is unchanged");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(0.0f).Within(1e-3f), "move.axes[1].userPosition is unchanged");
            Assert.That(await HomedAsync(bench, 0), Is.False, "move.axes[0].homed is unchanged");
            Assert.That(await HomedAsync(bench, 1), Is.False, "move.axes[1].homed is unchanged");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "G92 V5 puts nothing on the bus");
        });
    }

    /// <summary>The G68 rotation the rotation scenarios apply, 30° about the origin</summary>
    private const string Rotated = "G68 X0 Y0 R30";

    /// <summary>While G68 rotation is in effect, G92 naming X or Y is refused and changes nothing</summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions refuses X and Y while g68Angle is nonzero; on the emulation bench, after
    /// "G68 X0 Y0 R30", "G92 X10" and "G92 Y10" are each an error "not supported when coordinate rotation is in effect"
    /// </remarks>
    [Category("KnownGap")]
    [TestCase("X")]
    [TestCase("Y")]
    public async Task G92RefusesXOrYWhileRotated(string letter)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);
        await bench.Host.ExecuteCodeAsync(Rotated);

        Assert.That(await bench.Host.ExecuteCodeAsync($"G92 {letter}10"), Reply.IsError("not supported when coordinate rotation is in effect"),
                    $"G92 {letter}10 is refused while rotated");
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 0.0), Is.EqualTo(0.0).Within(1e-3), "move.axes[0].machinePosition is unchanged");
            Assert.That(await MachinePositionAsync(bench, 1, 0.0), Is.EqualTo(0.0).Within(1e-3), "move.axes[1].machinePosition is unchanged");
            Assert.That(await HomedAsync(bench, 0), Is.False, "move.axes[0].homed is unchanged");
            Assert.That(await HomedAsync(bench, 1), Is.False, "move.axes[1].homed is unchanged");
        });
    }

    /// <summary>While G68 rotation is in effect, G92 naming only Z sets it</summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions refuses only X and Y; on the emulation bench, after "G68 X0 Y0 R30", "G92 Z5"
    /// replies with nothing and makes Z's machinePosition 5 and stepPos 2000, and homes it
    /// </remarks>
    [Test]
    public async Task G92SetsZWhileRotated()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);
        await bench.Host.ExecuteCodeAsync(Rotated);

        Assert.That(await bench.Host.ExecuteCodeAsync("G92 Z5"), Reply.IsEmpty, "G92 Z5 is accepted while rotated");
        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 2), Is.EqualTo(5.0f).Within(1e-3f), "move.axes[2].userPosition");
            Assert.That(await MachinePositionAsync(bench, 2, 5.0), Is.EqualTo(5.0).Within(1e-3), "move.axes[2].machinePosition");
            Assert.That(await StepsAsync(bench, 2, 5 * Machines.ZStepsPerMm), Is.EqualTo(5 * Machines.ZStepsPerMm), "move.axes[2].stepPos");
            Assert.That(await HomedAsync(bench, 2), Is.True, "move.axes[2].homed");
        });
    }

    /// <summary>G53 on the same line lifts the refusal while G68 rotation is in effect: G92 sets the machine coordinate</summary>
    /// <remarks>
    /// RRF GCodeBuffer::DoingCoordinateRotation is false while G53 is active; on the emulation bench, after
    /// "G68 X0 Y0 R30", "G53 G92 X10" replies with nothing and makes X's machinePosition 10 and stepPos 800
    /// </remarks>
    [Test]
    public async Task G92InMachineCoordinatesIsAllowedWhileRotated()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);
        await bench.Host.ExecuteCodeAsync(Rotated);

        Assert.That(await bench.Host.ExecuteCodeAsync("G53 G92 X10"), Reply.IsEmpty, "G53 G92 X10 is accepted while rotated");
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await StepPositionAsync(bench, 0, 10.0), Is.EqualTo(10 * Machines.XyStepsPerMm), "move.axes[0].stepPos");
            Assert.That(await HomedAsync(bench, 0), Is.True, "move.axes[0].homed");
        });
    }

    /// <summary>The M579 scale factor applies: the machine position is the G92 position times the factor</summary>
    /// <remarks>
    /// RRF GCodes.cpp ToolOffsetTransform multiplies each coordinate by axisScaleFactors; on the emulation bench, after
    /// "M579 X2", "G92 X10" makes userPosition 10, machinePosition 20 and stepPos 1600
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G92AppliesTheAxisScaleFactor()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);
        await bench.Host.ExecuteCodeAsync("M579 X2");

        await bench.Host.ExecuteCodeAsync("G92 X10");

        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(10.0f).Within(1e-3f), "move.axes[0].userPosition");
            Assert.That(await MachinePositionAsync(bench, 0, 20.0), Is.EqualTo(20.0).Within(1e-3), "move.axes[0].machinePosition is twice it");
            Assert.That(await StepPositionAsync(bench, 0, 20.0), Is.EqualTo(20 * Machines.XyStepsPerMm), "move.axes[0].stepPos follows");
            Assert.That(await HomedAsync(bench, 0), Is.True, "move.axes[0].homed");
        });
    }

    /// <summary>
    /// The position G92 sets goes through skew compensation on its way to the motors: the machine position is the G92
    /// position, and the step position is skewed
    /// </summary>
    /// <remarks>
    /// RRF RawMove.cpp MovementState::SetNewPositionOfOwnedAxes applies Move::AxisAndBedTransform before
    /// CartesianToMotorSteps; on the emulation bench, after "M556 S100 X1", "G92 X10 Y50" makes X's machinePosition 10
    /// and its stepPos 840, which is 10 + 50 × 0.01 mm
    /// </remarks>
    [Test]
    public async Task G92GoesThroughSkewCompensation()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);
        await bench.Host.ExecuteCodeAsync("M556 S100 X1");

        await bench.Host.ExecuteCodeAsync("G92 X10 Y50");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 1, 50.0), Is.EqualTo(50.0).Within(1e-3), "move.axes[1].machinePosition");
            Assert.That(await StepPositionAsync(bench, 0, 10.5), Is.EqualTo(10.5 * Machines.XyStepsPerMm), "move.axes[0].stepPos is skewed by Y");
            Assert.That(await StepPositionAsync(bench, 1, 50.0), Is.EqualTo(50 * Machines.XyStepsPerMm), "move.axes[1].stepPos");
        });
    }

    /// <summary>
    /// With a height map loaded, the position G92 sets goes through mesh compensation on its way to the motors: the
    /// machine position is the G92 position, and Z's step position includes the map's height
    /// </summary>
    /// <remarks>
    /// RRF RawMove.cpp MovementState::SetNewPositionOfOwnedAxes passes useBedCompensation to
    /// Move::AxisAndBedTransform; on the emulation bench, with a map reading 0.1 everywhere, "G92 X100 Y100 Z5",
    /// "M375", "G92 Z5" makes Z's machinePosition 5 and its stepPos 2040
    /// </remarks>
    [Test]
    public async Task G92GoesThroughMeshCompensation()
    {
        const float centre = Machines.XyMax / 2;
        await using Bench bench = await Bench.With(Machines.Xyz)
                                             .WithSd(sd => sd.WriteSys("heightmap.csv", XyzSetup.HeightMapCsv))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync(Invariant($"G92 X{centre} Y{centre} Z5"));
        Assert.That(await bench.Host.ExecuteCodeAsync("M375"), Reply.IsNotError, "M375 loads the height map");

        await bench.Host.ExecuteCodeAsync("G92 Z5");

        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 2), Is.EqualTo(5.0f).Within(1e-3f), "move.axes[2].userPosition");
            Assert.That(await MachinePositionAsync(bench, 2, 5.0), Is.EqualTo(5.0).Within(1e-3), "move.axes[2].machinePosition");
            Assert.That(await StepsAsync(bench, 2, (5 + XyzSetup.HeightMapError) * Machines.ZStepsPerMm),
                        Is.EqualTo((5 + XyzSetup.HeightMapError) * Machines.ZStepsPerMm).Within(0.5),
                        "move.axes[2].stepPos includes the map's height");
        });
    }

    /// <summary>
    /// With a tool that maps X onto another axis, G92 X sets that axis: its machine and step positions take the value,
    /// and the axis lettered X keeps its own
    /// </summary>
    /// <remarks>
    /// RRF GCodes.cpp ToolOffsetTransform takes a mapped axis' coordinate from X. On the emulation bench, with
    /// "M563 P1 X3" and T1, "G92 X60" makes move.axes[3].machinePosition 60 and leaves move.axes[0].machinePosition alone
    /// </remarks>
    [Test]
    public async Task G92SetsTheAxisAToolMapsXOnto()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, Machines.ToolMapping("X3"));

        await bench.Host.ExecuteCodeAsync("G92 X60");

        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(60.0f).Within(1e-3f), "move.axes[0].userPosition is the tool's X");
            Assert.That(await MachinePositionAsync(bench, 3, 60.0), Is.EqualTo(60.0).Within(1e-3), "move.axes[3].machinePosition takes the value");
            Assert.That(await StepPositionAsync(bench, 3, 60.0), Is.EqualTo(60 * Machines.XyStepsPerMm), "move.axes[3].stepPos follows");
            Assert.That(await MachinePositionAsync(bench, 0, 0.0), Is.EqualTo(0.0).Within(1e-3), "the axis lettered X keeps its machine position");
        });
    }

    /// <summary>With a tool that maps X onto another axis, G92 X homes that axis and not the one lettered X</summary>
    /// <remarks>
    /// RRF passes the axes the code names to Kinematics::AxesAssumedHomed
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L127">GCodes::SetPositions</see>), so with X mapped onto U, "G92 X60"
    /// homes X, whose motor position it did not set, and leaves U, which it set to 60, not homed (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1384">RepRapFirmware#1384</see>, DECISIONS.md 29).
    /// DSF homes the axes whose machine position the code set
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task G92HomesTheAxisAToolMapsXOnto()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, Machines.ToolMapping("X3"));

        await bench.Host.ExecuteCodeAsync("G92 X60");

        Assert.Multiple(async () =>
        {
            Assert.That(await HomedAsync(bench, 3), Is.True, "U, whose position G92 X set, counts as homed");
            Assert.That(await HomedAsync(bench, 0), Is.False, "X, whose motor position is not known, does not");
        });
    }

    /// <summary>
    /// With a tool that maps X, Y or Z onto U, a G92 that names U is refused whole, saying which letter to use: no
    /// axis' position or homed flag changes, nor does the extruder position
    /// </summary>
    /// <remarks>
    /// RRF runs every axis back through ToolOffsetTransform with no axis named explicitly
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L116">GCodes::SetPositions</see>), which takes U's coordinate from X,
    /// so "G92 U20" sets U's reported user position, homes U and leaves its motor where it was. On the emulation bench,
    /// with U at 50 and X mapped onto U, "G92 U20" leaves move.axes[3].machinePosition 50, and "G1 U30" then moves U
    /// 20 mm down. DSF refuses it, because the tool's X decides where U is (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1384">RepRapFirmware#1384</see>, DECISIONS.md 29)
    /// </remarks>
    [TestCase("X3", "G92 U20", 'X')]
    [TestCase("Y3", "G92 U20", 'Y')]
    [TestCase("Z3", "G92 U20", 'Z')]
    [TestCase("X0:3", "G92 U20", 'X')]
    [TestCase("X3", "G92 X60 U20", 'X', Description = "named with the letter that controls it")]
    [TestCase("X3", "G92 Y5 U20", 'X', Description = "named with another axis")]
    [TestCase("X3", "G92 U20 E5", 'X', Description = "named with the extruder")]
    [RrfDifference]
    [Category("KnownGap")]
    public async Task G92RefusesAnAxisTheToolMapsALetterOnto(string map, string code, char mappedBy)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, Machines.ToolMapping(map));
        string[] before = await bench.Host.AxisStatesAsync();

        string reply = await bench.Host.ExecuteCodeAsync(code);

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.AxisIsMapped('U', mappedBy, tool: 0)), code);
            Assert.That(await bench.Host.AxisStatesAsync(), Is.EqualTo(before), "no axis changes");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.MotionSystems[0].VirtualEPos), Is.Zero, "move.motionSystems[0].virtualEPos is unchanged");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, $"{code} puts nothing on the bus");
        });
    }

    /// <summary>Once the tool that maps X onto U is deselected, G92 U sets and homes U</summary>
    [Test]
    public async Task G92SetsAnAxisByItsOwnLetterOnceTheToolIsDeselected()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, Machines.ToolMapping("X3"));
        await bench.Host.ExecuteCodeAsync("T-1");

        Assert.That(await bench.Host.ExecuteCodeAsync("G92 U20"), Reply.IsEmpty);

        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, Machines.UAxis), Is.EqualTo(20.0f).Within(1e-3f), "U's userPosition");
            Assert.That(await MachinePositionAsync(bench, Machines.UAxis, 20.0), Is.EqualTo(20.0).Within(1e-3), "U's machinePosition");
            Assert.That(await HomedAsync(bench, Machines.UAxis), Is.True, "U counts as homed");
        });
    }

    /// <summary>
    /// With a tool that drives X and U together, G92 naming another axis leaves X and U where they are, even when the
    /// two carriages are apart
    /// </summary>
    /// <remarks>
    /// RRF runs every axis back through ToolOffsetTransform
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L116">GCodes::SetPositions</see>), which gives each axis of the X
    /// map the tool's X, the mean of the carriages (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1385">RepRapFirmware#1385</see>, DECISIONS.md 29). On the emulation bench, with X at 10, U at 50 and
    /// "M563 P0 X0:3" selected, "G92 Y5" makes both machine positions 30 without moving either carriage. DSF sets the
    /// machine positions of the axes the code names and of those their letters map onto
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task G92LeavesTheAxesOfAToolsMapAloneWhenItDoesNotNameThem()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, "G92 X10 U50", Machines.ToolMapping("X0:3"));

        await bench.Host.ExecuteCodeAsync("G92 Y5");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-3), "move.axes[0].machinePosition is unchanged");
            Assert.That(await MachinePositionAsync(bench, 3, 50.0), Is.EqualTo(50.0).Within(1e-3), "move.axes[3].machinePosition is unchanged");
            Assert.That(await StepPositionAsync(bench, 0, 10.0), Is.EqualTo(10 * Machines.XyStepsPerMm), "move.axes[0].stepPos is unchanged");
            Assert.That(await StepPositionAsync(bench, 3, 50.0), Is.EqualTo(50 * Machines.XyStepsPerMm), "move.axes[3].stepPos is unchanged");
            Assert.That(await MachinePositionAsync(bench, 1, 5.0), Is.EqualTo(5.0).Within(1e-3), "move.axes[1].machinePosition takes the value");
        });
    }

    /// <summary>With a tool that drives X and U together, G92 X sets both carriages</summary>
    /// <remarks>
    /// RRF GCodes.cpp ToolOffsetTransform gives every axis of the X map the tool's X; with X at 10, U at 50 and
    /// "M563 P0 X0:3" selected, "G92 X30" makes both machine positions 30
    /// </remarks>
    [Test]
    public async Task G92XSetsEveryAxisOfTheToolsXMap()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, "G92 X10 U50", Machines.ToolMapping("X0:3"));

        await bench.Host.ExecuteCodeAsync("G92 X30");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 30.0), Is.EqualTo(30.0).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 3, 30.0), Is.EqualTo(30.0).Within(1e-3), "move.axes[3].machinePosition");
            Assert.That(await HomedAsync(bench, 3), Is.True, "move.axes[3].homed");
        });
    }

    /// <summary>With a tool that drives X and U together, G92 X homes both carriages, so that G1 X may follow</summary>
    /// <remarks>
    /// RRF homes only the axes the code names
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L127">GCodes::SetPositions</see>). On the emulation bench, with
    /// "M563 P0 X0:3" selected and neither axis homed, "G92 X60" puts both at 60 and homes X alone, and "G1 X70" is
    /// refused with "insufficient axes homed". DSF homes the axes whose machine position the code set (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1384">RepRapFirmware#1384</see>, DECISIONS.md 29)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task G92XHomesEveryAxisOfTheToolsXMap()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, "M564 H1", Machines.ToolMapping("X0:3"));

        await bench.Host.ExecuteCodeAsync("G92 X60");

        Assert.Multiple(async () =>
        {
            Assert.That(await HomedAsync(bench, 0), Is.True, "X counts as homed");
            Assert.That(await HomedAsync(bench, Machines.UAxis), Is.True, "U counts as homed");
            Assert.That(await bench.Host.ExecuteCodeAsync("G1 X70 F6000"), Reply.IsEmpty, "G1 X moves both carriages");
        });
    }

    /// <summary>A hidden axis is ignored as a letter no axis has is: G92 replies with nothing and changes nothing</summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions looks only at the first numVisibleAxes; on the emulation bench, with U hidden by
    /// "M584 P3", "G92 U5" replies with nothing and changes nothing
    /// </remarks>
    [Test]
    public async Task G92IgnoresAHiddenAxis()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, "M584 P3");

        Assert.That(await bench.Host.ExecuteCodeAsync("G92 U5"), Reply.IsEmpty, "G92 U5 replies with nothing");
        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 3), Is.EqualTo(0.0f).Within(1e-3f), "move.axes[3].userPosition is unchanged");
            Assert.That(await MachinePositionAsync(bench, 3, 0.0), Is.EqualTo(0.0).Within(1e-3), "move.axes[3].machinePosition is unchanged");
            Assert.That(await StepsAsync(bench, 3, 0), Is.Zero, "move.axes[3].stepPos is unchanged");
            Assert.That(await HomedAsync(bench, 3), Is.False, "move.axes[3].homed is unchanged");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "G92 U5 puts nothing on the bus");
        });
    }

    /// <summary>The Z hop of a retracted tool is added to the machine position, as it is to every move</summary>
    /// <remarks>
    /// RRF GCodes.cpp ToolOffsetTransform adds Tool::GetActualZHop to Z; on the emulation bench, with "M207 S1 Z0.5"
    /// and after G10, "G92 Z5" makes userPosition 5, machinePosition 5.5 and stepPos 2200
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G92AddsTheZHopOfARetractedTool()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, Machines.OneTool, "M207 S1 Z0.5 F600", Machines.Xyze.Homed);
        await bench.Host.ExecuteCodeAsync("G10");
        await bench.Host.ExecuteCodeAsync("M400");

        await bench.Host.ExecuteCodeAsync("G92 Z5");

        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 2), Is.EqualTo(5.0f).Within(1e-3f), "move.axes[2].userPosition");
            Assert.That(await MachinePositionAsync(bench, 2, 5.5), Is.EqualTo(5.5).Within(1e-3), "move.axes[2].machinePosition includes the hop");
            Assert.That(await StepsAsync(bench, 2, 5.5 * Machines.ZStepsPerMm), Is.EqualTo(5.5 * Machines.ZStepsPerMm), "move.axes[2].stepPos follows");
        });
    }

    /// <summary>Babystepping is added to the machine position</summary>
    /// <remarks>
    /// RRF GCodes.cpp ToolOffsetTransform adds currentBabyStepOffsets; on the emulation bench, after "M290 S0.2",
    /// "G92 Z5" makes userPosition 5, machinePosition 5.2 and stepPos 2080
    /// </remarks>
    [Test]
    public async Task G92AddsTheBabystep()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("M290 S0.2");
        await bench.Host.ExecuteCodeAsync("M400");

        await bench.Host.ExecuteCodeAsync("G92 Z5");

        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 2), Is.EqualTo(5.0f).Within(1e-3f), "move.axes[2].userPosition");
            Assert.That(await MachinePositionAsync(bench, 2, 5.2), Is.EqualTo(5.2).Within(1e-3), "move.axes[2].machinePosition includes the babystep");
            Assert.That(await StepsAsync(bench, 2, 5.2 * Machines.ZStepsPerMm), Is.EqualTo(5.2 * Machines.ZStepsPerMm).Within(0.5),
                        "move.axes[2].stepPos follows");
        });
    }

    /// <summary>On CoreXY, naming one axis homes it alone, though both motors are set</summary>
    /// <remarks>
    /// RRF Kinematics::AxesAssumedHomed returns the named axes for Core kinematics; on the emulation bench, after
    /// "M669 K1", "G92 X5" homes X, leaves Y not homed and sets both motors' stepPos to 400, and "G92 Y5" then homes Y
    /// and makes them 800 and 0
    /// </remarks>
    [Test]
    public async Task OnCoreXyG92HomesTheAxesItNames()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M669 K1");

        await bench.Host.ExecuteCodeAsync("G92 X5");
        Assert.Multiple(async () =>
        {
            Assert.That(await HomedAsync(bench, 0), Is.True, "G92 X5 homes X");
            Assert.That(await HomedAsync(bench, 1), Is.False, "and not Y");
            Assert.That(await StepsAsync(bench, 0, 5 * Machines.XyStepsPerMm), Is.EqualTo(5 * Machines.XyStepsPerMm), "move.axes[0].stepPos, X + Y");
            Assert.That(await StepsAsync(bench, 1, 5 * Machines.XyStepsPerMm), Is.EqualTo(5 * Machines.XyStepsPerMm), "move.axes[1].stepPos, X − Y");
        });

        await bench.Host.ExecuteCodeAsync("G92 Y5");
        Assert.Multiple(async () =>
        {
            Assert.That(await HomedAsync(bench, 1), Is.True, "G92 Y5 homes Y");
            Assert.That(await StepsAsync(bench, 0, 10 * Machines.XyStepsPerMm), Is.EqualTo(10 * Machines.XyStepsPerMm), "move.axes[0].stepPos, X + Y");
            Assert.That(await StepsAsync(bench, 1, 0), Is.Zero, "move.axes[1].stepPos, X − Y");
        });
    }

    /// <summary>The print radius (M665 B) and homed height (M665 H) of <see cref="Delta"/>, mm</summary>
    private const float DeltaPrintRadius = 120.0f, DeltaHomedHeight = 350.0f;

    /// <summary>Linear delta kinematics over X, Y and Z</summary>
    private static readonly ConfigPart Delta = Invariant($"M665 L300 R150 B{DeltaPrintRadius} H{DeltaHomedHeight}");

    /// <summary>On a delta, G92 homes the towers only when it names X, Y and Z together</summary>
    /// <remarks>
    /// RRF LinearDeltaKinematics::AxesAssumedHomed drops X, Y and Z unless all three are named; on the emulation bench,
    /// after "M665 L300 R150 B120 H350", "G92 X0" homes nothing and "G92 X0 Y0 Z100" homes all three
    /// </remarks>
    [Test]
    public async Task OnADeltaG92HomesOnlyWithXyzTogether()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Delta);

        await bench.Host.ExecuteCodeAsync("G92 X0");
        Assert.Multiple(async () =>
        {
            Assert.That(await HomedAsync(bench, 0), Is.False, "G92 X0 does not home X");
            Assert.That(await HomedAsync(bench, 1), Is.False, "nor Y");
            Assert.That(await HomedAsync(bench, 2), Is.False, "nor Z");
        });

        await bench.Host.ExecuteCodeAsync("G92 X0 Y0 Z100");
        Assert.Multiple(async () =>
        {
            Assert.That(await HomedAsync(bench, 0), Is.True, "G92 X0 Y0 Z100 homes X");
            Assert.That(await HomedAsync(bench, 1), Is.True, "and Y");
            Assert.That(await HomedAsync(bench, 2), Is.True, "and Z");
        });
    }

    /// <summary>On a delta with the limits applied, G92 pulls a position outside the print radius back onto it</summary>
    /// <remarks>
    /// RRF LinearDeltaKinematics::LimitPosition scales X and Y onto the M665 B radius when applyM208Limits; on the
    /// emulation bench, after "M665 L300 R150 B120 H350" with M564 S1, "G92 X200 Y0 Z100" makes X's userPosition and
    /// machinePosition 120
    /// </remarks>
    [Test]
    public async Task OnADeltaG92ClampsToThePrintRadius()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Delta, Limited);

        await bench.Host.ExecuteCodeAsync(Invariant($"G92 X{DeltaPrintRadius + 80} Y0 Z100"));

        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(DeltaPrintRadius).Within(1e-3f), "move.axes[0].userPosition is on the print radius");
            Assert.That(await MachinePositionAsync(bench, 0, DeltaPrintRadius), Is.EqualTo(DeltaPrintRadius).Within(1e-2),
                        "move.axes[0].machinePosition is on the print radius");
            Assert.That(await UserPositionAsync(bench, 2), Is.EqualTo(100.0f).Within(1e-3f), "move.axes[2].userPosition keeps its value");
        });
    }

    /// <summary>On a delta with the limits off, G92 takes a position outside the print radius as it is</summary>
    /// <remarks>
    /// RRF LinearDeltaKinematics::LimitPosition applies the print radius only with applyM208Limits; on the emulation
    /// bench, after "M665 L300 R150 B120 H350" with M564 S0, "G92 X200 Y0 Z100" makes X's userPosition 200
    /// </remarks>
    [Test]
    public async Task OnADeltaG92TakesAPositionOutsideThePrintRadiusWhenTheLimitsAreOff()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Delta);

        await bench.Host.ExecuteCodeAsync(Invariant($"G92 X{DeltaPrintRadius + 80} Y0 Z100"));

        Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(DeltaPrintRadius + 80).Within(1e-3f), "move.axes[0].userPosition");
    }

    /// <summary>On a delta, G92 lowers a height the carriages cannot reach to the highest they can, whether or not the limits are applied</summary>
    /// <remarks>
    /// RRF LinearDeltaKinematics::LimitPosition limits the carriage heights to the homed heights without regard to
    /// applyM208Limits; on the emulation bench, after "M665 L300 R150 B120 H350", "G92 X0 Y0 Z500" makes Z's
    /// userPosition and machinePosition 350 with M564 S1 and with M564 S0
    /// </remarks>
    [TestCase(true)]
    [TestCase(false)]
    public async Task OnADeltaG92ClampsToTheReachableHeight(bool limited)
    {
        await using Bench bench = await Bench.StartAsync(limited ? [Machines.Xyz, Delta, Limited] : [Machines.Xyz, Delta]);

        await bench.Host.ExecuteCodeAsync(Invariant($"G92 X0 Y0 Z{DeltaHomedHeight + 150}"));

        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench, 2), Is.EqualTo(DeltaHomedHeight).Within(1e-2f), "move.axes[2].userPosition is the homed height");
            Assert.That(await MachinePositionAsync(bench, 2, DeltaHomedHeight), Is.EqualTo(DeltaHomedHeight).Within(1e-2),
                        "move.axes[2].machinePosition is the homed height");
        });
    }

    /// <summary>A G92 while simulating leaves the axis not homed once the simulation ends</summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions updates axesHomed only when not simulating, and ChangeSimulationMode puts
    /// axesVirtuallyHomed, which move.axes[].homed reports, back to axesHomed when it ends; on the emulation bench
    /// "M37 S1", "G92 Y7", "M37 S0" leaves Y not homed
    /// </remarks>
    [Test]
    public async Task G92WhileSimulatingDoesNotHome()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);

        await bench.Host.ExecuteCodeAsync("M37 S1");
        await bench.Host.ExecuteCodeAsync("G92 Y7");
        await bench.Host.ExecuteCodeAsync("M37 S0");

        Assert.That(await HomedAsync(bench, 1), Is.False, "Y is not homed once the simulation has ended");
    }

    /// <summary>
    /// G92 naming Z replaces the datum the probe set, so loading a height map afterwards warns that the datum was not
    /// determined by probing
    /// </summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions clears zDatumSetByProbing when Z is named, and GCodes6.cpp LoadHeightMap, which
    /// M375 and G29 S1 both call, warns when it is clear and a probe is configured
    /// </remarks>
    [Test]
    public async Task G92NamingZReplacesTheProbedDatum()
    {
        await using Bench bench = await ProbeSetup.StartProbedAsync();

        await bench.Host.ExecuteCodeAsync("G92 Z10");

        Assert.That(await bench.Host.ExecuteCodeAsync("M375"), Reply.IsWarning("Z=0 datum was not determined by probing"),
                    "M375 warns that the datum did not come from the probe");
    }

    /// <summary>G92 not naming Z keeps the datum the probe set, so loading a height map afterwards does not warn</summary>
    /// <remarks>RRF GCodes3.cpp SetPositions clears zDatumSetByProbing only when Z is named</remarks>
    [Test]
    public async Task G92NotNamingZKeepsTheProbedDatum()
    {
        await using Bench bench = await ProbeSetup.StartProbedAsync();

        await bench.Host.ExecuteCodeAsync("G92 X10");

        Assert.That(await bench.Host.ExecuteCodeAsync("M375"), Reply.IsSuccess(), "M375 loads the map without a warning");
    }
}
