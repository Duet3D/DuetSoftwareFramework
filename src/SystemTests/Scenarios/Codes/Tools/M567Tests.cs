using System;
using System.Linq;
using System.Globalization;
using System.Threading.Tasks;
using DuetControlServer.Heat;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetAPI.ObjectModel;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Tools;

/// <summary>M567, a tool's mix ratio</summary>
[TestFixture]
[GCode("M567")]
public class M567Tests : BenchFixture
{
    /// <summary>The second extruder's driver on <see cref="Machines.DriverBoard"/></summary>
    private const byte SecondExtruderDriver = Machines.EDriver + 1;

    /// <summary>Two extruders on <see cref="Machines.DriverBoard"/>, and tool 0 mixing them</summary>
    private static readonly string MixConfig = $"""
        M569 P{Expansion.Driver(Machines.DriverBoard, Machines.EDriver)} S1
        M569 P{Expansion.Driver(Machines.DriverBoard, SecondExtruderDriver)} S1
        M584 E{Expansion.Driver(Machines.DriverBoard, Machines.EDriver)}:{Expansion.Driver(Machines.DriverBoard, SecondExtruderDriver)}
        M563 P0 S"Mixer" D0:1
        """;

    /// <summary>The ratios are kept as given: they need not add up to 1</summary>
    /// <remarks>
    /// RRF Tool::DefineMix copies them; the wiki's M567: "The ratios don't have to add up to 1.0". Regression:
    /// m567-set-mix-ratio
    /// </remarks>
    [Test]
    public async Task M567KeepsTheRatiosAsGiven()
    {
        await using Bench bench = await Bench.StartAsync(MixConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M567 P0 E1:1"), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Tools[0]!.Mix.ToArray()), Is.EqualTo(new[] { 1.0f, 1.0f }), "tools[0].mix");
            Assert.That(await bench.Host.ExecuteCodeAsync("M567 P0"), Reply.IsSuccess("Tool 0 mix ratios: 1.000:1.000"));
        });
    }

    /// <summary>Fewer ratios than the tool has drives change nothing and say why</summary>
    /// <remarks>
    /// RRF GCodes2.cpp case 567 replies "Setting mix ratios - wrong number of E drives" and leaves the mix, as the wiki
    /// says; it answers at success severity where every other wrong count is an error, which DSF makes an error too
    /// (rrf-differences.md)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M567WithTooFewRatiosChangesNothing()
    {
        await using Bench bench = await Bench.StartAsync(MixConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M567 P0 E0.5"), Reply.IsError("Setting mix ratios - wrong number of E drives"));
        Assert.That(await bench.Host.ReadModelAsync(model => model.Tools[0]!.Mix.ToArray()), Is.EqualTo(new[] { 1.0f, 0.0f }));
    }

    /// <summary>A negative ratio is refused and changes nothing</summary>
    /// <remarks>RRF Tool::DefineMix takes a negative ratio; refusing it is a deviation (rrf-differences.md)</remarks>
    [Test]
    [RrfDifference]
    public async Task M567WithANegativeRatioIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(MixConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M567 P0 E0.5:-0.5"), Reply.IsError(CodeErrors.ParameterTooLow('E')));
        Assert.That(await bench.Host.ReadModelAsync(model => model.Tools[0]!.Mix.ToArray()), Is.EqualTo(new[] { 1.0f, 0.0f }));
    }

    /// <summary>An extruder-only move of a tool whose ratios are all zero moves no drive and is not an error</summary>
    /// <remarks>RRF LoadExtrusionAndFeedrateFromGCode skips each drive whose ratio is zero, leaving nothing to move</remarks>
    [Test]
    public async Task AnExtruderOnlyMoveWithAZeroMixMovesNothing()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, MixConfig, "T0");

        Assert.That(await bench.Host.ExecuteCodeAsync("M567 P0 E0:0"), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync("M83"), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync("G1 E10 F300"), Reply.IsNotError);
        Assert.That(await bench.Host.ExecuteCodeAsync("M400"), Reply.IsEmpty);
        Assert.That(bench.CanMaster.ScheduledMoves(), Is.Empty);
    }

    /// <summary>M567 sets the tool's mix ratios and the bare form reports them</summary>
    /// <remarks>
    /// The M567 case in GCodes2.cpp: E values go to Tool::DefineMix (Tool.cpp), reported in
    /// tools[].mix; the report format is "Tool %d mix ratios: %.3f:%.3f"
    /// </remarks>
    [Test]
    public async Task M567SetsAndReportsMixRatio()
    {
        await using Bench bench = await Bench.StartAsync(MixConfig);
        DcsTestHost host = bench.Host;

        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => model.Tools[0]!.Mix[0]), Is.EqualTo(1).Within(1e-6), "the initial mix is 1:0 (RRF Tool::Create)");
            Assert.That(await host.ReadModelAsync(model => model.Tools[0]!.Mix[1]), Is.EqualTo(0).Within(1e-6), "the initial mix is 1:0 (RRF Tool::Create)");
        });

        await host.ExecuteCodeAsync("M567 P0 E0.6:0.4");
        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => model.Tools[0]!.Mix[0]), Is.EqualTo(0.6).Within(1e-6), "M567 E sets tools[0].mix[0] (RRF Tool::DefineMix)");
            Assert.That(await host.ReadModelAsync(model => model.Tools[0]!.Mix[1]), Is.EqualTo(0.4).Within(1e-6), "M567 E sets tools[0].mix[1] (RRF Tool::DefineMix)");
        });

        string reply = (await host.ExecuteCodeAsync("M567 P0")).Trim();
        Assert.That(reply, Reply.IsSuccess("Tool 0 mix ratios: 0.600:0.400"), "bare M567 reports the mix (RRF GCodes2.cpp M567 case)");
    }
}
