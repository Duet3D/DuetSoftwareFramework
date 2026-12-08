using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Motion;
using NUnit.Framework;
using static SystemTests.Scenarios.Codes.Probes.ProbeSetup;

namespace SystemTests.Scenarios.Codes.Probes;

/// <summary>M851, the probe trigger height</summary>
[TestFixture]
[GCode("M851")]
public class M851Tests : BenchFixture
{
    /// <summary>
    /// M851 is the Marlin alias: Z sets the trigger height of probe 0 negated, and the report prints
    /// the negated trigger height
    /// </summary>
    /// <remarks>
    /// RRF truth: GCodes2.cpp case 851 calls SetTriggerHeight(-Z) on probe 0, so M851 Z-0.8 leaves
    /// sensors.probes[0].triggerHeight at 0.8; without Z it reports
    /// "Z probe offset is -GetConfiguredTriggerHeight() mm"
    /// </remarks>
    [Category("KnownGap")]   // RRF hard sets offsets[2] regardless of whether a Z axis is configured
    [Test]
    public async Task M851SetsTriggerHeightNegated()
    {
        await using Bench bench = await StartBenchAsync(ProbeLine);

        string reply = await bench.Host.ExecuteCodeAsync("M851 Z-0.8");
        Assert.That(reply, Reply.IsEmpty, "M851 Z was accepted");

        Probe? probe = await bench.Host.ReadModelAsync(model => model.Sensors.Probes[0]);
        Assert.Multiple(() =>
        {
            Assert.That(probe!.TriggerHeight, Is.EqualTo(0.8f).Within(1e-4),
                        "M851 Z-0.8 sets sensors.probes[0].triggerHeight to 0.8 (RRF GCodes2.cpp case 851, SetTriggerHeight(-Z))");
            Assert.That(ProbeOffset(probe, 2), Is.EqualTo(-0.8f).Within(1e-4),
                        "M851 leaves sensors.probes[0].offsets[2] at the negated trigger height, one offset per visible axis (RRF ZProbe.cpp offsets array)");
        });

        string report = await bench.Host.ExecuteCodeAsync("M851");
        Assert.That(report, Reply.IsSuccess("Z probe offset is -0.80mm"),
                    "M851 reports the negated trigger height (RRF GCodes2.cpp case 851)");
    }

    /// <summary>M851 Z writes the offset of the axis lettered Z, wherever M584 put it, and leaves axis 2 alone</summary>
    /// <remarks>
    /// RepRapFirmware writes the probe's offset for axis 2
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes2.cpp#L4456-L4470">M851</see>,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/ZProbe.h#L76">ZProbe::SetTriggerHeight</see>),
    /// which there is always Z because X, Y and Z exist from start-up. DSF has no default axes, so Z may be at any
    /// index, as it is here after <c>M584</c> creates U first; DSF writes the offset of the axis lettered Z
    /// (rrf-differences.md section 5.1)
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    [RrfDifference]
    public async Task M851ZWritesTheOffsetOfTheAxisLetteredZ()
    {
        await using Bench bench = await Bench.StartAsync(
            $"M584 X{Expansion.Driver(Machines.DriverBoard, Machines.XDriver)} Y{Expansion.Driver(Machines.DriverBoard, Machines.YDriver)} U{Expansion.Driver(Machines.DriverBoard, 4)}",
            $"M584 Z{Expansion.Driver(Machines.DriverBoard, Machines.ZDriver)}",
            ProbeLine);

        Assert.That(await bench.Host.ExecuteCodeAsync("M851 Z-0.8"), Reply.IsEmpty);
        Probe probe = (await bench.Host.ReadModelAsync(model => model.Sensors.Probes[0]))!;
        Assert.Multiple(() =>
        {
            Assert.That(probe.TriggerHeight, Is.EqualTo(0.8f).Within(1e-4));
            Assert.That(ProbeOffset(probe, 3), Is.EqualTo(-0.8f).Within(1e-4), "Z is axis 3");
            Assert.That(ProbeOffset(probe, 2), Is.Zero, "U, axis 2, keeps its offset");
        });
    }
}
