using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using NUnit.Framework;
using static System.FormattableString;

namespace SystemTests.Scenarios.Codes.Motion;

/// <summary>G0 and G1: the channel's feed rate and user position</summary>
[TestFixture]
[GCode("G0", "G1")]
public class G0G1Tests : BenchFixture
{
    /// <summary>
    /// G0 and G1 update the channel's feed rate from F and move the user position to the
    /// commanded coordinates
    /// </summary>
    /// <remarks>
    /// RRF GCodes.cpp LoadFeedrateFromGCode keeps the raw F value in the GCodeBuffer
    /// ("we now keep the raw value ... as we don't know whether to convert from inches yet"),
    /// GCodeMachineState.cpp initialises feedRate to DefaultFeedRate (3000 mm/min,
    /// Configuration.h), and Move.cpp reports userPosition from GetUserCoordinate and
    /// machinePosition from LiveMachineCoordinate
    /// </remarks>
    [Test]
    public async Task G0AndG1SetFeedRateAndUserPosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);
        int http = await bench.Host.InputIndexAsync();

        InputChannel? httpChannel = await bench.Host.ReadModelAsync(model => model.Inputs[http]);
        Axis axis0 = await bench.Host.ReadModelAsync(model => model.Move.Axes[0]);
        Axis axis1 = await bench.Host.ReadModelAsync(model => model.Move.Axes[1]);

        Assert.That(httpChannel?.FeedRate, Is.EqualTo(3000.0).Within(1e-3),
                    "the initial inputs[].feedRate is DefaultFeedRate, 3000 mm/min (RRF GCodeMachineState.cpp, Configuration.h)");

        await bench.Host.ExecuteCodeAsync("G1 X10 Y5 F1200");
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.Multiple(() =>
        {
            Assert.That(httpChannel?.FeedRate, Is.EqualTo(1200.0).Within(1e-3),
                        "G1 F sets inputs[].feedRate to the raw F value (RRF GCodes.cpp LoadFeedrateFromGCode)");
            Assert.That(axis0.UserPosition, Is.EqualTo(10.0).Within(1e-3),
                        "G1 X10 sets move.axes[0].userPosition (RRF Move.cpp userPosition)");
            Assert.That(axis1.UserPosition, Is.EqualTo(5.0).Within(1e-3),
                        "G1 Y5 sets move.axes[1].userPosition (RRF Move.cpp userPosition)");
        });
        await bench.WaitForMachinePositionAsync(0, 10.0);

        await bench.Host.ExecuteCodeAsync("G0 X20 F2400");
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.Multiple(() =>
        {
            Assert.That(httpChannel?.FeedRate, Is.EqualTo(2400.0).Within(1e-3),
                        "G0 F sets inputs[].feedRate to the raw F value (RRF GCodes.cpp LoadFeedrateFromGCode)");
            Assert.That(axis0.UserPosition, Is.EqualTo(20.0).Within(1e-3),
                        "G0 X20 sets move.axes[0].userPosition (RRF Move.cpp userPosition)");
        });
    }

    /// <summary>The axes of <see cref="Machines.Xyz"/>, as move.axes[] numbers them</summary>
    private const int X = 0, Y = 1, Z = 2;

    /// <summary>The restore point a tool change writes, which a tpost.g returns to</summary>
    private const int ToolChangePoint = DuetControlServer.Motion.RestorePoint.ToolChangeNumber;

    /// <summary>The offset of tool 1, as G10 sets it</summary>
    private static readonly (float X, float Y, float Z) ToolOffset = (5.0f, -3.0f, 1.0f);

    /// <summary>Two tools with no macros; tool 1 is offset by <see cref="ToolOffset"/></summary>
    private static readonly ConfigPart TwoTools = Invariant($"""
        M563 P0 S"Zero"
        M563 P1 S"One"
        G10 P1 X{ToolOffset.X} Y{ToolOffset.Y} Z{ToolOffset.Z}
        """);

    /// <summary>The user position of X, Y and Z, as move.axes[].userPosition reports them</summary>
    private static Task<(float X, float Y, float Z)> UserPositionAsync(Bench bench)
        => bench.Host.ReadModelAsync(model => (model.Move.Axes[X].UserPosition ?? float.NaN,
                                               model.Move.Axes[Y].UserPosition ?? float.NaN,
                                               model.Move.Axes[Z].UserPosition ?? float.NaN));

    /// <summary>The coordinates of a restore point, as move.motionSystems[0].restorePoints[] reports them</summary>
    private static Task<float[]> RestorePointCoordsAsync(Bench bench, int restorePoint)
        => bench.Host.ReadModelAsync(model => model.Move.MotionSystems[0].RestorePoints[restorePoint].Coords.ToArray());

    /// <summary>Wait for the machine to reach a position in machine coordinates</summary>
    private static async Task WaitForMachinePositionAsync(Bench bench, float x, float y, float z)
    {
        await bench.WaitForMachinePositionAsync(X, x);
        await bench.WaitForMachinePositionAsync(Y, y);
        await bench.WaitForMachinePositionAsync(Z, z);
    }

    /// <summary>
    /// G1 R2 makes the axes it names offsets from the position a tool change saved, and leaves the others where they
    /// are, without changing the restore point. This is the end of a tpost.g that lowers the head back onto the print
    /// </summary>
    /// <remarks>
    /// RRF <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2422-L2428">GCodes::DoStraightMove</see>
    /// sets currentUserPosition to the value plus restorePoints[R].moveCoords for each axis the code names. On the
    /// emulation bench, after "G1 X10 Y20 Z60", "T0" and "G1 X50 Y50 Z5", "G1 R2 Z0 F1000" makes the user position
    /// 50, 50, 60 and the feed rate 1000, and "G1 R2 X1 Y-2 Z2" makes it 11, 18, 62
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task RMovesTheNamedAxesRelativeToTheToolChangePosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, TwoTools, Machines.Xyz.Homed);

        await bench.Host.ExecuteCodeAsync("G1 X10 Y20 Z60 F6000");
        await bench.Host.ExecuteCodeAsync("T0");
        await bench.Host.ExecuteCodeAsync("G1 X50 Y50 Z5");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.That(await bench.Host.ExecuteCodeAsync($"G1 R{ToolChangePoint} Z0 F1000"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");
        await WaitForMachinePositionAsync(bench, 50.0f, 50.0f, 60.0f);
        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench), Is.EqualTo((50.0f, 50.0f, 60.0f)),
                        "Z goes to the saved Z, and X and Y, which the code does not name, stay where they are");
            Assert.That(await bench.Host.ReadInputAsync(input => input.FeedRate), Is.EqualTo(1000.0f), "F still sets the feed rate");
        });

        await bench.Host.ExecuteCodeAsync($"G1 R{ToolChangePoint} X1 Y-2 Z2");
        await bench.Host.ExecuteCodeAsync("M400");
        await WaitForMachinePositionAsync(bench, 11.0f, 18.0f, 62.0f);
        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench), Is.EqualTo((11.0f, 18.0f, 62.0f)), "each value is an offset from the saved position");
            Assert.That(await RestorePointCoordsAsync(bench, ToolChangePoint), Is.EqualTo(new[] { 10.0f, 20.0f, 60.0f }),
                        "a move to a restore point does not change it");
        });
    }

    /// <summary>
    /// G1 R takes any visible restore point: one G60 saved, and one nothing saved, whose coordinates are 0
    /// </summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove; RestorePoint::Init zeroes moveCoords. On the emulation bench, after "G1 X30 Y40 Z10",
    /// "G60 S3" and "G1 X0 Y0 Z0", "G1 R3 X1 Y1" makes the user position 31, 41, 0; after "G1 X50 Y50 Z50",
    /// "G1 R4 X5" makes it 5, 50, 50
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task RTakesAPointG60SavedAndOneNothingSaved()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        await bench.Host.ExecuteCodeAsync("G1 X30 Y40 Z10 F6000");
        await bench.Host.ExecuteCodeAsync("G60 S3");
        await bench.Host.ExecuteCodeAsync("G1 X0 Y0 Z0");
        Assert.That(await bench.Host.ExecuteCodeAsync("G1 R3 X1 Y1"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");
        await WaitForMachinePositionAsync(bench, 31.0f, 41.0f, 0.0f);
        Assert.That(await UserPositionAsync(bench), Is.EqualTo((31.0f, 41.0f, 0.0f)), "G1 R3 is measured from what G60 S3 saved");

        await bench.Host.ExecuteCodeAsync("G1 X50 Y50 Z50");
        Assert.That(await bench.Host.ExecuteCodeAsync("G1 R4 X5"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");
        await WaitForMachinePositionAsync(bench, 5.0f, 50.0f, 50.0f);
        Assert.That(await UserPositionAsync(bench), Is.EqualTo((5.0f, 50.0f, 50.0f)), "restore point 4 was never saved, so it is at 0");
    }

    /// <summary>
    /// G1 R is measured from the restore point in relative mode as in absolute mode, and leaves the mode as it was
    /// </summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove tests for a restore point before axesRelative. On the emulation bench, with restore
    /// point 2 at Z60, "G91" then "G1 R2 Z0" makes Z 60, and a following "G1 Z1" makes it 61
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task RIsMeasuredFromTheRestorePointInRelativeMode()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G1 X10 Y20 Z60 F6000");
        await bench.Host.ExecuteCodeAsync($"G60 S{ToolChangePoint}");
        await bench.Host.ExecuteCodeAsync("G1 X50 Y50 Z5");

        await bench.Host.ExecuteCodeAsync("G91");
        Assert.That(await bench.Host.ExecuteCodeAsync($"G1 R{ToolChangePoint} Z0"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.WaitForMachinePositionAsync(Z, 60.0);
        Assert.That(await UserPositionAsync(bench), Is.EqualTo((50.0f, 50.0f, 60.0f)), "G91 does not make R's offsets relative to the current position");

        await bench.Host.ExecuteCodeAsync("G1 Z1");
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.WaitForMachinePositionAsync(Z, 61.0);
        Assert.That(await UserPositionAsync(bench), Is.EqualTo((50.0f, 50.0f, 61.0f)), "the next move without R is relative again");
    }

    /// <summary>G53 G1 R is measured from the restore point, as G1 R is</summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove tests for a restore point before g53Active. On the emulation bench, with restore point
    /// 2 at Z60, "G53 G1 R2 Z1" makes Z's user and machine position 61
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task RIsMeasuredFromTheRestorePointUnderG53()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G1 X10 Y20 Z60 F6000");
        await bench.Host.ExecuteCodeAsync($"G60 S{ToolChangePoint}");
        await bench.Host.ExecuteCodeAsync("G1 X50 Y50 Z5");

        Assert.That(await bench.Host.ExecuteCodeAsync($"G53 G1 R{ToolChangePoint} Z1"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.WaitForMachinePositionAsync(Z, 61.0);
        Assert.That(await UserPositionAsync(bench), Is.EqualTo((50.0f, 50.0f, 61.0f)));
    }

    /// <summary>
    /// G1 R adds no workplace offset: the restore point already holds the position the workplace offset gave it, so
    /// G1 R2 X0 Y0 goes back to the same machine position whichever workplace is selected
    /// </summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove tests for a restore point before adding GetWorkplaceOffset. On the emulation bench,
    /// with restore point 2 at X10 Y20, "G10 L2 P2 X100 Y50", "G55" and "G1 R2 X0 Y0" make the machine position 10,
    /// 20 and the user position -90, -30, where "G1 X0 Y0" makes the machine position 100, 50
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task RAddsNoWorkplaceOffset()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G1 X10 Y20 Z60 F6000");
        await bench.Host.ExecuteCodeAsync($"G60 S{ToolChangePoint}");
        await bench.Host.ExecuteCodeAsync("G1 X50 Y50 Z5");
        await bench.Host.ExecuteCodeAsync("G10 L2 P2 X100 Y50");
        await bench.Host.ExecuteCodeAsync("G55");

        Assert.That(await bench.Host.ExecuteCodeAsync($"G1 R{ToolChangePoint} X0 Y0"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");
        await WaitForMachinePositionAsync(bench, 10.0f, 20.0f, 5.0f);
        Assert.That(await UserPositionAsync(bench), Is.EqualTo((-90.0f, -30.0f, 5.0f)), "the user position is measured from the G55 origin");

        await bench.Host.ExecuteCodeAsync("G1 X0 Y0");
        await bench.Host.ExecuteCodeAsync("M400");
        await WaitForMachinePositionAsync(bench, 100.0f, 50.0f, 5.0f);
    }

    /// <summary>
    /// The real tool change: a tpost.g, a system macro, lowers the head with G1 R2 to the Z saved before the change,
    /// and the restore point, being user coordinates, still has the new tool's offset applied to it
    /// </summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove tests for a restore point before runningSystemMacro, and ToolOffsetTransform then
    /// subtracts the tool offset. On the emulation bench, with tool 1 offset X5 Y-3 Z1 and the head at 50, 50, 50,
    /// "T1" running a tpost1.g of "G1 R2 Z0 F1000" leaves the user position 55, 47, 50 and the machine position 50, 50,
    /// 49; "G1 R2 X0 Y0 Z0" then makes the user position 50, 50, 50 and the machine position 45, 53, 49
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task TpostReturnsToTheSavedZWithTheNewToolsOffset()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, TwoTools, Machines.Xyz.Homed)
                                             .WithSd(sd => sd.WriteSys("tpost1.g", $"G1 R{ToolChangePoint} Z0 F1000\n"))
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("G1 X50 Y50 Z50 F6000");
        Assert.That(await bench.Host.ExecuteCodeAsync("T1"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");
        await WaitForMachinePositionAsync(bench, 50.0f, 50.0f, 50.0f - ToolOffset.Z);
        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench), Is.EqualTo((50.0f + ToolOffset.X, 50.0f + ToolOffset.Y, 50.0f)),
                        "tpost1.g took Z back to the saved 50 and left X and Y where the tool change put them");
            Assert.That(await RestorePointCoordsAsync(bench, ToolChangePoint), Is.EqualTo(new[] { 50.0f, 50.0f, 50.0f }));
        });

        await bench.Host.ExecuteCodeAsync($"G1 R{ToolChangePoint} X0 Y0 Z0");
        await bench.Host.ExecuteCodeAsync("M400");
        await WaitForMachinePositionAsync(bench, 50.0f - ToolOffset.X, 50.0f - ToolOffset.Y, 50.0f - ToolOffset.Z);
        Assert.That(await UserPositionAsync(bench), Is.EqualTo((50.0f, 50.0f, 50.0f)));
    }

    /// <summary>R takes an expression, and a fraction names the restore point below it</summary>
    /// <remarks>
    /// RRF reads R with GetUIValue. On the emulation bench, with restore point 2 at Z60, "G1 R2.5 Z0" makes Z 60 and
    /// "G1 R{1+1} Z1" makes it 61
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task RTakesAnExpressionAndAFraction()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G1 X10 Y20 Z60 F6000");
        await bench.Host.ExecuteCodeAsync($"G60 S{ToolChangePoint}");
        await bench.Host.ExecuteCodeAsync("G1 X50 Y50 Z5");

        Assert.That(await bench.Host.ExecuteCodeAsync("G1 R2.5 Z0"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.That(await UserPositionAsync(bench), Is.EqualTo((50.0f, 50.0f, 60.0f)), "R2.5 names restore point 2");

        Assert.That(await bench.Host.ExecuteCodeAsync("G0 R{1+1} Z1"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.WaitForMachinePositionAsync(Z, 61.0);
        Assert.That(await UserPositionAsync(bench), Is.EqualTo((50.0f, 50.0f, 61.0f)), "G0 takes R as G1 does");
    }

    /// <summary>
    /// R past the visible restore points, negative or with no value is refused, and the move, its feed rate and the
    /// position are left as they were
    /// </summary>
    /// <remarks>
    /// RRF <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2292-L2305">GCodes::DoStraightMove</see>
    /// refuses a number past NumVisibleRestorePoints with "bad restore point number", and GetUIValue refuses a negative
    /// one, or none, with "expected number after 'R'". DSF reads R as T R and M106 R read it, so its refusals are those
    /// of every parameter that is too high or not a whole number of 0 or more. On the emulation bench "G1 R6 Z0",
    /// "G1 R7 Z0" and "G1 R100 Z0" reply "bad restore point number", "G1 R-1 Z0" and "G1 R Z0" reply "expected number
    /// after 'R'", and none of them moves Z or changes the feed rate
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    [RrfDifference]
    public async Task RThatNamesNoVisibleRestorePointIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G1 X50 Y50 Z5 F3000");
        await bench.Host.ExecuteCodeAsync("M400");
        int movesBefore = bench.CanMaster.ScheduledMoves().Count;

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync($"G1 R{DuetControlServer.Motion.RestorePoint.NumVisible} Z0 F1000"),
                        Reply.IsError(CodeErrors.ParameterTooHigh('R')));
            Assert.That(await bench.Host.ExecuteCodeAsync("G1 R100 Z0 F1000"), Reply.IsError(CodeErrors.ParameterTooHigh('R')));
            Assert.That(await bench.Host.ExecuteCodeAsync("G1 R-1 Z0 F1000"), Reply.IsError(CodeErrors.InvalidParameterValue('R')));
            Assert.That(await bench.Host.ExecuteCodeAsync("G1 R Z0 F1000"), Reply.IsError(CodeErrors.ExpectedNumber('R')));
            await bench.Host.ExecuteCodeAsync("M400");

            Assert.That(await UserPositionAsync(bench), Is.EqualTo((50.0f, 50.0f, 5.0f)), "no refused move changed the position");
            Assert.That(await bench.Host.ReadInputAsync(input => input.FeedRate), Is.EqualTo(3000.0f), "no refused move set the feed rate");
            Assert.That(bench.CanMaster.ScheduledMoves(), Has.Count.EqualTo(movesBefore), "no refused move was scheduled");
        });
    }

    /// <summary>A special move ignores R, even one that names no restore point, and moves the motors to what it names</summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove reads R only when moveType is 0. On the emulation bench, with restore point 2 at Z60,
    /// "G1 H2 R2 Z1" makes Z's machine position 1, and "G1 H2 R9 Z2" replies nothing and makes it 2
    /// </remarks>
    [Test]
    public async Task ASpecialMoveIgnoresR()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G1 X10 Y20 Z60 F6000");
        await bench.Host.ExecuteCodeAsync($"G60 S{ToolChangePoint}");
        await bench.Host.ExecuteCodeAsync("G1 X50 Y50 Z5");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.That(await bench.Host.ExecuteCodeAsync($"G1 H2 R{ToolChangePoint} Z1"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.WaitForMachinePositionAsync(Z, 1.0);

        Assert.That(await bench.Host.ExecuteCodeAsync("G1 H2 R9 Z2"), Reply.IsEmpty, "R is not read, so it is not checked");
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.WaitForMachinePositionAsync(Z, 2.0);
    }

    /// <summary>G1 R with no axis moves nothing, and its F still sets the feed rate</summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove applies the restore point only to the axes the code names. On the emulation bench,
    /// with the head at 50, 50, 5, "G1 R2 F1234" leaves it there and makes the feed rate 1234
    /// </remarks>
    [Test]
    public async Task RWithNoAxisMovesNothing()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G1 X10 Y20 Z60 F6000");
        await bench.Host.ExecuteCodeAsync($"G60 S{ToolChangePoint}");
        await bench.Host.ExecuteCodeAsync("G1 X50 Y50 Z5");
        await bench.Host.ExecuteCodeAsync("M400");
        int movesBefore = bench.CanMaster.ScheduledMoves().Count;

        Assert.That(await bench.Host.ExecuteCodeAsync($"G1 R{ToolChangePoint} F1234"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.Multiple(async () =>
        {
            Assert.That(await UserPositionAsync(bench), Is.EqualTo((50.0f, 50.0f, 5.0f)));
            Assert.That(await bench.Host.ReadInputAsync(input => input.FeedRate), Is.EqualTo(1234.0f));
            Assert.That(bench.CanMaster.ScheduledMoves(), Has.Count.EqualTo(movesBefore), "nothing was scheduled");
        });
    }

    /// <summary>The axis limits apply to the position G1 R names: an absolute move past them is refused</summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove limits the target after the restore point is added. On the emulation bench, with
    /// M564 S1 and restore point 2 at 10, 20, 60, "G1 R2 Z100" (Z160, past Z's 150) and "G1 R2 X-100" are errors and
    /// leave the head where it was
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task TheAxisLimitsApplyToTheRestoredPosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 S1 H0", Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G1 X10 Y20 Z60 F6000");
        await bench.Host.ExecuteCodeAsync($"G60 S{ToolChangePoint}");
        await bench.Host.ExecuteCodeAsync("G1 X50 Y50 Z5");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync($"G1 R{ToolChangePoint} Z{Machines.ZMax - 50.0f}"), Reply.IsError(),
                        "the restore point's Z plus the offset is past Z's upper limit");
            Assert.That(await bench.Host.ExecuteCodeAsync($"G1 R{ToolChangePoint} X-100"), Reply.IsError(),
                        "the restore point's X plus the offset is below X's lower limit");
            await bench.Host.ExecuteCodeAsync("M400");
            Assert.That(await UserPositionAsync(bench), Is.EqualTo((50.0f, 50.0f, 5.0f)));
        });
    }

    /// <summary>
    /// In relative mode a G1 R past the axis limits is cut short at the limit, as a relative move is, although the
    /// restore point makes the target absolute
    /// </summary>
    /// <remarks>
    /// RRF <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2666-L2676">GCodes::DoStraightMove</see>
    /// decides between refusing and limiting by axesRelative alone (question 36). On the emulation bench, with M564 S1
    /// and restore point 2 at Z60, "G1 R2 Z100" is refused under G90 and under G91 takes Z to 150
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task InRelativeModeTheRestoredPositionIsLimited()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 S1 H0", Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G1 X10 Y20 Z60 F6000");
        await bench.Host.ExecuteCodeAsync($"G60 S{ToolChangePoint}");
        await bench.Host.ExecuteCodeAsync("G1 X50 Y50 Z5");

        await bench.Host.ExecuteCodeAsync("G91");
        Assert.That(await bench.Host.ExecuteCodeAsync($"G1 R{ToolChangePoint} Z100"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.WaitForMachinePositionAsync(Z, Machines.ZMax);
        Assert.That(await UserPositionAsync(bench), Is.EqualTo((50.0f, 50.0f, Machines.ZMax)));
    }

    /// <summary>Under G20 the offsets from the restore point are in inches, and the restore point stays in mm</summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove reads each axis with GetDistance. On the emulation bench, with restore point 2 at X10,
    /// "G20" then "G1 R2 X1" makes X 35.4
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ROffsetsAreInInchesUnderG20()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G1 X10 Y20 Z60 F6000");
        await bench.Host.ExecuteCodeAsync($"G60 S{ToolChangePoint}");
        await bench.Host.ExecuteCodeAsync("G1 X50 Y50 Z5");

        await bench.Host.ExecuteCodeAsync("G20");
        Assert.That(await bench.Host.ExecuteCodeAsync($"G1 R{ToolChangePoint} X1"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.WaitForMachinePositionAsync(X, 35.4);
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[X].UserPosition), Is.EqualTo(35.4f).Within(1e-3f));
    }
}
