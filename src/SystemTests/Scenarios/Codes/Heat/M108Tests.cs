using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Heat;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Heat;

/// <summary>
/// M108, ending temperature waits, asserted against RepRapFirmware's GCodes2.cpp case 108,
/// GCodes::CancelWaitForTemperatures and GCodeBuffer::IsWaitingForTemperatures, and against the regression suite's
/// m108-cancel-heating-wait reference
/// </summary>
[TestFixture]
[GCode("M108")]
public class M108Tests : BenchFixture
{
    /// <summary>Long enough for a wait to have polled its heaters more than once</summary>
    private static readonly System.TimeSpan Settle = System.TimeSpan.FromMilliseconds(500);

    /// <summary>Tool 0 with heater 3, heater 4 as the bed and heater 5 as the chamber, all on board 1</summary>
    private static readonly string HeaterConfig = $"""
        M308 S3 P"{Expansion.Temp(Machines.DriverBoard, 0)}" Y"thermistor" T100000 B4138
        M308 S4 P"{Expansion.Temp(Machines.DriverBoard, 1)}" Y"thermistor" T100000 B4138
        M308 S5 P"{Expansion.Temp(Machines.DriverBoard, 2)}" Y"thermistor" T100000 B4138
        M950 H3 C"{Expansion.Out(Machines.DriverBoard, 0)}" T3
        M950 H4 C"{Expansion.Out(Machines.DriverBoard, 1)}" T4
        M950 H5 C"{Expansion.Out(Machines.DriverBoard, 2)}" T5
        M563 P0 S"tool-zero" H3
        M140 H4
        M141 H5
        """;

    /// <summary>Start with every heater off at 25C, then run the setup code, which may switch heaters on</summary>
    private static async Task<(Bench Bench, HeatManager Heat)> StartAsync(string setup = "")
    {
        Bench bench = await Bench.StartAsync(HeaterConfig);
        foreach (int heater in new[] { 3, 4, 5 })
        {
            await bench.ReportHeaterAsync(heater, HeaterMode.Off, 25.0f);
        }
        if (setup.Length > 0)
        {
            await bench.Host.ExecuteCodeAsync(setup);
        }
        bench.CanMaster.ClearCapture();
        return (bench, bench.Host.Services.GetRequiredService<HeatManager>());
    }

    /// <summary>
    /// M108 ends a wait, which completes successfully with no reply, and leaves the heater on at its target. M108 is
    /// sent from the same channel as the wait, which it reaches because it is prioritised
    /// </summary>
    /// <remarks>
    /// RepRapFirmware's USB, serial, HTTP and Telnet inputs also look for M108 as it arrives and end the wait then
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodeInput.cpp#L331-L351">NetworkGCodeInput::Put</see>)
    /// </remarks>
    [TestCase("T0", "M109 S60", 3)]
    [TestCase("M140 S60", "M116", 4)]
    [TestCase("", "M190 S60", 4)]
    [TestCase("", "M191 S60", 5)]
    public async Task EndsWait(string setup, string code, int heaterNumber)
    {
        (Bench bench, HeatManager heat) = await StartAsync(setup);
        await using Bench _ = bench;

        Task<string> waiting = bench.Host.ExecuteCodeAsync(code);
        await bench.CanMaster.WaitUntilAsync(() => heat.IsWaitingForTemperatures, what: $"{code} waiting");
        bench.CanMaster.ClearCapture();

        Assert.That(await bench.Host.ExecuteCodeAsync("M108"), Reply.IsEmpty, "M108 replies nothing");
        Assert.That(await waiting.WaitAsync(System.TimeSpan.FromSeconds(5)), Reply.IsEmpty, $"{code} completes successfully");

        Heater heater = await bench.Host.ReadModelAsync(model => model.Heat.Heaters[heaterNumber]!);
        Assert.Multiple(() =>
        {
            Assert.That(heat.IsWaitingForTemperatures, Is.False, "nothing is waiting");
            Assert.That(bench.CanMaster.CanMessages<CanMessageSetHeaterTemperatureV1>(), Is.Empty, "M108 sends nothing");
            Assert.That(heater.State, Is.EqualTo(HeaterState.Active), "the heater stays on");
            Assert.That(heater.Active, Is.EqualTo(60.0f), "at its target");
        });
    }

    /// <summary>One M108 ends the waits of every channel</summary>
    /// <remarks>
    /// RepRapFirmware also ends the wait of every input that is waiting
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L1288-L1298">GCodes::CancelWaitForTemperatures</see>)
    /// </remarks>
    [Test]
    public async Task EndsWaitsOnEveryChannel()
    {
        (Bench bench, HeatManager heat) = await StartAsync("M141 S60");
        await using Bench _ = bench;

        Task<string> bedWait = bench.Host.ExecuteCodeAsync("M190 S60", CodeChannel.HTTP);
        Task<string> allWait = bench.Host.ExecuteCodeAsync("M116", CodeChannel.Daemon);
        await bench.CanMaster.WaitUntilAsync(() => heat.IsWaitingForTemperatures, what: "the waits starting");
        await Task.Delay(Settle);
        Assert.That(bedWait.IsCompleted || allWait.IsCompleted, Is.False, "both channels are waiting");

        Assert.That(await bench.Host.ExecuteCodeAsync("M108", CodeChannel.USB), Reply.IsEmpty, "M108 replies nothing");
        Assert.Multiple(async () =>
        {
            Assert.That(await bedWait.WaitAsync(System.TimeSpan.FromSeconds(5)), Reply.IsEmpty, "M190 completes successfully");
            Assert.That(await allWait.WaitAsync(System.TimeSpan.FromSeconds(5)), Reply.IsEmpty, "M116 completes successfully");
        });
    }

    /// <summary>M108 with nothing waiting does nothing, and does not end a wait that starts after it</summary>
    /// <remarks>
    /// RRF truth: CancelWaitForTemperatures only flags a GCodeBuffer for which IsWaitingForTemperatures is true.
    /// Regression: m108-cancel-heating-wait
    /// </remarks>
    [Test]
    public async Task NothingWaiting()
    {
        (Bench bench, HeatManager heat) = await StartAsync();
        await using Bench _ = bench;

        Assert.That(await bench.Host.ExecuteCodeAsync("M108"), Reply.IsEmpty, "M108 replies nothing");
        Assert.That(bench.CanMaster.CanMessages<CanMessageSetHeaterTemperatureV1>(), Is.Empty, "M108 sends nothing");

        Task<string> waiting = bench.Host.ExecuteCodeAsync("M190 S60");
        await bench.CanMaster.WaitUntilAsync(() => heat.IsWaitingForTemperatures, what: "M190 waiting");
        await Task.Delay(Settle);
        Assert.That(waiting.IsCompleted, Is.False, "the earlier M108 does not end the wait");

        await bench.ReportHeaterAsync(4, HeaterMode.Stable, 60.0f);
        Assert.That(await waiting.WaitAsync(System.TimeSpan.FromSeconds(5)), Reply.IsEmpty, "the heater reaching its target ends it");
    }
}
