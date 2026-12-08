using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using DuetControlServer.Heat;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes.Handlers;
using NUnit.Framework;
using static SystemTests.Scenarios.Codes.Tools.ToolSetup;

namespace SystemTests.Scenarios.Codes.Tools;

/// <summary>G10, a tool's offsets and a workplace's origin</summary>
[TestFixture]
[GCode("G10")]
public class G10Tests : BenchFixture
{
    /// <summary>What G10 answers when asked for a tool's temperatures, which only M568 sets</summary>
    private const string TemperaturesRefusal = "G10 does not set tool temperatures, use M568";

    /// <summary>G10 with axis letters sets the tool's offsets</summary>
    /// <remarks>
    /// GCodes::SetOrReportOffsets with code 10 (GCodes.cpp): each seen axis letter goes to
    /// Tool::SetOffset, reported in tools[].offsets
    /// </remarks>
    [Test]
    public async Task G10SetsToolOffsets()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, HeaterToolConfig);
        DcsTestHost host = bench.Host;

        await host.ExecuteCodeAsync("G10 P0 X5 Y-2");
        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => model.Tools[0]!.Offsets[0]), Is.EqualTo(5).Within(1e-6), "G10 X sets tools[0].offsets[0] (RRF Tool::SetOffset)");
            Assert.That(await host.ReadModelAsync(model => model.Tools[0]!.Offsets[1]), Is.EqualTo(-2).Within(1e-6), "G10 Y sets tools[0].offsets[1] (RRF Tool::SetOffset)");
        });

        string reply = (await host.ExecuteCodeAsync("G10 P0")).Trim();
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsSuccess("Tool 0: offsets"), "bare G10 P reports the offsets (RRF SetOrReportOffsets)");
            Assert.That(reply, Reply.IsSuccess("X5.000"), "the reported X offset matches the model (RRF SetOrReportOffsets)");
            Assert.That(reply, Reply.IsSuccess("Y-2.000"), "the reported Y offset matches the model (RRF SetOrReportOffsets)");
        });
    }

    /// <summary>G10 P with nothing to set reports the offsets of the visible axes</summary>
    /// <remarks>
    /// RepRapFirmware's report adds the tool's active and standby temperatures
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L4063-L4093">GCodes::SetOrReportOffsets</see>);
    /// the g10-tool-offsets-and-temperatures reference answers "Tool 0: offsets X-2.500 Y3.250 Z0.750, active/standby
    /// temperature(s) 180.0/140.0". DSF's G10 does not set tool temperatures, so it does not report them either; M568
    /// does both (rrf-differences.md section 5)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task G10ReportsTheOffsets()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, HeaterToolConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("G10 L1 P0 X-2.5 Y3.25 Z0.75"), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync("G10 P0"), Reply.IsSuccess("Tool 0: offsets X-2.500 Y3.250 Z0.750"));
    }

    /// <summary>Without P, G10 with an axis letter addresses the selected tool</summary>
    /// <remarks>
    /// GCodes2.cpp case 10 treats P, R, S or a visible axis letter as setting a tool, and SetOrReportOffsets takes the
    /// tool from GetSpecifiedOrCurrentTool. The wiki's G10 says the tool number defaults to the current tool for L1
    /// </remarks>
    [Test]
    public async Task G10WithoutPAddressesTheSelectedTool()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, HeaterToolConfig, "T0");

        Assert.That(await bench.Host.ExecuteCodeAsync("G10 X3"), Reply.IsEmpty);
        Assert.That(await bench.Host.ReadModelAsync(model => model.Tools[0]!.Offsets[0]), Is.EqualTo(3.0f));
    }

    /// <summary>Without P and with no tool selected, G10 with an axis letter has no tool to address</summary>
    /// <remarks>GCodes::GetSpecifiedOrCurrentTool throws "No tool number given and no current tool"</remarks>
    [Test]
    public async Task G10WithoutPOrASelectedToolIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, HeaterToolConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("G10 X3"), Reply.IsError("No tool number given and no current tool"));
        Assert.That(await bench.Host.ReadModelAsync(model => model.Tools[0]!.Offsets[0]), Is.Zero);
    }

    /// <summary>G10 with R or S is refused, offsets and all, and changes nothing</summary>
    /// <remarks>
    /// RepRapFirmware's G10 sets the tool's standby temperatures from R and its active ones from S, as M568 does
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L3993-L4024">GCodes::SetOrReportOffsets</see>).
    /// The G-code documentation names M568 as the replacement for this use of G10 and says it may be deprecated. DSF
    /// leaves tool temperatures to M568 alone, and refuses the whole G10 rather than set its offsets and skip its
    /// temperatures (rrf-differences.md section 5)
    /// </remarks>
    [TestCase("G10 P0 S200 R150")]
    [TestCase("G10 P0 S200")]
    [TestCase("G10 P0 R150")]
    [TestCase("G10 L1 P0 X2 S200")]
    [TestCase("G10 X2 S200")]
    [RrfDifference]
    public async Task G10WithTemperaturesIsRefused(string code)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, HeaterToolConfig, "T0");
        DcsTestHost host = bench.Host;
        (float, float, float) before = await host.ReadModelAsync(model => (model.Tools[0]!.Offsets[0], model.Tools[0]!.Active[0], model.Tools[0]!.Standby[0]));

        Assert.That(await host.ExecuteCodeAsync(code), Reply.IsError(TemperaturesRefusal));
        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => (model.Tools[0]!.Offsets[0], model.Tools[0]!.Active[0], model.Tools[0]!.Standby[0])), Is.EqualTo(before));
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }

    /// <summary>In a simulated job G10 L1 sets the tool's offsets</summary>
    /// <remarks>GCodes2.cpp case 10 sends L1 to SetOrReportOffsets even while simulating, and the offsets are set</remarks>
    [Test]
    public async Task SimulatedG10L1SetsOffsets()
    {
        await using Bench bench = await Bench.With(Machines.Xye, HeaterToolConfig)
                                             .WithSd(sd => sd.WriteGCode("sim.gcode", "G10 L1 P0 X2\n"))
                                             .StartAsync();
        DcsTestHost host = bench.Host;

        await host.ExecuteCodeAsync("M37 P\"0:/gcodes/sim.gcode\" F0");
        await host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.That(await host.ReadModelAsync(model => model.Tools[0]!.Offsets[0]), Is.EqualTo(2.0f));
    }

    /// <summary>G10 L1 is G10 without L: it sets the tool's offsets</summary>
    /// <remarks>
    /// GCodes2.cpp case 10 sends L1 to SetOrReportOffsets. Reference
    /// g10-tool-offsets-and-temperatures: "G10 L1 P0 X-2.5 Y3.25 Z0.75"
    /// </remarks>
    [Test]
    public async Task G10L1SetsToolOffsets()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, "M563 P0 D0");

        string reply = await bench.Host.ExecuteCodeAsync("G10 L1 P0 X-2.5 Y3.25 Z0.75");
        float[] offsets = await bench.Host.ReadModelAsync(model => model.Tools[0]!.Offsets.Take(3).ToArray());
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty, "G10 L1 replies with nothing");
            Assert.That(offsets, Is.EqualTo(new[] { -2.5f, 3.25f, 0.75f }).Within(1e-6f), "tools[0].offsets");
        });
    }

    /// <summary>Under G20 G10 P and G10 L1 take a linear axis' tool offset in inches and a rotary one in degrees</summary>
    /// <remarks>
    /// RepRapFirmware takes tool offsets in mm whatever G20 says
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L3974-L3985">GCodes::SetOrReportOffsets</see>),
    /// though its G10 L2 takes a workplace origin in inches under G20. DSF follows G10 L2 and a move: a linear axis'
    /// offset is in inches under G20 and a rotary axis' in degrees (rrf-differences.md section 5)
    /// </remarks>
    [TestCase("G10 P0 X1 A90")]
    [TestCase("G10 L1 P0 X1 A90")]
    [RrfDifference]
    public async Task G10ToolOffsetsFollowTheDistanceUnits(string code)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, $"M584 A{Expansion.Driver(Machines.DriverBoard, 4)}", "M563 P0 D0");

        await bench.Host.ExecuteCodeAsync("G20");
        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsEmpty);
        float[] offsets = await bench.Host.ReadModelAsync(model => model.Tools[0]!.Offsets.ToArray());
        Assert.Multiple(() =>
        {
            Assert.That(offsets[0], Is.EqualTo(25.4f).Within(1e-4f), "X is taken in inches and stored in mm");
            Assert.That(offsets[3], Is.EqualTo(90f).Within(1e-4f), "A is taken in degrees, unconverted");
        });
    }

    #region Workplace coordinates (L2 and L20)

    /// <summary>A workplace's origin, by axis, numbered from 1 as G10 L2 P numbers them</summary>
    private static Task<float[]> ReadWorkplaceAsync(DcsTestHost host, int workplace)
        => host.ReadModelAsync(model => model.Move.Axes.Select(axis => axis.WorkplaceOffsets[workplace - 1]).ToArray());

    /// <summary>G10 L2 sets a workplace's origin and replies with nothing</summary>
    /// <remarks>
    /// GCodes3.cpp GetSetWorkplaceCoordinates. Reference g10-set-workplace-offset: "G10 L2 P2 X10
    /// Y10 Z0" sets move.axes[*].workplaceOffsets[1]
    /// </remarks>
    [Test]
    public async Task G10L2SetsAWorkplaceOrigin()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        string reply = await bench.Host.ExecuteCodeAsync("G10 L2 P2 X10 Y10 Z-1.5");
        float[] origin = await ReadWorkplaceAsync(bench.Host, 2);
        float[] first = await ReadWorkplaceAsync(bench.Host, 1);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty, "G10 L2 replies with nothing");
            Assert.That(origin, Is.EqualTo(new[] { 10f, 10f, -1.5f }).Within(1e-6f), "move.axes[*].workplaceOffsets[1]");
            Assert.That(first, Is.EqualTo(new[] { 0f, 0f, 0f }), "workplace 1 is untouched");
        });
    }

    /// <summary>G10 L2 with no axis reports the workplace's origin</summary>
    /// <remarks>Reference g10-set-workplace-offset: "G10 L2 P2" answers "Origin of workplace 2: X10.00 Y10.00 Z0.00"</remarks>
    [Test]
    public async Task G10L2WithoutAxesReportsTheWorkplace()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);
        await bench.Host.ExecuteCodeAsync("G10 L2 P2 X10 Y10 Z0");

        Assert.That(await bench.Host.ExecuteCodeAsync("G10 L2 P2"), Reply.IsSuccess("Origin of workplace 2: X10.00 Y10.00 Z0.00"));
    }

    /// <summary>G10 L20 sets the origin so that the current position has the given coordinates in the workplace</summary>
    /// <remarks>
    /// GCodes3.cpp GetSetWorkplaceCoordinates with compute set: currentUserPosition minus the value.
    /// Reference g10-set-workplace-offset: after G92 X20 Y5 Z0, "G10 L20 P2 X0 Y0 Z0" makes
    /// workplace 2's origin X20 Y5 Z0
    /// </remarks>
    [Test]
    public async Task G10L20MakesTheCurrentPositionTheGivenCoordinates()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);
        await bench.Host.ExecuteCodeAsync("G92 X20 Y5 Z0");

        Assert.That(await bench.Host.ExecuteCodeAsync("G10 L20 P2 X0 Y0 Z0"), Reply.IsEmpty, "G10 L20 replies with nothing");
        Assert.That(await bench.Host.ExecuteCodeAsync("G10 L2 P2"), Reply.IsSuccess("Origin of workplace 2: X20.00 Y5.00 Z0.00"),
                    "the origin is where the machine is, less the coordinates given");
    }

    /// <summary>P0, or no P, is the current workplace, and changing its origin moves the reported position</summary>
    /// <remarks>
    /// GetSetWorkplaceCoordinates takes cs 0 as currentCoordinateSystem + 1. Reference
    /// g10-offset-extra-axes: setting workplace 1's origin moves move.axes[].userPosition the other way
    /// </remarks>
    [TestCase("G10 L2 X1.5")]
    [TestCase("G10 L2 P0 X1.5")]
    public async Task G10L2WithoutAWorkplaceAddressesTheCurrentOne(string code)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        await bench.Host.ExecuteCodeAsync(code);
        float origin = await bench.Host.ReadModelAsync(model => model.Move.Axes[0].WorkplaceOffsets[0]);
        float? userPosition = await bench.Host.ReadModelAsync(model => model.Move.Axes[0].UserPosition);
        Assert.Multiple(() =>
        {
            Assert.That(origin, Is.EqualTo(1.5f).Within(1e-6f), "move.axes[0].workplaceOffsets[0], the current workplace's");
            Assert.That(userPosition, Is.EqualTo(-1.5f).Within(1e-6f), "move.axes[0].userPosition is now measured from the new origin");
        });
    }

    /// <summary>A workplace beyond the ninth is refused, and nothing changes</summary>
    /// <remarks>GetSetWorkplaceCoordinates reads P with TryGetLimitedUIValue(..., NumCoordinateSystems + 1)</remarks>
    [Test]
    public async Task G10L2BeyondTheLastWorkplaceIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        string reply = await bench.Host.ExecuteCodeAsync("G10 L2 P10 X1");
        float[] current = await ReadWorkplaceAsync(bench.Host, 1);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(), "P10 names no workplace");
            Assert.That(current, Is.EqualTo(new[] { 0f, 0f, 0f }), "and the current workplace is not set in its place");
        });
    }

    /// <summary>An L G10 does not know is refused, and neither a workplace nor a tool changes</summary>
    /// <remarks>GCodes2.cpp case 10 refuses any L other than 1, 2 and 20</remarks>
    [Test]
    public async Task G10WithAnUnknownLIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, "M563 P0 D0");

        string reply = await bench.Host.ExecuteCodeAsync("G10 L3 P0 X1");
        float[] workplace = await ReadWorkplaceAsync(bench.Host, 1);
        float toolOffset = await bench.Host.ReadModelAsync(model => model.Tools[0]!.Offsets.FirstOrDefault());
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.InvalidEnumValue<GCodeHandler.G10Form>('L')), "L3 is no form of G10");
            Assert.That(workplace, Is.EqualTo(new[] { 0f, 0f, 0f }), "no workplace was set");
            Assert.That(toolOffset, Is.Zero, "nor tool 0's offset");
        });
    }

    /// <summary>Under G20 a linear origin is in inches and so is the report; a rotary one stays in degrees</summary>
    /// <remarks>
    /// RepRapFirmware converts every axis' origin from inches under G20, a rotary axis' too, so <c>A90</c> is stored as
    /// 2286 degrees, and divides every axis by 25.4 when reporting
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L194-L232">GCodes::GetSetWorkplaceCoordinates</see>).
    /// Its own moves take a rotary axis in degrees whatever G20 says
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2400-L2409">GCodes::DoStraightMove</see>);
    /// DSF treats a rotary axis' origin as a move treats its position (rrf-differences.md section 5)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task G10L2FollowsTheDistanceUnits()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, $"M584 A{Expansion.Driver(Machines.DriverBoard, 4)}");

        await bench.Host.ExecuteCodeAsync("G20");
        await bench.Host.ExecuteCodeAsync("G10 L2 P2 X1 A90");
        float[] origin = await ReadWorkplaceAsync(bench.Host, 2);
        string report = (await bench.Host.ExecuteCodeAsync("G10 L2 P2")).Trim();
        Assert.Multiple(() =>
        {
            Assert.That(origin[0], Is.EqualTo(25.4f).Within(1e-4f), "X is stored in mm");
            Assert.That(origin[3], Is.EqualTo(90f).Within(1e-4f), "A is stored in degrees, unconverted");
            Assert.That(report, Reply.IsSuccess("Origin of workplace 2: X1.00 Y0.00 Z0.00 A90.00"), "the report is in the units it was set in");
        });
    }

    /// <summary>Under G20 G10 L20 takes a linear coordinate in inches and a rotary one in degrees</summary>
    /// <remarks>
    /// RepRapFirmware converts every axis' coordinate from inches under G20, a rotary axis' too
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L194-L215">GCodes::GetSetWorkplaceCoordinates</see>),
    /// though its own moves take a rotary axis in degrees whatever G20 says
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2400-L2409">GCodes::DoStraightMove</see>).
    /// DSF treats a rotary axis' coordinate as a move treats its position (rrf-differences.md section 5)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task G10L20FollowsTheDistanceUnits()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, $"M584 A{Expansion.Driver(Machines.DriverBoard, 4)}");

        await bench.Host.ExecuteCodeAsync("G20");
        Assert.That(await bench.Host.ExecuteCodeAsync("G10 L20 P2 X1 A90"), Reply.IsEmpty);
        float[] origin = await ReadWorkplaceAsync(bench.Host, 2);
        Assert.Multiple(() =>
        {
            Assert.That(origin[0], Is.EqualTo(-25.4f).Within(1e-4f), "X is taken in inches and stored in mm");
            Assert.That(origin[3], Is.EqualTo(-90f).Within(1e-4f), "A is taken in degrees, unconverted");
        });
    }

    /// <summary>A hidden axis has no workplace origin to set: G10 L2 naming only it is a report</summary>
    /// <remarks>GetSetWorkplaceCoordinates loops over numVisibleAxes</remarks>
    [Test]
    public async Task G10L2IgnoresHiddenAxes()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, $"M584 U{Expansion.Driver(Machines.DriverBoard, 4)} P3");

        string reply = (await bench.Host.ExecuteCodeAsync("G10 L2 P2 U5")).Trim();
        float hidden = await bench.Host.ReadModelAsync(model => model.Move.Axes[3].WorkplaceOffsets[1]);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsSuccess("Origin of workplace 2: X0.00 Y0.00 Z0.00"), "nothing was set, so the visible axes are reported");
            Assert.That(hidden, Is.Zero, "move.axes[3].workplaceOffsets[1] is untouched");
        });
    }

    #endregion
}
