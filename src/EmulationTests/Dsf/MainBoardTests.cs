using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetEmulation;
using DuetEmulation.Boards;
using DuetEmulation.Dsf;
using NUnit.Framework;

namespace EmulationTests.Dsf;

/// <summary>
/// An MB6HC running DuetCANMaster, driven by DuetControlServer over the emulated SBC SPI port, with no
/// expansion boards
/// </summary>
[TestFixture]
[Category("Emulation")]
[Category(nameof(Stack.Dsf))]
public class MainBoardTests
{
    private DsfBench _bench = null!;

    [OneTimeSetUp]
    public async Task StartAsync() =>
        _bench = (DsfBench)await Bench.StartAsync(Stack.Dsf, new Dictionary<int, BoardType>(), string.Empty, Runs.Directory(this));

    [OneTimeTearDown]
    public async Task StopAsync() => await _bench.DisposeAsync();

    [Test]
    public async Task M115ReportsTheFirmware()
    {
        CodeReply reply = await _bench.SendCodeAsync("M115");

        Assert.That(reply.Severity, Is.EqualTo(MessageType.Success), reply.ToString());
        Assert.That(reply.Text, Does.Contain("Duet 3 MB6HC"));
    }

    /// <summary>
    /// The SBC's model of the controller's step clock is trusted once it has its samples, which it needs
    /// to place an endstop's trigger time
    /// </summary>
    [Test]
    public async Task TheStepClockSynchronises()
    {
        await _bench.WaitUntilAsync(async () => (await _bench.SendCodeAsync("M122")).Text.Contains("Step clock: synchronised"),
                                    TimeSpan.FromSeconds(10), "the step clock to synchronise");
    }

    /// <summary>boards[0] is the MB6HC, and the firmware it takes is DuetCANMaster's</summary>
    /// <remarks>
    /// RepRapFirmware on an MB6HC reports its own image, <c>Duet3Firmware_MB6HC.bin</c>, as
    /// <c>boards[0].firmwareFileName</c>
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Config/Pins_Duet3_MB6HC.h#L13">IAP_FIRMWARE_FILE</see>).
    /// In DSF the MB6HC runs DuetCANMaster, so <c>boards[0]</c> names the image that updates it,
    /// <c>DuetCANMaster_MB6HC.bin</c> (rrf-differences.md section 1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task TheObjectModelHasTheMainBoard()
    {
        JsonNode? board = await _bench.GetObjectModelAsync("boards[0]");

        Assert.That(board?["shortName"]?.GetValue<string>(), Is.EqualTo("MB6HC"));
        Assert.That(board?["firmwareFileName"]?.GetValue<string>(), Is.EqualTo("DuetCANMaster_MB6HC.bin"));
    }
}
