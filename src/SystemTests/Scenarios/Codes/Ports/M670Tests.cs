using System.Threading.Tasks;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Ports;

/// <summary>M670, IOBits, which DSF does not support</summary>
[TestFixture]
[GCode("M670")]
public class M670Tests : BenchFixture
{
    /// <summary>
    /// M670 is declined as a warning and puts nothing on the bus
    /// </summary>
    /// <remarks>
    /// RepRapFirmware's <c>M670</c> sets up IOBits, which drives main board outputs in step with moves, and refuses an
    /// output on an expansion board
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Platform/PortControl.cpp#L35-L62">PortControl::Configure</see>).
    /// In DSF every output is on an expansion board, so there is nothing IOBits could drive and <c>M670</c> is not
    /// supported (rrf-differences.md section 1). The reply is a warning, as for every code DSF has no handler for
    /// (decision 15 in DECISIONS.md)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M670IsNotSupported()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync("M670 T5 P\"io1.out\""), Reply.IsWarning(CodeErrors.NotSupported));
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }
}
