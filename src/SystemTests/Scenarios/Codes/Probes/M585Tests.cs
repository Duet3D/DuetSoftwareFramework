using System;
using System.Linq;
using System.Threading.Tasks;
using DuetControlServer.Motion.Native;
using NUnit.Framework;
using static SystemTests.Scenarios.Codes.Probes.ProbeSetup;

namespace SystemTests.Scenarios.Codes.Probes;

/// <summary>M585, probing a tool's offset</summary>
[TestFixture]
[GCode("M585")]
public class M585Tests : BenchFixture
{
    /// <summary>How far into the probing move the probe triggers, in mm or degrees</summary>
    private const float TriggerDistance = 10.0f;

    /// <summary>Run an M585 whose probe triggers <see cref="TriggerDistance"/> into its probing move</summary>
    /// <returns>The probing move as it was scheduled, and the code's reply</returns>
    private static async Task<(ScheduledMove Probing, string Reply)> ProbeToolAsync(Bench bench, string code)
    {
        Task<string> reply = bench.Host.ExecuteCodeAsync(code);
        ScheduledMove? FindProbing() => bench.CanMaster.ScheduledMoves().FirstOrDefault(move => move.Has(ScheduleMoveFlags.CheckEndstops));

        await bench.CanMaster.WaitUntilAsync(() => reply.IsCompleted || FindProbing() != null, 20_000, $"{code} to probe");
        ScheduledMove probing = FindProbing() ?? throw new AssertionException($"{code} did not probe and answered: {await reply}");
        await TriggerProbeAtAsync(bench, probing, TriggerDistance);
        return (probing, await reply);
    }

    /// <summary>Under G20 M585 takes a linear axis' offset, its R distance and its feed rate in inches</summary>
    /// <remarks>
    /// The tool's offset becomes the axis parameter less the distance probed. RepRapFirmware takes a linear axis' parameter
    /// in mm and its feed rate in mm/min under G20, because it tests for the wrong kind of axis
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes6.cpp#L746-L750">GCodes::ProbeTool</see>):
    /// on the emulation bench "G21", "M585 X25.4 F1524 P0" makes the offset 15.4 at 25.4 mm/s, and "G20", "M585 X1 F60 P0"
    /// makes it -9 at 1 mm/s (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1367">RepRapFirmware#1367</see>).
    /// DSF takes them in inches, as a move takes them
    /// </remarks>
    [Test]
    [RrfDifference]
    [Category("KnownGap")]
    public async Task M585TakesALinearAxisInInchesUnderG20()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, Machines.OneTool, ProbeLine);
        await bench.Host.ExecuteCodeAsync("G92 X0");
        await bench.Host.ExecuteCodeAsync("G20");

        (ScheduledMove probing, string reply) = await ProbeToolAsync(bench, "M585 X1 F60 P0 R2");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(probing.DriverFor(Machines.DriverBoard, Machines.XDriver)?.Steps, Is.EqualTo((int)MathF.Round(2 * 25.4f * Machines.XyStepsPerMm)), "R2 probes up to 2 inches");
            Assert.That(MoveCapture.MmPerSecond(probing.Header.TopSpeed), Is.EqualTo(25.4f).Within(1e-3f), "F60 is 60 inches per minute");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Tools[0]!.Offsets[0]), Is.EqualTo(25.4f - TriggerDistance).Within(0.02f), "tools[0].offsets[0] is in mm");
        });
    }

    /// <summary>Under G20 M585 takes a rotary axis' offset and R distance in degrees and its feed rate in degrees per minute</summary>
    /// <remarks>
    /// RepRapFirmware converts a rotary axis' parameter and feed rate from inches under G20, because it tests for the wrong
    /// kind of axis (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes6.cpp#L746-L750">GCodes::ProbeTool</see>),
    /// and the R distance whatever the axis
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes6.cpp#L774">GCodes6.cpp#L774</see>):
    /// on the emulation bench "M585 A1 F600 P0" makes the offset 15.4 at 254 degrees per second, and R2 probes up to 50.8
    /// degrees (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1367">RepRapFirmware#1367</see>).
    /// DSF takes them in degrees, as a move takes them
    /// </remarks>
    [Test]
    [RrfDifference]
    [Category("KnownGap")]
    public async Task M585TakesARotaryAxisInDegreesUnderG20()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, Machines.RotaryA, Machines.OneTool, ProbeLine);
        int aAxis = await bench.Host.ReadModelAsync(model => model.Move.Axes.ToList().FindIndex(axis => axis.Letter == 'A'));
        await bench.Host.ExecuteCodeAsync("G92 A0");
        await bench.Host.ExecuteCodeAsync("G20");

        (ScheduledMove probing, string reply) = await ProbeToolAsync(bench, "M585 A1 F600 P0 R20");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(probing.DriverFor(Machines.DriverBoard, Machines.ADriver)?.Steps, Is.EqualTo((int)(20 * Machines.AStepsPerDegree)), "R20 probes up to 20 degrees");
            Assert.That(MoveCapture.MmPerSecond(probing.Header.TopSpeed), Is.EqualTo(600.0f / 60.0f).Within(1e-3f), "F600 is 600 degrees per minute");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Tools[0]!.Offsets[aAxis]), Is.EqualTo(1.0f - TriggerDistance).Within(0.1f), "the tool's A offset is in degrees");
        });
    }
}
