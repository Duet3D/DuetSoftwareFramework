using System.Threading.Tasks;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Motion;

/// <summary>M206, offsetting the axes</summary>
[TestFixture]
[GCode("M206")]
public class M206Tests : BenchFixture
{
    /// <summary>Under G20 M206 takes and reports a linear axis' offset in inches and a rotary one in degrees</summary>
    /// <remarks>
    /// M206 sets the origin of the workplace in use to the negated offset. RepRapFirmware converts every axis' offset from
    /// inches under G20, a rotary axis' too, and divides every axis by 25.4 when reporting
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L143-L179">GCodes::OffsetAxes</see>),
    /// though its moves take a rotary axis in degrees whatever G20 says
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2400-L2409">GCodes::DoStraightMove</see>).
    /// On the emulation bench "G20" then "M206 X1 A10" makes A's origin -254 degrees (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1366">RepRapFirmware#1366</see>).
    /// DSF takes a rotary axis' offset in degrees, as G92 and G10 L2 take its position and origin (DECISIONS.md 30)
    /// </remarks>
    [Test]
    [RrfDifference]
    [Category("KnownGap")]
    public async Task M206FollowsTheDistanceUnits()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, Machines.RotaryA);

        await bench.Host.ExecuteCodeAsync("G20");
        Assert.That(await bench.Host.ExecuteCodeAsync("M206 X1 A10"), Reply.IsEmpty);
        float x = await bench.Host.ReadAxisAsync('X', axis => axis.WorkplaceOffsets[0]);
        float a = await bench.Host.ReadAxisAsync('A', axis => axis.WorkplaceOffsets[0]);
        string report = await bench.Host.ExecuteCodeAsync("M206");

        Assert.Multiple(() =>
        {
            Assert.That(x, Is.EqualTo(-25.4f).Within(1e-4f), "X is taken in inches and stored in mm");
            Assert.That(a, Is.EqualTo(-10.0f).Within(1e-4f), "A is taken in degrees, unconverted");
            Assert.That(report, Reply.IsSuccess("Axis offsets: X1.00"), "X is reported in inches");
            Assert.That(report, Reply.IsSuccess("A10.00"), "A is reported in degrees");
        });
    }
}
