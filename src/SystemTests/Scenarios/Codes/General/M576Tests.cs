using System.Threading.Tasks;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.General;

/// <summary>M576, the SPI link to the SBC, which DSF does not support</summary>
[TestFixture]
[GCode("M576")]
public class M576Tests : BenchFixture
{
    /// <summary>
    /// M576 is declined as a warning and puts nothing on the bus
    /// </summary>
    /// <remarks>
    /// RRF GCodes2.cpp case 576 sets the parameters of its SPI link to DSF; there is no such link when DSF is the machine control (rrf-differences.md section 1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M576IsNotSupported()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync("M576 S10"), Reply.IsWarning(CodeErrors.NotSupported));
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }
}
