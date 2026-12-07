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
    /// RRF GCodes2.cpp case 670 configures IOBits, which DSF does not have (rrf-differences.md section 1)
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
