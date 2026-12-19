using System.Threading.Tasks;
using NUnit.Framework;
using static System.FormattableString;

namespace SystemTests.Scenarios.Codes.Motion;

/// <summary>
/// G53, machine coordinates for the rest of the line, asserted against RepRapFirmware's
/// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2433-L2436">GCodes::DoStraightMove</see>,
/// which adds the selected tool's offset to the coordinate so that the tool transform's subtraction of it cancels, and
/// leaves out the workplace offset
/// </summary>
[TestFixture]
[GCode("G53")]
public class G53Tests : BenchFixture
{
    /// <summary>Tool 0's offsets, mm (G10 P0), those of the printer the bug was found on</summary>
    private const float ToolXOffset = 22.13f, ToolYOffset = 42.12f, ToolZOffset = -12.228f;

    /// <summary>Tool 0 with offsets in X, Y and Z, not selected</summary>
    /// <param name="parameters">Further M563 parameters, such as the drives</param>
    private static ConfigPart OffsetTool(string parameters = "")
        => Invariant($"M563 P0 S\"tool\"{parameters}\nG10 P0 X{ToolXOffset} Y{ToolYOffset} Z{ToolZOffset}");

    /// <summary>The lower X and upper Y limits of the printer the bug was found on, mm (M208)</summary>
    private const float XMin = -14.0f, YMax = 143.0f;

    /// <summary>That printer's M208 limits, applied to moves</summary>
    private static readonly ConfigPart PrinterLimits = Invariant($"M208 X{XMin}:{Machines.XyMax} Y0:{YMax}\nM564 S1");

    /// <summary>The workplace offsets G10 L2 gives the selected workplace (G54), mm</summary>
    private const float WorkplaceXOffset = 5.0f, WorkplaceYOffset = 6.0f;

    /// <summary>Gives the selected workplace (G54) offsets in X and Y</summary>
    private static readonly ConfigPart Workplace = Invariant($"G10 L2 P1 X{WorkplaceXOffset} Y{WorkplaceYOffset}");

    /// <summary>One X or Y step, the most a reported machine position can be off by</summary>
    private const double XyStep = 1.0 / Machines.XyStepsPerMm;

    /// <summary>One Z step</summary>
    private const double ZStep = 1.0 / Machines.ZStepsPerMm;

    /// <summary>An axis' user position</summary>
    private static Task<float?> UserPositionAsync(Bench bench, int axis)
        => bench.Host.ReadModelAsync(model => model.Move.Axes[axis].UserPosition);

    /// <summary>An axis' machine position once it has settled at the expected value, or its last reading</summary>
    private static Task<double> MachinePositionAsync(Bench bench, int axis, double expected, double tolerance = 1e-3)
        => bench.Host.SettledNumberAsync(model => model.Move.Axes[axis].MachinePosition, expected, tolerance);

    /// <summary>Send a code and wait for the moves it queued to finish</summary>
    private static async Task<string> MoveAsync(Bench bench, string code)
    {
        string reply = await bench.Host.ExecuteCodeAsync(code);
        await bench.Host.ExecuteCodeAsync("M400");
        return reply;
    }

    /// <summary>
    /// With a tool selected, a G53 move to a machine position inside the limits is accepted and reaches it; the user
    /// position is the machine position plus the tool's offset
    /// </summary>
    /// <remarks>
    /// The printer's case: on the emulation bench, with tool 0's offsets X22.13 Y42.12 and "M208 X-14:200 Y0:143",
    /// "G53 G1 X-11.2 Y136.8" makes move.axes[0].machinePosition -11.2 and move.axes[1].machinePosition 136.8, and their
    /// userPosition 10.93 and 178.92
    /// </remarks>
    [Test]
    public async Task G53ReachesTheMachinePositionWithAToolSelected()
    {
        const float targetX = -11.2f, targetY = 136.8f;
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), PrinterLimits, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");

        Assert.That(await MoveAsync(bench, Invariant($"G53 G1 X{targetX} Y{targetY} F6000")), Reply.IsEmpty, "the machine position is inside the limits");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, targetX), Is.EqualTo(targetX).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 1, targetY), Is.EqualTo(targetY).Within(1e-3), "move.axes[1].machinePosition");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(targetX + ToolXOffset).Within(1e-3f), "move.axes[0].userPosition");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(targetY + ToolYOffset).Within(1e-3f), "move.axes[1].userPosition");
        });
    }

    /// <summary>Without G53 the tool offset applies, so the same X is outside the limits and the move is refused</summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove refuses a move whose machine position is outside the limits; on the emulation bench,
    /// with tool 0's X offset 22.13 and "M208 X-14:200", "G1 X-11.2" is refused
    /// </remarks>
    [Test]
    public async Task WithoutG53TheToolOffsetApplies()
    {
        const float targetX = -11.2f;
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), PrinterLimits, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");

        Assert.That(await MoveAsync(bench, Invariant($"G1 X{targetX} F6000")), Reply.IsError(), Invariant($"machine X {targetX - ToolXOffset} is below the limit"));
        Assert.That(await MachinePositionAsync(bench, 0, 0.0), Is.EqualTo(0.0).Within(1e-3), "move.axes[0].machinePosition is unchanged");
    }

    /// <summary>G53 lasts for its line only: the next line's move applies the tool offset again</summary>
    /// <remarks>
    /// RRF StringParser clears g53Active at the end of the line; on the emulation bench, with tool 0's Y offset 42.12
    /// and M564 S0, "G53 G1 Y196.8" makes move.axes[1].machinePosition 196.8 and the following "G1 Y100" makes it 57.875
    /// (57.88 to the nearest step)
    /// </remarks>
    [Test]
    public async Task G53LastsForItsLineOnly()
    {
        const float machineY = 196.8f, userY = 100.0f;
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, Invariant($"G53 G1 Y{machineY} F6000"));
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 1, machineY), Is.EqualTo(machineY).Within(1e-3), "G53 reaches the machine position");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(machineY + ToolYOffset).Within(1e-3f), "move.axes[1].userPosition");
        });

        await MoveAsync(bench, Invariant($"G1 Y{userY}"));
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 1, userY - ToolYOffset, XyStep), Is.EqualTo(userY - ToolYOffset).Within(XyStep),
                        "G1 on the next line applies the offset");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(userY).Within(1e-3f), "move.axes[1].userPosition");
        });
    }

    /// <summary>G53 covers every code after it on its line</summary>
    /// <remarks>On the emulation bench, with tool 0's X offset 22.13, "G53 G1 X0 G1 X5" makes move.axes[0].machinePosition 5</remarks>
    [Test]
    public async Task G53CoversEveryCodeOnItsLine()
    {
        const float firstX = 0.0f, secondX = 5.0f;
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, Invariant($"G53 G1 X{firstX} F6000 G1 X{secondX}"));

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, secondX), Is.EqualTo(secondX).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(secondX + ToolXOffset).Within(1e-3f), "move.axes[0].userPosition");
        });
    }

    /// <summary>G53 reaches the machine position on an axis the tool has no offset for</summary>
    /// <remarks>On the emulation bench, with tool 0's offsets X22.13 Y42.12 Z-12.228, "G53 G1 U10" makes move.axes[3].machinePosition 10</remarks>
    [Test]
    public async Task G53OnAnAxisWithoutAToolOffset()
    {
        const float targetU = 10.0f;
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, OffsetTool(), Machines.Xyzu.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, Invariant($"G53 G1 U{targetU} F6000"));

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, Machines.UAxis, targetU), Is.EqualTo(targetU).Within(1e-3), "move.axes[3].machinePosition");
            Assert.That(await UserPositionAsync(bench, Machines.UAxis), Is.EqualTo(targetU).Within(1e-3f), "move.axes[3].userPosition");
        });
    }

    /// <summary>G53 cancels the tool's Z offset as it does X and Y</summary>
    /// <remarks>On the emulation bench, with tool 0's Z offset -12.228, "G53 G1 Z5" makes move.axes[2].machinePosition 5 and its userPosition -7.228</remarks>
    [Test]
    public async Task G53CancelsTheToolsZOffset()
    {
        const float targetZ = 5.0f;
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, Invariant($"G53 G1 Z{targetZ} F600"));

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 2, targetZ), Is.EqualTo(targetZ).Within(1e-3), "move.axes[2].machinePosition");
            Assert.That(await UserPositionAsync(bench, 2), Is.EqualTo(targetZ + ToolZOffset).Within(1e-3f), "move.axes[2].userPosition");
        });
    }

    /// <summary>With no tool selected, G53 leaves out the workplace offset</summary>
    /// <remarks>
    /// On the emulation bench, with G54's offsets X5 Y6 and no tool, "G53 G1 X10 Y10" makes the machine positions 10 and
    /// the user positions 5 and 4
    /// </remarks>
    [Test]
    public async Task G53IgnoresTheWorkplaceOffsetWithNoTool()
    {
        const float targetX = 10.0f, targetY = 10.0f;
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Workplace, Machines.Xyz.Homed);

        await MoveAsync(bench, Invariant($"G53 G1 X{targetX} Y{targetY} F6000"));

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, targetX), Is.EqualTo(targetX).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 1, targetY), Is.EqualTo(targetY).Within(1e-3), "move.axes[1].machinePosition");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(targetX - WorkplaceXOffset).Within(1e-3f), "move.axes[0].userPosition");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(targetY - WorkplaceYOffset).Within(1e-3f), "move.axes[1].userPosition");
        });
    }

    /// <summary>With a tool selected and a workplace offset, G53 leaves out both, and the next line applies both</summary>
    /// <remarks>
    /// On the emulation bench, with tool 0's offsets X22.13 Y42.12 and G54's X5 Y6, "G53 G1 X10 Y10" makes the machine
    /// positions 10 and the user positions 27.13 and 46.12; "G1 X10 Y10" then makes the machine positions -7.125 and
    /// -26.125, -7.13 and -26.12 to the nearest step
    /// </remarks>
    [Test]
    public async Task G53IgnoresTheWorkplaceAndToolOffsetsTogether()
    {
        const float targetX = 10.0f, targetY = 10.0f;
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), Workplace, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, Invariant($"G53 G1 X{targetX} Y{targetY} F6000"));
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, targetX), Is.EqualTo(targetX).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 1, targetY), Is.EqualTo(targetY).Within(1e-3), "move.axes[1].machinePosition");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(targetX + ToolXOffset - WorkplaceXOffset).Within(1e-3f), "move.axes[0].userPosition");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(targetY + ToolYOffset - WorkplaceYOffset).Within(1e-3f), "move.axes[1].userPosition");
        });

        await MoveAsync(bench, Invariant($"G1 X{targetX} Y{targetY}"));
        double machineX = targetX + WorkplaceXOffset - ToolXOffset, machineY = targetY + WorkplaceYOffset - ToolYOffset;
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, machineX, XyStep), Is.EqualTo(machineX).Within(XyStep), "move.axes[0].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 1, machineY, XyStep), Is.EqualTo(machineY).Within(XyStep), "move.axes[1].machinePosition");
        });
    }

    /// <summary>Under G91 the move is relative and G53 has no effect, the tool offset included</summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove tests axesRelative before g53Active; on the emulation bench, with tool 0's X offset
    /// 22.13 and machine X at 5, "G91" then "G53 G1 X5" makes move.axes[0].machinePosition 10 and its userPosition 32.13
    /// </remarks>
    [Test]
    public async Task UnderG91G53HasNoEffect()
    {
        const float startX = 5.0f, distance = 5.0f, endX = startX + distance;
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");
        await MoveAsync(bench, Invariant($"G53 G1 X{startX} F6000"));

        await bench.Host.ExecuteCodeAsync("G91");
        await MoveAsync(bench, Invariant($"G53 G1 X{distance}"));

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, endX), Is.EqualTo(endX).Within(1e-3), "move.axes[0].machinePosition moves on by the distance");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(endX + ToolXOffset).Within(1e-3f), "move.axes[0].userPosition");
        });
    }

    /// <summary>G53 in a tool change macro, with the new tool selected, reaches the machine position</summary>
    /// <remarks>
    /// RRF runs tpost with runningSystemMacro set, which only leaves out the workplace offset; on the emulation bench,
    /// with tool 0's offsets X22.13 Y42.12, a tpost0.g of "G53 G1 X50 Y60" leaves move.axes[0].machinePosition 50 and
    /// move.axes[1].machinePosition 60 after T0
    /// </remarks>
    [Test]
    public async Task G53InAToolChangeMacro()
    {
        const float targetX = 50.0f, targetY = 60.0f;
        await using Bench bench = await Bench.With(Machines.Xyz, OffsetTool(), Machines.Xyz.Homed)
                                             .WithSd(sd => sd.WriteSys("tpost0.g", Invariant($"G53 G1 X{targetX} Y{targetY} F6000\nM400\n")))
                                             .StartAsync();

        Assert.That(await MoveAsync(bench, "T0"), Reply.IsEmpty, "T0 runs tpost0.g");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, targetX), Is.EqualTo(targetX).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 1, targetY), Is.EqualTo(targetY).Within(1e-3), "move.axes[1].machinePosition");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(targetX + ToolXOffset).Within(1e-3f), "move.axes[0].userPosition");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(targetY + ToolYOffset).Within(1e-3f), "move.axes[1].userPosition");
        });
    }

    /// <summary>The babysteps M290 gives X and Z, mm</summary>
    private const float XBabystep = 0.3f, ZBabystep = 0.5f;

    /// <summary>
    /// G53 ignores babystepping: the machine position is the coordinate named, and the user position is what the inverse
    /// transform makes of it, so a later move back to that user position does not move the axis
    /// </summary>
    /// <remarks>
    /// RRF <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2433-L2436">GCodes::DoStraightMove</see>
    /// cancels only the tool offset, and
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L5015-L5019">ToolOffsetTransform</see>
    /// adds every axis' babystep; on the emulation bench, with "M290 X0.3 Z0.5", "G53 G1 X10 Z5" makes
    /// move.axes[0].machinePosition 10.3 and move.axes[2].machinePosition 5.5. DSF reaches the machine position named,
    /// because G53 says where the machine is to go and a babystep is an adjustment of user coordinates (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1389">RepRapFirmware#1389</see>, DECISIONS.md 32)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task G53IgnoresTheBabystep()
    {
        const float targetX = 10.0f, targetZ = 5.0f;
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");
        await MoveAsync(bench, Invariant($"M290 X{XBabystep} Z{ZBabystep}"));

        await MoveAsync(bench, Invariant($"G53 G1 X{targetX} Z{targetZ} F600"));

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, targetX, XyStep), Is.EqualTo(targetX).Within(XyStep), "move.axes[0].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 2, targetZ, ZStep), Is.EqualTo(targetZ).Within(ZStep), "move.axes[2].machinePosition");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(targetX + ToolXOffset - XBabystep).Within(1e-3f), "move.axes[0].userPosition");
            Assert.That(await UserPositionAsync(bench, 2), Is.EqualTo(targetZ + ToolZOffset - ZBabystep).Within(1e-3f), "move.axes[2].userPosition");
        });

        await MoveAsync(bench, Invariant($"G1 X{targetX + ToolXOffset - XBabystep} Z{targetZ + ToolZOffset - ZBabystep}"));
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, targetX, XyStep), Is.EqualTo(targetX).Within(XyStep), "G1 to X's user position does not move it");
            Assert.That(await MachinePositionAsync(bench, 2, targetZ, ZStep), Is.EqualTo(targetZ).Within(ZStep), "nor Z");
        });
    }

    /// <summary>Tool 0's Z hop, mm (M207 Z)</summary>
    private const float ZHop = 2.0f;

    /// <summary>Firmware retraction for tool 0, with a Z hop</summary>
    private static readonly ConfigPart Retraction = Invariant($"M207 S1 F600 Z{ZHop}");

    /// <summary>Whether tool 0 is firmware-retracted</summary>
    private static Task<bool> IsRetractedAsync(Bench bench) => bench.Host.ReadModelAsync(model => model.Tools[0]!.IsRetracted);

    /// <summary>
    /// G53 ignores the Z hop of a retracted tool and takes the hop off the axis it moves, so G11 leaves that axis where
    /// G53 put it
    /// </summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove cancels only the tool offset, and ToolOffsetTransform adds Tool::GetActualZHop to every
    /// axis of the tool's Z map; on the emulation bench, with tool 0's Z offset -12.228 and "M207 S1 F600 Z2", after G10
    /// "G53 G1 Z5" leaves move.axes[2].machinePosition 7, and G11 brings it down to 5. DSF reaches the machine position
    /// named, and since Z is then no longer lifted, G11 has no hop to undo on it (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1389">RepRapFirmware#1389</see>, DECISIONS.md 32 and 48)
    /// </remarks>
    [Test]
    [RrfDifference]
    [Category("KnownGap")]
    public async Task G53IgnoresTheZHopAndTakesItOff()
    {
        const float targetZ = 5.0f;
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, OffsetTool(" D0"), Retraction, Machines.Xyze.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");
        await MoveAsync(bench, Invariant($"G53 G1 Z{targetZ} F600"));
        await MoveAsync(bench, "G10");
        Assert.That(await MachinePositionAsync(bench, 2, targetZ + ZHop), Is.EqualTo(targetZ + ZHop).Within(1e-3), "G10 lifts Z by the hop");

        await MoveAsync(bench, Invariant($"G53 G1 Z{targetZ}"));
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 2, targetZ), Is.EqualTo(targetZ).Within(1e-3), "move.axes[2].machinePosition");
            Assert.That(await UserPositionAsync(bench, 2), Is.EqualTo(targetZ + ToolZOffset).Within(1e-3f), "move.axes[2].userPosition");
            Assert.That(await IsRetractedAsync(bench), Is.True, "the filament stays retracted");
        });

        await MoveAsync(bench, "G11");
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 2, targetZ), Is.EqualTo(targetZ).Within(1e-3), "G11 does not lower Z again");
            Assert.That(await UserPositionAsync(bench, 2), Is.EqualTo(targetZ + ToolZOffset).Within(1e-3f), "move.axes[2].userPosition");
            Assert.That(await IsRetractedAsync(bench), Is.False, "tools[0].isRetracted");
        });
    }

    /// <summary>An extruder on <see cref="Machines.Xyzu"/>, with cold extrusion allowed</summary>
    private static readonly ConfigPart XyzuExtruder = Invariant($"""
        M569 P{Expansion.Driver(Machines.DriverBoard, Machines.EDriver)} S1
        M584 E{Expansion.Driver(Machines.DriverBoard, Machines.EDriver)}
        M92 E{Machines.EStepsPerMm}
        M302 P1
        """);

    /// <summary>
    /// With a tool that hops Z and U, G53 naming U takes the hop off U alone, so G11 lowers Z and leaves U where G53 put
    /// it
    /// </summary>
    /// <remarks>
    /// RRF hops every axis of the tool's Z map by the one Tool::GetActualZHop
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1791-L1806">GCodes::RunStateMachine</see>)
    /// and ToolOffsetTransform adds it to each of them; on the emulation bench, with "M563 P0 D0 Z2:3" and "M207 S1 F600
    /// Z2", Z and U at 10, G10 lifts both to 12, "G53 G1 U5" sends U to 7, and G11 brings Z to 10 and U to 5. DSF sends U
    /// to 5 and leaves it there, because G53 ignores the hop and an axis G53 has moved is no longer lifted
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1389">RepRapFirmware#1389</see>, DECISIONS.md 32 and 48)
    /// </remarks>
    [Test]
    [RrfDifference]
    [Category("KnownGap")]
    public async Task G53TakesTheZHopOffOnlyTheAxesItNames()
    {
        const float startZ = 10.0f, startU = 10.0f, targetU = 5.0f;
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, XyzuExtruder, Invariant($"M563 P0 S\"hop\" D0 Z2:{Machines.UAxis}"),
                                                         Retraction, Machines.Xyzu.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");
        await MoveAsync(bench, Invariant($"G53 G1 Z{startZ} U{startU} F600"));
        await MoveAsync(bench, "G10");
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 2, startZ + ZHop), Is.EqualTo(startZ + ZHop).Within(1e-3), "G10 lifts Z by the hop");
            Assert.That(await MachinePositionAsync(bench, Machines.UAxis, startU + ZHop), Is.EqualTo(startU + ZHop).Within(1e-3), "and U, which the tool's Z map includes");
        });

        await MoveAsync(bench, Invariant($"G53 G1 U{targetU}"));
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, Machines.UAxis, targetU), Is.EqualTo(targetU).Within(1e-3), "move.axes[3].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 2, startZ + ZHop), Is.EqualTo(startZ + ZHop).Within(1e-3), "Z stays lifted");
        });

        await MoveAsync(bench, "G11");
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 2, startZ), Is.EqualTo(startZ).Within(1e-3), "G11 lowers Z");
            Assert.That(await MachinePositionAsync(bench, Machines.UAxis, targetU), Is.EqualTo(targetU).Within(1e-3), "and leaves U where G53 put it");
            Assert.That(await IsRetractedAsync(bench), Is.False, "tools[0].isRetracted");
        });
    }

    /// <summary>The X and U offsets of the tools that map a letter onto U, mm (G10)</summary>
    private const float MappedXOffset = 5.0f, MappedUOffset = 7.0f;

    /// <summary>Where <see cref="G53IgnoresTheToolsAxisMap"/> sends the letter with G53 and then with an ordinary move, mm</summary>
    private const float MappedMachineTarget = 20.0f, MappedUserTarget = 10.0f;

    /// <summary>Tool 0 with the given axis map and offsets in X and U, not selected</summary>
    /// <param name="map">The map, as M563 takes it, such as "X3"</param>
    private static ConfigPart MappedTool(string map)
        => Invariant($"M563 P0 S\"map\" {map}\nG10 P0 X{MappedXOffset} U{MappedUOffset}");

    /// <summary>
    /// G53 ignores the selected tool's axis map: it moves the axis carrying the letter it names to that machine position
    /// and leaves the axes the letter is mapped onto alone, and the next ordinary move follows the map again
    /// </summary>
    /// <param name="map">The tool's map</param>
    /// <param name="letter">The letter G53 names</param>
    /// <param name="axis">The index of the axis carrying <paramref name="letter"/></param>
    /// <param name="axisAfterMove">Where that axis is once an ordinary move sends the letter to <see cref="MappedUserTarget"/></param>
    /// <remarks>
    /// RRF GCodes::DoStraightMove adds the named letter's tool offset, and
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L4994-L5029">ToolOffsetTransform</see>
    /// gives every axis of the letter's map that coordinate less its own offset; on the emulation bench, with "M563 P0
    /// X3" and "G10 P0 X5 U7" selected, "G53 G1 X20" sends U to 18 and leaves X alone, and with "M563 P1 X0:3" it sends
    /// X to 20 and U to 18. DSF moves only the axis lettered X, because G53 names a machine axis and a tool change macro
    /// on an IDEX machine has to be able to park each carriage by its own letter (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1388">RepRapFirmware#1388</see>, DECISIONS.md 33)
    /// </remarks>
    [TestCase("X3", 'X', 0, MappedMachineTarget, Description = "X mapped onto U alone")]
    [TestCase("X0:3", 'X', 0, MappedUserTarget - MappedXOffset, Description = "X driving X and U")]
    [TestCase("Z3", 'Z', 2, MappedMachineTarget, Description = "Z mapped onto U alone")]
    [RrfDifference]
    public async Task G53IgnoresTheToolsAxisMap(string map, char letter, int axis, double axisAfterMove)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, MappedTool(map));
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, Invariant($"G53 G1 {letter}{MappedMachineTarget} F600"));
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, axis, MappedMachineTarget), Is.EqualTo(MappedMachineTarget).Within(1e-3), $"G53 moves the axis lettered {letter}");
            Assert.That(await MachinePositionAsync(bench, Machines.UAxis, 0.0), Is.EqualTo(0.0).Within(1e-3), "and leaves U alone");
        });

        await MoveAsync(bench, Invariant($"G1 {letter}{MappedUserTarget}"));
        double machineU = MappedUserTarget - MappedUOffset;
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, Machines.UAxis, machineU), Is.EqualTo(machineU).Within(1e-3), $"G1 {letter} moves U through the map");
            Assert.That(await MachinePositionAsync(bench, axis, axisAfterMove), Is.EqualTo(axisAfterMove).Within(1e-3), $"move.axes[{axis}].machinePosition");
        });
    }

    /// <summary>
    /// With X mapped onto U, G53 U names U itself and reaches its machine position, rather than being refused as a G1 U
    /// is (DECISIONS.md 29 and 33). X's user position follows U, so the next ordinary move leaves U there
    /// </summary>
    /// <remarks>On the emulation bench, with "M563 P1 X3" and "G10 P1 X5 U7" selected, "G53 G1 U30" makes move.axes[3].machinePosition 30</remarks>
    [Test]
    public async Task G53UWithXMappedOntoUReachesTheMachinePosition()
    {
        const float targetU = 30.0f, targetY = 10.0f;
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, MappedTool("X3"));
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, Invariant($"G53 G1 U{targetU} F6000"));

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, Machines.UAxis, targetU), Is.EqualTo(targetU).Within(1e-3), "move.axes[3].machinePosition");
            Assert.That(await UserPositionAsync(bench, Machines.UAxis), Is.EqualTo(targetU + MappedUOffset).Within(1e-3f), "move.axes[3].userPosition");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(targetU + MappedUOffset).Within(1e-3f), "move.axes[0].userPosition, which the tool takes from U");
        });

        await MoveAsync(bench, Invariant($"G1 Y{targetY}"));
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 1, targetY), Is.EqualTo(targetY).Within(1e-3), "G1 moves Y");
            Assert.That(await MachinePositionAsync(bench, Machines.UAxis, targetU), Is.EqualTo(targetU).Within(1e-3), "and leaves U where G53 put it");
        });
    }
}
