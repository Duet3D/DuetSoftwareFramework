using System;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using NUnit.Framework;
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

    /// <summary>How far the X move queued ahead of a G92 travels, mm</summary>
    private const float MoveDistance = 10.0f;

    /// <summary>Long enough for a code that is not waiting to have finished many times over</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(250);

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

    /// <summary>G92 reports the new position in the motion system's user position too, which with no offsets is the machine position</summary>
    /// <remarks>
    /// Reference g92-set-user-position: move.motionSystems[0].userPosition[0..2] follow the axes. On the emulation bench
    /// it holds the machine position: 40, 55 after "G92 X50 Y50" with tool offsets X10 Y-5, and 50 after "G92 X50" with
    /// workplace origin X20
    /// </remarks>
    [Category("KnownGap")]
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
    /// With a tool selected, the motion system's user position is the head position: the G92 position less the tool
    /// offsets, as the machine position is
    /// </summary>
    /// <remarks>
    /// RRF RawMove.cpp reports motionSystems[].userPosition from raw.coords, which GCodes3.cpp SetPositions fills
    /// through ToolOffsetTransform. On the emulation bench, with "G10 P0 X10 Y-5" and T0, "G92 X50 Y50" makes it 40, 55;
    /// references g29-probe-on-mapped-tool-carriage and m24-resume-with-tool-axis-mapping report it equal to
    /// machinePosition with a tool's offset and mapping in play
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task TheMotionSystemUserPositionIsTheToolHeadPosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, OffsetTool);

        await bench.Host.ExecuteCodeAsync("G92 X50 Y50");

        float[] position = await MotionSystemPositionAsync(bench);
        Assert.That(position, Has.Length.GreaterThanOrEqualTo(2), "move.motionSystems[0].userPosition holds the axes");
        Assert.That(position[..2], Is.EqualTo(new[] { 50 - ToolXOffset, 50 - ToolYOffset }).Within(1e-3f),
                    "move.motionSystems[0].userPosition is the position less the tool offsets");
    }

    /// <summary>
    /// The motion system's user position is in machine coordinates, so the workplace origin does not move it as it
    /// moves the axes' user position
    /// </summary>
    /// <remarks>
    /// RRF RawMove.cpp reports motionSystems[].userPosition from raw.coords. On the emulation bench, after
    /// "G10 L2 P1 X20", "G92 X50" makes it 50 while move.axes[0].userPosition is 30; reference g53-machine-coordinates
    /// reports it equal to machinePosition with a workplace origin of X10 Y10
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task TheMotionSystemUserPositionIgnoresTheWorkplaceOrigin()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);
        await bench.Host.ExecuteCodeAsync("G10 L2 P1 X20");

        await bench.Host.ExecuteCodeAsync("G92 X50");

        float[] position = await MotionSystemPositionAsync(bench);
        Assert.That(position, Has.Length.GreaterThanOrEqualTo(1), "move.motionSystems[0].userPosition holds the axes");
        Assert.That(position[0], Is.EqualTo(50.0f).Within(1e-3f), "move.motionSystems[0].userPosition[0] is the machine coordinate");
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
    /// after "G10 L2 P1 X20", "G92 X50" makes machinePosition 50 and userPosition 30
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
    [Category("KnownGap")]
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
    [Category("KnownGap")]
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
    [Category("KnownGap")]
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
    [Category("KnownGap")]
    [Test]
    public async Task G92NamingAnAxisWaitsForStandstill()
        => Assert.That(await AnswersWhileAMoveIsQueuedAsync("G92 Y5"), Is.False, "G92 Y5 waits for the X move, the timeline being frozen");

    /// <summary>G92 naming only E does not wait for the moves already queued, so that G92 E0 between moves leaves no seam</summary>
    /// <remarks>RRF GCodes3.cpp SetPositions waits for standstill only when an axis letter is present</remarks>
    [Test]
    public async Task G92ForEAloneDoesNotWait()
        => Assert.That(await AnswersWhileAMoveIsQueuedAsync("G92 E0"), Is.True, "G92 E0 answers without waiting for the X move");

    /// <summary>Whether the code finishes while an X move is held queued by a frozen timeline</summary>
    private static async Task<bool> AnswersWhileAMoveIsQueuedAsync(string code)
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xye).SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));
        await bench.Host.ExecuteCodeAsync(Invariant($"G1 X{MoveDistance} F600"));

        Task<string> g92 = bench.Host.ExecuteCodeAsync(code);
        await Task.Delay(Settle);
        bool answered = g92.IsCompleted;
        await timeline.WhileRunningAsync(() => g92);
        return answered;
    }

    /// <summary>G92 E sets the virtual extruder position</summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions writes latestVirtualExtruderPosition, reported by RawMove.cpp as
    /// move.motionSystems[0].virtualEPos. Reference g92-set-extruder-position: "G92 E0" after "G1 E5" takes
    /// virtualEPos from 5 to 0
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G92ESetsTheVirtualExtruderPosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, Machines.OneTool);

        Assert.That(await bench.Host.ExecuteCodeAsync("G92 E5"), Reply.IsEmpty, "G92 E replies with nothing");

        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.MotionSystems.Count > 0 ? model.Move.MotionSystems[0].VirtualEPos : float.NaN),
                    Is.EqualTo(5.0f).Within(1e-3f), "move.motionSystems[0].virtualEPos");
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
}
