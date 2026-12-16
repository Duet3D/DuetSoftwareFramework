using System.Threading.Tasks;
using NUnit.Framework;
using static SystemTests.Scenarios.Codes.Probes.ProbeSetup;

namespace SystemTests.Scenarios.Codes.Probes;

/// <summary>G38.2 to G38.5, the straight probe</summary>
[TestFixture]
[GCode("G38")]
public class G38Tests : BenchFixture
{
    /// <summary>Under G20 a straight probe takes a rotary axis' target in degrees, as a move takes it</summary>
    /// <remarks>
    /// RepRapFirmware converts every axis' target from inches under G20
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes6.cpp#L629">GCodes::StraightProbe</see>),
    /// though its moves take a rotary axis in degrees whatever G20 says
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2400-L2409">GCodes::DoStraightMove</see>).
    /// On the emulation bench, with A at 2 and the probe never triggering, "G20" then "G38.3 A3" turns A to 76.2 degrees
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1366">RepRapFirmware#1366</see>). DSF takes the target in degrees (DECISIONS.md 30)
    /// </remarks>
    [Test]
    [RrfDifference]
    [Category("KnownGap")]
    public async Task G38TakesARotaryAxisInDegreesUnderG20()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, Machines.RotaryA, ProbeLine);

        await bench.Host.ExecuteCodeAsync("G92 A2");
        await bench.Host.ExecuteCodeAsync("G20");
        string reply = await bench.Host.ExecuteCodeAsync("G38.3 A3");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ADriver), Is.EqualTo((int)Machines.AStepsPerDegree), "A turns from 2 to 3 degrees");
            Assert.That(await bench.Host.ReadAxisAsync('A', axis => axis.UserPosition), Is.EqualTo(3.0f).Within(1e-3f), "A's userPosition");
        });
    }
}
