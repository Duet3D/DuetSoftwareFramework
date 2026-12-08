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
    /// RepRapFirmware's <c>M954</c> turns the main board into an expansion board at the CAN address <c>A</c> gives
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes2.cpp#L4709-L4714">M954</see>).
    /// DSF is always the main board, so <c>M954</c> is not supported (rrf-differences.md section 1). The reply is a
    /// warning, as for every code DSF has no handler for (decision 15 in DECISIONS.md)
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
