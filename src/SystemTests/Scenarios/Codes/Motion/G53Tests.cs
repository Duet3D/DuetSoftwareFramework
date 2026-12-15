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
    [Category("KnownGap")]
    [Test]
    public async Task G53ReachesTheMachinePositionWithAToolSelected()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), PrinterLimits, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");

        Assert.That(await MoveAsync(bench, "G53 G1 X-11.2 Y136.8 F6000"), Reply.IsEmpty, "G53 G1 X-11.2 Y136.8 is inside the limits");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, -11.2), Is.EqualTo(-11.2).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 1, 136.8), Is.EqualTo(136.8).Within(1e-3), "move.axes[1].machinePosition");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(-11.2f + ToolXOffset).Within(1e-3f), "move.axes[0].userPosition");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(136.8f + ToolYOffset).Within(1e-3f), "move.axes[1].userPosition");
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
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), PrinterLimits, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");

        Assert.That(await MoveAsync(bench, "G1 X-11.2 F6000"), Reply.IsError(), "machine X -33.33 is below the limit");
        Assert.That(await MachinePositionAsync(bench, 0, 0.0), Is.EqualTo(0.0).Within(1e-3), "move.axes[0].machinePosition is unchanged");
    }

    /// <summary>G53 lasts for its line only: the next line's move applies the tool offset again</summary>
    /// <remarks>
    /// RRF StringParser clears g53Active at the end of the line; on the emulation bench, with tool 0's Y offset 42.12
    /// and M564 S0, "G53 G1 Y196.8" makes move.axes[1].machinePosition 196.8 and the following "G1 Y100" makes it 57.875
    /// (57.88 to the nearest step)
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G53LastsForItsLineOnly()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, "G53 G1 Y196.8 F6000");
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 1, 196.8), Is.EqualTo(196.8).Within(1e-3), "G53 G1 Y196.8 reaches machine Y196.8");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(196.8f + ToolYOffset).Within(1e-3f), "move.axes[1].userPosition");
        });

        await MoveAsync(bench, "G1 Y100");
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 1, 100.0 - ToolYOffset, XyStep), Is.EqualTo(100.0 - ToolYOffset).Within(XyStep),
                        "G1 Y100 on the next line applies the offset");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(100.0f).Within(1e-3f), "move.axes[1].userPosition");
        });
    }

    /// <summary>G53 covers every code after it on its line</summary>
    /// <remarks>On the emulation bench, with tool 0's X offset 22.13, "G53 G1 X0 G1 X5" makes move.axes[0].machinePosition 5</remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G53CoversEveryCodeOnItsLine()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, "G53 G1 X0 F6000 G1 X5");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 5.0), Is.EqualTo(5.0).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(5.0f + ToolXOffset).Within(1e-3f), "move.axes[0].userPosition");
        });
    }

    /// <summary>G53 reaches the machine position on an axis the tool has no offset for</summary>
    /// <remarks>On the emulation bench, with tool 0's offsets X22.13 Y42.12 Z-12.228, "G53 G1 U10" makes move.axes[3].machinePosition 10</remarks>
    [Test]
    public async Task G53OnAnAxisWithoutAToolOffset()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, OffsetTool(), Machines.Xyzu.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, "G53 G1 U10 F6000");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 3, 10.0), Is.EqualTo(10.0).Within(1e-3), "move.axes[3].machinePosition");
            Assert.That(await UserPositionAsync(bench, 3), Is.EqualTo(10.0f).Within(1e-3f), "move.axes[3].userPosition");
        });
    }

    /// <summary>G53 cancels the tool's Z offset as it does X and Y</summary>
    /// <remarks>On the emulation bench, with tool 0's Z offset -12.228, "G53 G1 Z5" makes move.axes[2].machinePosition 5 and its userPosition -7.228</remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G53CancelsTheToolsZOffset()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, "G53 G1 Z5 F600");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 2, 5.0), Is.EqualTo(5.0).Within(1e-3), "move.axes[2].machinePosition");
            Assert.That(await UserPositionAsync(bench, 2), Is.EqualTo(5.0f + ToolZOffset).Within(1e-3f), "move.axes[2].userPosition");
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
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Workplace, Machines.Xyz.Homed);

        await MoveAsync(bench, "G53 G1 X10 Y10 F6000");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 1, 10.0), Is.EqualTo(10.0).Within(1e-3), "move.axes[1].machinePosition");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(10.0f - WorkplaceXOffset).Within(1e-3f), "move.axes[0].userPosition");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(10.0f - WorkplaceYOffset).Within(1e-3f), "move.axes[1].userPosition");
        });
    }

    /// <summary>With a tool selected and a workplace offset, G53 leaves out both, and the next line applies both</summary>
    /// <remarks>
    /// On the emulation bench, with tool 0's offsets X22.13 Y42.12 and G54's X5 Y6, "G53 G1 X10 Y10" makes the machine
    /// positions 10 and the user positions 27.13 and 46.12; "G1 X10 Y10" then makes the machine positions -7.125 and
    /// -26.125, -7.13 and -26.12 to the nearest step
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G53IgnoresTheWorkplaceAndToolOffsetsTogether()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), Workplace, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, "G53 G1 X10 Y10 F6000");
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 1, 10.0), Is.EqualTo(10.0).Within(1e-3), "move.axes[1].machinePosition");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(10.0f + ToolXOffset - WorkplaceXOffset).Within(1e-3f), "move.axes[0].userPosition");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(10.0f + ToolYOffset - WorkplaceYOffset).Within(1e-3f), "move.axes[1].userPosition");
        });

        await MoveAsync(bench, "G1 X10 Y10");
        double machineX = 10.0 + WorkplaceXOffset - ToolXOffset, machineY = 10.0 + WorkplaceYOffset - ToolYOffset;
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
    [Category("KnownGap")]
    [Test]
    public async Task UnderG91G53HasNoEffect()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");
        await MoveAsync(bench, "G53 G1 X5 F6000");

        await bench.Host.ExecuteCodeAsync("G91");
        await MoveAsync(bench, "G53 G1 X5");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-3), "move.axes[0].machinePosition moves on by 5");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(10.0f + ToolXOffset).Within(1e-3f), "move.axes[0].userPosition");
        });
    }

    /// <summary>G53 in a tool change macro, with the new tool selected, reaches the machine position</summary>
    /// <remarks>
    /// RRF runs tpost with runningSystemMacro set, which only leaves out the workplace offset; on the emulation bench,
    /// with tool 0's offsets X22.13 Y42.12, a tpost0.g of "G53 G1 X50 Y60" leaves move.axes[0].machinePosition 50 and
    /// move.axes[1].machinePosition 60 after T0
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G53InAToolChangeMacro()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, OffsetTool(), Machines.Xyz.Homed)
                                             .WithSd(sd => sd.WriteSys("tpost0.g", "G53 G1 X50 Y60 F6000\nM400\n"))
                                             .StartAsync();

        Assert.That(await MoveAsync(bench, "T0"), Reply.IsEmpty, "T0 runs tpost0.g");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 50.0), Is.EqualTo(50.0).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 1, 60.0), Is.EqualTo(60.0).Within(1e-3), "move.axes[1].machinePosition");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(50.0f + ToolXOffset).Within(1e-3f), "move.axes[0].userPosition");
            Assert.That(await UserPositionAsync(bench, 1), Is.EqualTo(60.0f + ToolYOffset).Within(1e-3f), "move.axes[1].userPosition");
        });
    }

    /// <summary>Babystepping still applies under G53: the machine position is the coordinate plus the babystep</summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove cancels only the tool offset, and ToolOffsetTransform adds currentBabyStepOffsets
    /// (QUESTIONS.md 32); on the emulation bench, with tool 0's Z offset -12.228 and "M290 S0.5", "G53 G1 Z5" makes
    /// move.axes[2].machinePosition 5.5 and its userPosition -7.228
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G53KeepsTheBabystep()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, OffsetTool(), Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");
        await MoveAsync(bench, "M290 S0.5");

        await MoveAsync(bench, "G53 G1 Z5 F600");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 2, 5.5, ZStep), Is.EqualTo(5.5).Within(ZStep), "move.axes[2].machinePosition");
            Assert.That(await UserPositionAsync(bench, 2), Is.EqualTo(5.0f + ToolZOffset).Within(1e-3f), "move.axes[2].userPosition");
        });
    }

    /// <summary>The Z hop of a retracted tool still applies under G53: the machine position is the coordinate plus the hop</summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove cancels only the tool offset, and ToolOffsetTransform adds Tool::GetActualZHop
    /// (QUESTIONS.md 32); on the emulation bench, with tool 0's Z offset -12.228 and "M207 S1 F600 Z2", after G10 "G53 G1
    /// Z5" leaves move.axes[2].machinePosition 7, and G11 brings it down to 5
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G53KeepsTheZHopOfARetractedTool()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, OffsetTool(" D0"), "M207 S1 F600 Z2", Machines.Xyze.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");
        await MoveAsync(bench, "G53 G1 Z5 F600");
        await MoveAsync(bench, "G10");

        await MoveAsync(bench, "G53 G1 Z5");
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 2, 7.0), Is.EqualTo(7.0).Within(1e-3), "move.axes[2].machinePosition keeps the hop");
            Assert.That(await UserPositionAsync(bench, 2), Is.EqualTo(5.0f + ToolZOffset).Within(1e-3f), "move.axes[2].userPosition");
        });

        await MoveAsync(bench, "G11");
        Assert.That(await MachinePositionAsync(bench, 2, 5.0), Is.EqualTo(5.0).Within(1e-3), "G11 takes the hop off");
    }

    /// <summary>The X and U offsets of the tools that map X onto U, mm (G10)</summary>
    private const float MappedXOffset = 5.0f, MappedUOffset = 7.0f;

    /// <summary>Tool 0 with X mapped onto the given axes and offsets in X and U, not selected</summary>
    /// <param name="xMap">The axes X drives, as M563 X takes them</param>
    private static ConfigPart MappedTool(string xMap)
        => Invariant($"M563 P0 S\"map\" X{xMap}\nG10 P0 X{MappedXOffset} U{MappedUOffset}");

    /// <summary>
    /// With X mapped onto U alone, G53 X cancels the tool's X offset rather than its U offset, so U is off the named
    /// machine position by the difference
    /// </summary>
    /// <remarks>
    /// RRF GCodes::DoStraightMove adds GetCurrentToolOffset of the named axis, X, and
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L4994-L5029">ToolOffsetTransform</see>
    /// subtracts U's offset from the coordinate it gives U (QUESTIONS.md 33); on the emulation bench, with "M563 P1 X3"
    /// and "G10 P1 X5 U7" selected, "G53 G1 X20" makes move.axes[3].machinePosition 18 and leaves X's at 0
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G53XWithXMappedOntoUCancelsTheXOffset()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, MappedTool("3"));
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, "G53 G1 X20 F6000");

        double machineU = 20.0 + MappedXOffset - MappedUOffset;
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 3, machineU), Is.EqualTo(machineU).Within(1e-3), "move.axes[3].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 0, 0.0), Is.EqualTo(0.0).Within(1e-3), "move.axes[0].machinePosition is unchanged");
            Assert.That(await UserPositionAsync(bench, 0), Is.EqualTo(20.0f + MappedXOffset).Within(1e-3f), "move.axes[0].userPosition");
        });
    }

    /// <summary>With X mapped onto U, G53 U names U itself and reaches its machine position</summary>
    /// <remarks>On the emulation bench, with "M563 P1 X3" and "G10 P1 X5 U7" selected, "G53 G1 U30" makes move.axes[3].machinePosition 30</remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G53UWithXMappedOntoUReachesTheMachinePosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, MappedTool("3"));
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, "G53 G1 U30 F6000");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 3, 30.0), Is.EqualTo(30.0).Within(1e-3), "move.axes[3].machinePosition");
            Assert.That(await UserPositionAsync(bench, 3), Is.EqualTo(30.0f + MappedUOffset).Within(1e-3f), "move.axes[3].userPosition");
        });
    }

    /// <summary>
    /// With X driving X and U together, G53 X reaches the machine position on X, and U is off it by the difference of the
    /// offsets
    /// </summary>
    /// <remarks>
    /// As <see cref="G53XWithXMappedOntoUCancelsTheXOffset"/> (QUESTIONS.md 33); on the emulation bench, with "M563 P2
    /// X0:3" and "G10 P2 X5 U7" selected, "G53 G1 X20" makes move.axes[0].machinePosition 20 and
    /// move.axes[3].machinePosition 18
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G53XWithADuplicationToolCancelsTheXOffset()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, MappedTool("0:3"));
        await bench.Host.ExecuteCodeAsync("T0 P0");

        await MoveAsync(bench, "G53 G1 X20 F6000");

        double machineU = 20.0 + MappedXOffset - MappedUOffset;
        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 20.0), Is.EqualTo(20.0).Within(1e-3), "move.axes[0].machinePosition");
            Assert.That(await MachinePositionAsync(bench, 3, machineU), Is.EqualTo(machineU).Within(1e-3), "move.axes[3].machinePosition");
        });
    }
}
