using System.Threading.Tasks;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.CanBus;

/// <summary>M954, configuring the main board as an expansion board, which DSF does not support</summary>
[TestFixture]
[GCode("M954")]
public class M954Tests : BenchFixture
{
    /// <summary>
    /// M954 is declined as a warning and puts nothing on the bus
    /// </summary>
    /// <remarks>
    /// RRF GCodes2.cpp case 954 turns a main board into an expansion board; DSF always runs the main board (rrf-differences.md section 1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M954IsNotSupported()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync("M954 A121"), Reply.IsWarning(CodeErrors.NotSupported));
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }
}
