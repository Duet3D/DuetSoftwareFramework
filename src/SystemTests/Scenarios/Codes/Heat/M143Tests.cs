using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Heat;
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using static SystemTests.Scenarios.Codes.Heat.HeatSetup;

namespace SystemTests.Scenarios.Codes.Heat;

/// <summary>M143, the heater monitors</summary>
[TestFixture]
[GCode("M143")]
public class M143Tests : BenchFixture
{
    /// <summary>
    /// M143 configures heater monitors: a bare S sets monitor 0 as a tooHigh fault limit that
    /// heat.heaters[].max reports, and P/T/A/C/S fill another monitor whose tooLow limit
    /// heat.heaters[].min reports
    /// </summary>
    /// <remarks>
    /// RRF truth: Heat::HandleM143 and Heater::ConfigureMonitor (Heater.cpp): defaults are
    /// monitor 0, the heater's own sensor, action GenerateFault (0) and trigger
    /// TemperatureExceeded. The monitor fields are Heater::objectModelTable's monitors[] entries
    /// (action as integer, condition via HeaterMonitor::GetTriggerName), and max/min are
    /// GetHighestTemperatureLimit and GetLowestTemperatureLimit over the monitors
    /// </remarks>
    [Test]
    public async Task M143ConfiguresHeaterMonitors()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig);

        await bench.Host.ExecuteCodeAsync("M143 H0 S110");
        await bench.Host.ExecuteCodeAsync("M143 H0 P1 T0 A2 C1 S5");

        Heater bed = ReadHeater(bench.Host, 0)!;
        HeaterMonitor? monitor0 = bed.Monitors.Count > 0 ? bed.Monitors[0] : null;
        HeaterMonitor? monitor1 = bed.Monitors.Count > 1 ? bed.Monitors[1] : null;
        Assert.Multiple(async () =>
        {
            Assert.That(monitor0?.Limit, Is.EqualTo(110.0f).Within(0.01),
                        "M143 S sets heat.heaters[0].monitors[0].limit (RRF Heater.cpp ConfigureMonitor)");
            Assert.That(monitor0?.Condition, Is.EqualTo(HeaterMonitorCondition.TooHigh),
                        "M143 defaults to the TemperatureExceeded trigger (RRF HeaterMonitor.cpp GetTriggerName)");
            Assert.That(monitor0?.Action, Is.EqualTo(HeaterMonitorAction.GenerateFault),
                        "M143 defaults to the GenerateFault action (RRF Heater.cpp ConfigureMonitor)");
            Assert.That(monitor0?.Sensor, Is.EqualTo(0),
                        "M143 defaults to the heater's own sensor (RRF Heater.cpp ConfigureMonitor)");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[0]!.Max), Is.EqualTo(110).Within(0.01),
                        "heat.heaters[0].max reports the tooHigh monitor limit (RRF Heater.cpp GetHighestTemperatureLimit)");
            Assert.That(monitor1?.Limit, Is.EqualTo(5.0f).Within(0.01),
                        "M143 P1 S sets heat.heaters[0].monitors[1].limit (RRF Heater.cpp ConfigureMonitor)");
            Assert.That(monitor1?.Condition, Is.EqualTo(HeaterMonitorCondition.TooLow),
                        "M143 C1 selects the TemperatureTooLow trigger (RRF HeaterMonitor.cpp GetTriggerName)");
            Assert.That(monitor1?.Action, Is.EqualTo(HeaterMonitorAction.TemporarySwitchOff),
                        "M143 A2 selects the TemporarySwitchOff action (RRF Heater.cpp ConfigureMonitor)");
            Assert.That(monitor1?.Sensor, Is.EqualTo(0),
                        "M143 T names the sensor the monitor watches (RRF Heater.cpp ConfigureMonitor)");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[0]!.Min), Is.EqualTo(5).Within(0.01),
                        "heat.heaters[0].min reports the tooLow monitor limit (RRF Heater.cpp GetLowestTemperatureLimit)");
        });
    }

    /// <summary>Heater 0 on its own sensor 0, with sensor 1 beside it for a monitor to watch; no function, so no default monitor</summary>
    private static readonly string MonitorConfig = $"""
        M308 S0 P"{Expansion.Temp(Machines.DriverBoard, 0)}" Y"thermistor"
        M308 S1 P"{Expansion.Temp(Machines.DriverBoard, 1)}" Y"thermistor"
        M950 H0 C"{Expansion.Out(Machines.DriverBoard, 0)}" T0
        """;

    /// <summary>Check one entry of a <see cref="CanMessageSetHeaterMonitors"/> against its wire values</summary>
    private static void AssertMonitor(CanHeaterMonitor monitor, float limit, int sensor, int action, int trigger, string which)
    {
        Assert.That(monitor.Limit, Is.EqualTo(limit).Within(0.01), $"{which}.limit");
        Assert.That(monitor.Sensor, Is.EqualTo(sensor), $"{which}.sensor");
        Assert.That(monitor.Action, Is.EqualTo(action), $"{which}.action");
        Assert.That(monitor.Trigger, Is.EqualTo(trigger), $"{which}.trigger");
    }

    /// <summary>Check an entry of a <see cref="CanMessageSetHeaterMonitors"/> that no M143 has set</summary>
    /// <remarks>
    /// RRF's HeaterMonitor constructor sets only the sensor (-1) and the trigger (Disabled, -1), which are what make
    /// the board's HeaterMonitor::Check skip it
    /// </remarks>
    private static void AssertUnusedMonitor(CanHeaterMonitor monitor, string which)
    {
        Assert.That(monitor.Sensor, Is.EqualTo(-1), $"{which}.sensor");
        Assert.That(monitor.Trigger, Is.EqualTo(-1), $"{which}.trigger");
    }

    /// <summary>
    /// M143 sends the board every monitor the heater has, with numMonitors saying how many, so that the board applies them
    /// </summary>
    /// <remarks>
    /// RRF RemoteHeater::UpdateHeaterMonitors sends numMonitors = MaxMonitorsPerHeater and that many entries, in a
    /// whole CanMessageSetHeaterMonitors; Duet3Expansion's Heater::SetHeaterMonitors applies only the first numMonitors.
    /// Regression: m143-heater-temperature-limit
    /// </remarks>
    [Test]
    public async Task M143SendsEveryMonitorToTheBoard()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 S120"), Reply.IsEmpty);

        IReadOnlyList<(byte Board, CanMessageSetHeaterMonitors Message)> sent = bench.CanMaster.CanMessages<CanMessageSetHeaterMonitors>();
        Assert.That(sent, Has.Count.EqualTo(1), "one SetHeaterMonitors per M143");
        (byte board, CanMessageSetHeaterMonitors message) = sent[0];
        Assert.Multiple(() =>
        {
            Assert.That(board, Is.EqualTo(Machines.DriverBoard), "the monitors go to the board carrying the heater");
            Assert.That(message.Heater, Is.EqualTo(0), "heater");
            Assert.That(message.NumMonitors, Is.EqualTo(CanLimits.MaxMonitorsPerHeater), "numMonitors");
            AssertMonitor(message.Monitors[0], 120.0f, 0, 0, 0, "monitors[0]");
            AssertUnusedMonitor(message.Monitors[1], "monitors[1]");
            AssertUnusedMonitor(message.Monitors[2], "monitors[2]");
            Assert.That(bench.CanMaster.CanPayloads<CanMessageSetHeaterMonitors>().Single().Payload,
                        Has.Length.EqualTo(Unsafe.SizeOf<CanMessageSetHeaterMonitors>()),
                        "RRF sends the whole message, not GetActualDatalength's share of it");
        });
    }

    /// <summary>Each M143 sends the monitors set before it along with the one it sets</summary>
    /// <remarks>RRF RemoteHeater::UpdateHeaterMonitors. Regression: m143-heater-temperature-limit</remarks>
    [Test]
    public async Task M143SendsTheMonitorsSetBefore()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P0 S290 A0 C0"), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P1 S250 A2 C0"), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P2 T1 S150 A1 C1"), Reply.IsEmpty);

        IReadOnlyList<(byte Board, CanMessageSetHeaterMonitors Message)> sent = bench.CanMaster.CanMessages<CanMessageSetHeaterMonitors>();
        Assert.That(sent, Has.Count.EqualTo(3), "one SetHeaterMonitors per M143");
        Assert.Multiple(() =>
        {
            Assert.That(sent.Select(s => s.Message.NumMonitors), Is.All.EqualTo(CanLimits.MaxMonitorsPerHeater), "numMonitors");

            AssertMonitor(sent[1].Message.Monitors[0], 290.0f, 0, 0, 0, "second M143, monitors[0]");
            AssertMonitor(sent[1].Message.Monitors[1], 250.0f, 0, 2, 0, "second M143, monitors[1]");
            AssertUnusedMonitor(sent[1].Message.Monitors[2], "second M143, monitors[2]");

            AssertMonitor(sent[2].Message.Monitors[0], 290.0f, 0, 0, 0, "third M143, monitors[0]");
            AssertMonitor(sent[2].Message.Monitors[1], 250.0f, 0, 2, 0, "third M143, monitors[1]");
            AssertMonitor(sent[2].Message.Monitors[2], 150.0f, 1, 1, 1, "third M143, monitors[2]");
        });
    }

    /// <summary>A monitor set past an unused one still reaches the board, with the unused one before it</summary>
    /// <remarks>RRF RemoteHeater::UpdateHeaterMonitors sends every entry, set or not</remarks>
    [Test]
    public async Task M143SendsUnusedMonitorsBeforeTheOneItSets()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P2 T1 S5 A2 C1"), Reply.IsEmpty);

        CanMessageSetHeaterMonitors message = bench.CanMaster.LastCanMessage<CanMessageSetHeaterMonitors>().Message;
        Assert.Multiple(() =>
        {
            Assert.That(message.NumMonitors, Is.EqualTo(CanLimits.MaxMonitorsPerHeater), "numMonitors");
            AssertUnusedMonitor(message.Monitors[0], "monitors[0]");
            AssertUnusedMonitor(message.Monitors[1], "monitors[1]");
            AssertMonitor(message.Monitors[2], 5.0f, 1, 2, 1, "monitors[2]");
        });
    }

    /// <summary>
    /// The default over-temperature monitor a bed heater gets goes to the board with the first M143 that sets another monitor
    /// </summary>
    /// <remarks>
    /// RRF Heater::SetFunction sets monitor 0 to DefaultBedTemperatureLimit without sending it; the next
    /// RemoteHeater::UpdateHeaterMonitors carries it
    /// </remarks>
    [Test]
    public async Task M143SendsTheDefaultMonitor()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P1 S5 A2 C1"), Reply.IsEmpty);

        CanMessageSetHeaterMonitors message = bench.CanMaster.LastCanMessage<CanMessageSetHeaterMonitors>().Message;
        Assert.Multiple(() =>
        {
            Assert.That(message.NumMonitors, Is.EqualTo(CanLimits.MaxMonitorsPerHeater), "numMonitors");
            AssertMonitor(message.Monitors[0], HeatManager.DefaultBedTemperatureLimit, 0, 0, 0, "monitors[0]");
            AssertMonitor(message.Monitors[1], 5.0f, 0, 2, 1, "monitors[1]");
            AssertUnusedMonitor(message.Monitors[2], "monitors[2]");
        });
    }

    /// <summary>C-1 disables a monitor on the board, keeping its limit and sensor</summary>
    /// <remarks>RRF Heater::ConfigureMonitor and HeaterMonitorTrigger::Disabled. Regression: m143-heater-temperature-limit teardown</remarks>
    [Test]
    public async Task M143DisablesAMonitorOnTheBoard()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P1 T1 S150 A2 C0"), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P1 T1 S150 A2 C-1"), Reply.IsEmpty);

        CanMessageSetHeaterMonitors message = bench.CanMaster.LastCanMessage<CanMessageSetHeaterMonitors>().Message;
        Assert.Multiple(() =>
        {
            Assert.That(message.NumMonitors, Is.EqualTo(CanLimits.MaxMonitorsPerHeater), "numMonitors");
            AssertMonitor(message.Monitors[1], 150.0f, 1, 2, -1, "monitors[1]");
        });
    }
}
