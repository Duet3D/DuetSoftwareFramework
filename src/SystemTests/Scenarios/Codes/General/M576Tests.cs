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
    /// RepRapFirmware's M576 sets the timing of its SPI link to the SBC, and is an error when running standalone
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes2.cpp#L3983-L3993">M576</see>).
    /// DSF talks to DuetCANMaster over a link M576 does not configure, so there is nothing for it to set; it is declined
    /// as a code with no handler is (rrf-differences.md section 1)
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
