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

    /// <summary>
    /// A straight probe that names an axis the tool maps X onto is refused, saying which letter to use: nothing moves and
    /// no axis' position changes
    /// </summary>
    /// <remarks>
    /// RRF takes the axis' target from X
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes6.cpp#L688">GCodes::StraightProbe</see> names no axis to ToolOffsetTransform
    /// explicitly). On the emulation bench, with X mapped onto U and U at 50, "G38.3 U80" does not move and replies with
    /// nothing. DSF refuses it, as it does a G1 (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1386">RepRapFirmware#1386</see>, DECISIONS.md 29)
    /// </remarks>
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    [RrfDifference]
    [Category("KnownGap")]
    public async Task G38RefusesAnAxisTheToolMapsALetterOnto(int fraction)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, ProbeLine, "G92 X50 Y10 Z30 U40", Machines.ToolMapping("X3"));
        string[] before = await bench.Host.AxisStatesAsync();

        string reply = await bench.Host.ExecuteCodeAsync($"G38.{fraction} U30");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.AxisIsMapped('U', 'X', tool: 0)));
            Assert.That(bench.CanMaster.ScheduledMoves(), Is.Empty, "nothing moves");
            Assert.That(await bench.Host.AxisStatesAsync(), Is.EqualTo(before), "no axis changes");
        });
    }
}
