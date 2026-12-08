using System.Collections.Generic;
using System.Globalization;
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
using static System.FormattableString;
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

    /// <summary>A monitor as the object model holds it, read under the lock</summary>
    private readonly record struct MonitorState(int Sensor, float? Limit, HeaterMonitorAction? Action, HeaterMonitorCondition Condition);

    /// <summary>Every monitor of a heater, as the object model holds them now</summary>
    private static Task<MonitorState[]> ReadMonitorsAsync(Bench bench, int heater)
        => bench.Host.ReadModelAsync(model => model.Heat.Heaters[heater]!.Monitors
                                                   .Select(monitor => new MonitorState(monitor.Sensor, monitor.Limit, monitor.Action, monitor.Condition))
                                                   .ToArray());

    /// <summary>A heater's max and min, as the object model holds them now</summary>
    private static Task<(float Max, float Min)> ReadLimitsAsync(Bench bench, int heater)
        => bench.Host.ReadModelAsync(model => (model.Heat.Heaters[heater]!.Max, model.Heat.Heaters[heater]!.Min));

    /// <summary>Heater 1 on its own sensor 1, the heater M143 configures when H is left out</summary>
    private static readonly string Heater1Config = $"""
        M308 S1 P"{Expansion.Temp(Machines.DriverBoard, 1)}" Y"thermistor"
        M950 H1 C"{Expansion.Out(Machines.DriverBoard, 1)}" T1
        """;

    /// <summary>M143 without H reports and configures heater 1</summary>
    /// <remarks>Heat::HandleM143: <c>(gb.Seen('H')) ? gb.GetLimitedUIValue('H', MaxHeaters) : 1</c>; the wiki documents the default</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task M143WithoutHConfiguresHeater1()
    {
        await using Bench bench = await Bench.StartAsync(Heater1Config);

        string report = await bench.Host.ExecuteCodeAsync("M143");
        string reply = await bench.Host.ExecuteCodeAsync("M143 S275");

        MonitorState[] monitors = await ReadMonitorsAsync(bench, 1);
        IReadOnlyList<(byte Board, CanMessageSetHeaterMonitors Message)> sent = bench.CanMaster.CanMessages<CanMessageSetHeaterMonitors>();
        Assert.Multiple(() =>
        {
            Assert.That(report, Reply.IsSuccess("Heater 1 monitor 0", "Heater 1 monitor 1", "Heater 1 monitor 2"), "M143 reports heater 1");
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(monitors[0], Is.EqualTo(new MonitorState(1, 275.0f, HeaterMonitorAction.GenerateFault, HeaterMonitorCondition.TooHigh)),
                        "heat.heaters[1].monitors[0]");
            Assert.That(sent.Select(s => s.Message.Heater), Is.EqualTo(new[] { 1 }), "heater 1's monitors are sent");
        });
    }

    /// <summary>M143 without H, when there is no heater 1, is refused naming heater 1</summary>
    /// <remarks>Heat::HandleM143: <c>Heater %u does not exist</c>. Regression: m143-report-limits, the bare M143</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task M143WithoutHAndNoHeater1IsRefused()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M143"), Reply.IsError("Heater 1"));
        Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
    }

    /// <summary>M143 for a heater that does not exist is refused, and nothing is sent</summary>
    /// <remarks>Heat::HandleM143: <c>Heater %u does not exist</c></remarks>
    [TestCase("M143 H5 S100")]
    [TestCase("M143 H5")]
    public async Task M143RefusesAHeaterThatDoesNotExist(string code)
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsError("Heater 5"));
        Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
    }

    /// <summary>A heater number outside 0 to MaxHeaters - 1 is refused, and nothing is sent</summary>
    /// <remarks>
    /// Heat::HandleM143 reads H with GetLimitedUIValue('H', MaxHeaters), which refuses H32 as too high and H-1 with
    /// "expected number after 'H'" (emulation bench); DSF refuses both as a heater it cannot find, which differs only in wording
    /// </remarks>
    [TestCase("M143 H32 S100")]
    [TestCase("M143 H-1 S100")]
    public async Task M143RefusesAHeaterNumberOutOfRange(string code)
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsError());
        Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
    }

    /// <summary>The parameters M143 leaves out take their defaults: monitor 0, the heater's sensor, a fault, too high</summary>
    /// <remarks>
    /// Heater::ConfigureMonitor: P defaults to 0, T to GetSensorNumber(), A to GenerateFault and C to TemperatureExceeded,
    /// each read again by every M143 that sets a monitor, so a value an earlier M143 gave is not kept
    /// </remarks>
    [Test]
    public async Task M143LeftOutParametersTakeTheirDefaults()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P0 T1 S150 A2 C1"), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 S160"), Reply.IsEmpty);

        MonitorState[] monitors = await ReadMonitorsAsync(bench, 0);
        CanMessageSetHeaterMonitors message = bench.CanMaster.LastCanMessage<CanMessageSetHeaterMonitors>().Message;
        Assert.Multiple(() =>
        {
            Assert.That(monitors[0], Is.EqualTo(new MonitorState(0, 160.0f, HeaterMonitorAction.GenerateFault, HeaterMonitorCondition.TooHigh)),
                        "heat.heaters[0].monitors[0] takes every default again");
            AssertMonitor(message.Monitors[0], 160.0f, 0, 0, 0, "monitors[0]");
        });
    }

    /// <summary>Every action A names is recorded and sent as RRF numbers it</summary>
    /// <remarks>HeaterMonitorAction: 0 GenerateFault, 1 PermanentSwitchOff, 2 TemporarySwitchOff, 3 ShutDown</remarks>
    [TestCase(0, HeaterMonitorAction.GenerateFault)]
    [TestCase(1, HeaterMonitorAction.PermanentSwitchOff)]
    [TestCase(2, HeaterMonitorAction.TemporarySwitchOff)]
    [TestCase(3, HeaterMonitorAction.ShutDown)]
    public async Task M143SetsEachAction(int value, HeaterMonitorAction action)
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync($"M143 H0 S150 A{value}"), Reply.IsEmpty);

        MonitorState[] monitors = await ReadMonitorsAsync(bench, 0);
        CanMessageSetHeaterMonitors message = bench.CanMaster.LastCanMessage<CanMessageSetHeaterMonitors>().Message;
        Assert.Multiple(() =>
        {
            Assert.That(monitors[0].Action, Is.EqualTo(action), "heat.heaters[0].monitors[0].action");
            Assert.That(message.Monitors[0].Action, Is.EqualTo(value), "monitors[0].action");
        });
    }

    /// <summary>Every condition C names is recorded and sent as RRF numbers it</summary>
    /// <remarks>HeaterMonitorTrigger: -1 Disabled, 0 TemperatureExceeded, 1 TemperatureTooLow</remarks>
    [TestCase(-1, HeaterMonitorCondition.Disabled)]
    [TestCase(0, HeaterMonitorCondition.TooHigh)]
    [TestCase(1, HeaterMonitorCondition.TooLow)]
    public async Task M143SetsEachCondition(int value, HeaterMonitorCondition condition)
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync($"M143 H0 S150 C{value}"), Reply.IsEmpty);

        MonitorState[] monitors = await ReadMonitorsAsync(bench, 0);
        CanMessageSetHeaterMonitors message = bench.CanMaster.LastCanMessage<CanMessageSetHeaterMonitors>().Message;
        Assert.Multiple(() =>
        {
            Assert.That(monitors[0].Condition, Is.EqualTo(condition), "heat.heaters[0].monitors[0].condition");
            Assert.That(message.Monitors[0].Trigger, Is.EqualTo(value), "monitors[0].trigger");
        });
    }

    /// <summary>
    /// A disabled monitor keeps its sensor, limit and action in the object model, which the next M143 without S reuses
    /// </summary>
    /// <remarks>
    /// RepRapFirmware keeps a disabled monitor's limit and action but reports both as null
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heater.cpp#L60-L66">heater object model</see>),
    /// and the next M143 without S takes that hidden limit
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heater.cpp#L533-L534">Heater::ConfigureMonitor</see>).
    /// DSF reports what it keeps, since the object model is the only place DSF keeps them and has to be able to
    /// recreate the heater (rrf-differences.md section 3)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task ADisabledMonitorKeepsItsSettingsInTheObjectModel()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P1 T1 S150 A2 C-1"), Reply.IsEmpty);

        MonitorState[] monitors = await ReadMonitorsAsync(bench, 0);
        Assert.That(monitors[1], Is.EqualTo(new MonitorState(1, 150.0f, HeaterMonitorAction.TemporarySwitchOff, HeaterMonitorCondition.Disabled)),
                    "heat.heaters[0].monitors[1]");
    }

    /// <summary>A monitor index past the last monitor is refused, and nothing changes or is sent</summary>
    /// <remarks>Heater::ConfigureMonitor reads P with TryGetLimitedUIValue('P', ..., MaxMonitorsPerHeater), before anything else</remarks>
    [TestCase("M143 H0 P3 S100")]
    [TestCase("M143 H0 P3")]
    [Category("KnownGap")]
    public async Task M143RefusesAMonitorIndexOutOfRange(string code)
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);
        MonitorState[] before = await ReadMonitorsAsync(bench, 0);

        string reply = await bench.Host.ExecuteCodeAsync(code);

        MonitorState[] after = await ReadMonitorsAsync(bench, 0);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.ParameterTooHigh('P')));
            Assert.That(after, Is.EqualTo(before), "heat.heaters[0].monitors is unchanged and has MaxMonitorsPerHeater entries");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }

    /// <summary>A sensor number past the last sensor is refused, and nothing changes or is sent</summary>
    /// <remarks>Heater::ConfigureMonitor reads T with TryGetLimitedUIValue('T', ..., MaxSensors)</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task M143RefusesASensorNumberOutOfRange()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);
        MonitorState[] before = await ReadMonitorsAsync(bench, 0);

        string reply = await bench.Host.ExecuteCodeAsync(Invariant($"M143 H0 T{CanLimits.MaxSensors} S100"));

        MonitorState[] after = await ReadMonitorsAsync(bench, 0);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.ParameterTooHigh('T')));
            Assert.That(after, Is.EqualTo(before), "heat.heaters[0].monitors is unchanged");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }

    /// <summary>A sensor number in range that names no sensor is accepted and sent, as RRF does not look the sensor up</summary>
    /// <remarks>Heater::ConfigureMonitor checks T only against MaxSensors; HeaterMonitor::Check reports the reading error later</remarks>
    [Test]
    public async Task M143AcceptsASensorThatDoesNotExist()
    {
        const int missing = 40;
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync(Invariant($"M143 H0 P2 T{missing} S100")), Reply.IsEmpty);

        MonitorState[] monitors = await ReadMonitorsAsync(bench, 0);
        CanMessageSetHeaterMonitors message = bench.CanMaster.LastCanMessage<CanMessageSetHeaterMonitors>().Message;
        Assert.Multiple(() =>
        {
            Assert.That(monitors[2].Sensor, Is.EqualTo(missing), "heat.heaters[0].monitors[2].sensor");
            Assert.That(message.Monitors[2].Sensor, Is.EqualTo(missing), "monitors[2].sensor");
        });
    }

    /// <summary>An action or condition outside the set is refused, and nothing changes or is sent</summary>
    /// <remarks>
    /// Heater::ConfigureMonitor reads A with GetLimitedUIValue below MaxHeaterMonitorAction + 1 and C with
    /// GetLimitedIValue from -1 to MaxHeaterMonitorTrigger; DSF refuses them with the enum readers' wording
    /// </remarks>
    [TestCase("A4", 'A')]
    [TestCase("C2", 'C')]
    [TestCase("C-2", 'C')]
    [Category("KnownGap")]
    public async Task M143RefusesAnActionOrConditionOutsideTheSet(string parameter, char letter)
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);
        MonitorState[] before = await ReadMonitorsAsync(bench, 0);

        string reply = await bench.Host.ExecuteCodeAsync($"M143 H0 S100 {parameter}");

        MonitorState[] after = await ReadMonitorsAsync(bench, 0);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(letter == 'A' ? CodeErrors.InvalidEnumValue<HeaterMonitorAction>('A')
                                                            : CodeErrors.InvalidEnumValue<HeaterMonitorCondition>('C')));
            Assert.That(after, Is.EqualTo(before), "heat.heaters[0].monitors is unchanged");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }

    /// <summary>A limit at or below -10C or at or above 2000C is refused, and nothing changes or is sent</summary>
    /// <remarks>Heater::ConfigureMonitor: <c>limit &lt;= BadLowTemperature || limit &gt;= BadErrorTemperature</c> is "Invalid temperature limit"</remarks>
    [TestCase("S-10")]
    [TestCase("S2000")]
    [Category("KnownGap")]
    public async Task M143RefusesALimitOutOfRange(string limit)
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);
        MonitorState[] before = await ReadMonitorsAsync(bench, 0);

        string reply = await bench.Host.ExecuteCodeAsync($"M143 H0 {limit}");

        MonitorState[] after = await ReadMonitorsAsync(bench, 0);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError("Invalid temperature limit"));
            Assert.That(after, Is.EqualTo(before), "heat.heaters[0].monitors is unchanged");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }

    /// <summary>A limit just inside -10C to 2000C is accepted</summary>
    /// <remarks>Heater::ConfigureMonitor refuses only the ends and beyond</remarks>
    [TestCase(-9.9f)]
    [TestCase(1999.9f)]
    public async Task M143AcceptsALimitJustInRange(float limit)
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync(Invariant($"M143 H0 S{limit}")), Reply.IsEmpty);
        AssertMonitor(bench.CanMaster.LastCanMessage<CanMessageSetHeaterMonitors>().Message.Monitors[0], limit, 0, 0, 0, "monitors[0]");
    }

    /// <summary>
    /// M143 with T, A or C but no S sets the monitor with the limit it already has, taking the defaults for the rest;
    /// C-1 is how a monitor is disabled
    /// </summary>
    /// <remarks>
    /// Heater::ConfigureMonitor: <c>limit = (seenLimit) ? gb.GetFValue() : monitors[index].GetTemperatureLimit()</c>, and
    /// the monitor is set if any of T, S, A or C is seen. Regression: m143-heater-temperature-limit, whose setup and teardown
    /// disable monitors with <c>M143 H3 P2 C-1</c>, after which monitors[2] has the heater's sensor and action 0
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task M143WithoutSSetsTheMonitorWithItsLimit()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);
        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P1 T1 S150 A2 C1"), Reply.IsEmpty);

        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P1 C-1"), Reply.IsEmpty);
        MonitorState[] disabled = await ReadMonitorsAsync(bench, 0);
        IReadOnlyList<(byte Board, CanMessageSetHeaterMonitors Message)> afterDisabling = bench.CanMaster.CanMessages<CanMessageSetHeaterMonitors>();

        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P1 T1"), Reply.IsEmpty);
        MonitorState[] enabled = await ReadMonitorsAsync(bench, 0);
        IReadOnlyList<(byte Board, CanMessageSetHeaterMonitors Message)> afterEnabling = bench.CanMaster.CanMessages<CanMessageSetHeaterMonitors>();

        Assert.Multiple(() =>
        {
            Assert.That(disabled[1], Is.EqualTo(new MonitorState(0, 150.0f, HeaterMonitorAction.GenerateFault, HeaterMonitorCondition.Disabled)),
                        "C-1 disables heat.heaters[0].monitors[1], which keeps its limit and takes the default sensor and action");
            Assert.That(afterDisabling, Has.Count.EqualTo(2), "the disabled monitor is sent");
            Assert.That(enabled[1], Is.EqualTo(new MonitorState(1, 150.0f, HeaterMonitorAction.GenerateFault, HeaterMonitorCondition.TooHigh)),
                        "T alone enables it again too high, with its limit");
            Assert.That(afterEnabling, Has.Count.EqualTo(3), "and is sent");
            if (afterEnabling.Count == 3)
            {
                AssertMonitor(afterDisabling[1].Message.Monitors[1], 150.0f, 0, 0, -1, "after C-1, monitors[1]");
                AssertMonitor(afterEnabling[2].Message.Monitors[1], 150.0f, 1, 0, 0, "after T1, monitors[1]");
            }
        });
    }

    /// <summary>The report lists every monitor of the heater, a value for each that is enabled, and sends nothing</summary>
    /// <remarks>
    /// Heater::ConfigureMonitor with no T, S, A or C calls HeaterMonitor::Report for each of MaxMonitorsPerHeater monitors,
    /// a line each. Regression: m143-report-limits, <c>M143 H3</c>
    /// </remarks>
    [Test]
    public async Task M143ReportsEveryMonitor()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig + "\nM143 H0 P1 T1 S250 A2 C0");

        string reply = await bench.Host.ExecuteCodeAsync("M143 H0");

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsSuccess("Heater 0 monitor 0", "Heater 0 monitor 1", "Heater 0 monitor 2", "sensor 1", "250.0"));
            Assert.That(Reply.Lines(Reply.Parse(reply).Content), Has.Length.EqualTo(CanLimits.MaxMonitorsPerHeater), "a line per monitor");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }

    /// <summary>M143 with P and nothing to set reports that monitor alone</summary>
    /// <remarks>Heater::ConfigureMonitor: <c>if (seenP) monitors[index].Report(...)</c></remarks>
    [Test]
    [Category("KnownGap")]
    public async Task M143WithPReportsThatMonitor()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig + "\nM143 H0 P1 T1 S250 A2 C0");

        string reply = await bench.Host.ExecuteCodeAsync("M143 H0 P1");

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsSuccess("Heater 0 monitor 1", "sensor 1", "250.0"));
            Assert.That(Reply.Lines(Reply.Parse(reply).Content), Has.Length.EqualTo(1), "one line");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }

    /// <summary>The report of a new heater lists its monitors, every one of them disabled</summary>
    /// <remarks>
    /// A heater with no function has no default monitor (Heater::SetFunction sets one). Regression: m143-report-limits,
    /// whose heater 3 reports "Heater 3 monitor 0 is disabled"
    /// </remarks>
    [Test]
    public async Task M143ReportsANewHeatersMonitorsAsDisabled()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        string reply = await bench.Host.ExecuteCodeAsync("M143 H0");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsSuccess("Heater 0 monitor 0", "Heater 0 monitor 1", "Heater 0 monitor 2"));
            Assert.That((await ReadMonitorsAsync(bench, 0)).Select(monitor => monitor.Condition), Is.All.EqualTo(HeaterMonitorCondition.Disabled));
        });
    }

    /// <summary>heat.heaters[].max is the highest enabled tooHigh limit and min the lowest enabled tooLow one</summary>
    /// <remarks>
    /// Heater::GetHighestTemperatureLimit and GetLowestTemperatureLimit, which give BadErrorTemperature and ABS_ZERO when no
    /// monitor of that kind is enabled
    /// </remarks>
    [Test]
    public async Task M143SetsTheHeatersMaxAndMin()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P0 S120"), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P1 T1 S150"), Reply.IsEmpty);
        (float Max, float Min) twoHigh = await ReadLimitsAsync(bench, 0);
        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P2 S5 C1"), Reply.IsEmpty);
        (float Max, float Min) withLow = await ReadLimitsAsync(bench, 0);
        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P1 T1 S150 C-1"), Reply.IsEmpty);
        (float Max, float Min) oneHigh = await ReadLimitsAsync(bench, 0);
        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P0 S120 C-1"), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P2 S5 C-1"), Reply.IsEmpty);
        (float Max, float Min) none = await ReadLimitsAsync(bench, 0);

        Assert.Multiple(() =>
        {
            Assert.That(twoHigh.Max, Is.EqualTo(150.0f), "max is the higher of two tooHigh limits");
            Assert.That(twoHigh.Min, Is.EqualTo(HeatManager.AbsoluteZero).Within(0.01), "min is ABS_ZERO with no tooLow monitor");
            Assert.That(withLow.Min, Is.EqualTo(5.0f), "min is the tooLow limit");
            Assert.That(oneHigh.Max, Is.EqualTo(120.0f), "a disabled monitor's limit is not counted");
            Assert.That(none.Max, Is.EqualTo(HeatManager.BadErrorTemperature), "max is BadErrorTemperature with no tooHigh monitor");
            Assert.That(none.Min, Is.EqualTo(HeatManager.AbsoluteZero).Within(0.01), "and min ABS_ZERO again");
        });
    }

    /// <summary>A setpoint above the highest tooHigh limit or below the lowest tooLow limit is refused, and one at the high limit accepted</summary>
    /// <remarks>Heater::SetTemperature: <c>if (t &gt; GetHighestTemperatureLimit())</c> throws "Temperature too high for heater %u", and below GetLowestTemperatureLimit() "Temperature too low"</remarks>
    [Test]
    public async Task M143LimitsTheHeatersSetpoint()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig + "\nM143 H0 S120\nM140 H0");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync("M140 S121"), Reply.IsError("Temperature too high for heater 0"));
            Assert.That(await bench.Host.ExecuteCodeAsync("M140 S120"), Reply.IsNotError, "the limit itself is allowed");
            Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 S300"), Reply.IsEmpty);
            Assert.That(await bench.Host.ExecuteCodeAsync("M140 S250"), Reply.IsNotError, "a higher limit allows a higher setpoint");
            Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P1 S50 C1"), Reply.IsEmpty);
            Assert.That(await bench.Host.ExecuteCodeAsync("M140 S49"), Reply.IsError("Temperature too low for heater 0"),
                        "a setpoint below the lowest tooLow limit is refused");
        });
    }

    /// <summary>The board's warning is passed on, and the monitor is recorded</summary>
    /// <remarks>RemoteHeater::UpdateHeaterMonitors returns the board's reply; Heater::ConfigureMonitor records success on any result that Succeeded()</remarks>
    [Test]
    public async Task M143PassesOnTheBoardsWarning()
    {
        const string warning = "Heater 0 monitor warning";
        await using Bench bench = await Bench.StartAsync(MonitorConfig);
        bench.CanMaster.ReportWith<CanMessageSetHeaterMonitors>(warning, CodeResult.Warning);

        string reply = await bench.Host.ExecuteCodeAsync("M143 H0 S120");

        MonitorState[] monitors = await ReadMonitorsAsync(bench, 0);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsWarning(warning));
            Assert.That(monitors[0].Limit, Is.EqualTo(120.0f), "heat.heaters[0].monitors[0] is recorded");
        });
    }

    /// <summary>A monitor its board refuses is not recorded, and the heater's max is left as it was</summary>
    /// <remarks>
    /// RepRapFirmware changes the monitor before it sends it to the heater's board, and keeps the change whatever the
    /// board answers
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heater.cpp#L541-L551">Heater::ConfigureMonitor</see>),
    /// so after a refusal heat.heaters[].monitors, max and min show a monitor the board does not have. DSF records
    /// only what the board took, as it does for M570 (rrf-differences.md section 6.1)
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    [RrfDifference]
    public async Task ARefusedMonitorIsNotRecorded()
    {
        const string refusal = "Unknown heater 0";
        await using Bench bench = await Bench.StartAsync(MonitorConfig);
        bench.CanMaster.ReportWith<CanMessageSetHeaterMonitors>(refusal, CodeResult.Error);
        MonitorState[] before = await ReadMonitorsAsync(bench, 0);
        (float Max, float Min) limitsBefore = await ReadLimitsAsync(bench, 0);

        string reply = await bench.Host.ExecuteCodeAsync("M143 H0 S120");

        MonitorState[] after = await ReadMonitorsAsync(bench, 0);
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError(refusal), "the board's refusal is the result");
            Assert.That(after, Is.EqualTo(before), "heat.heaters[0].monitors keeps what the board still has");
            Assert.That(await ReadLimitsAsync(bench, 0), Is.EqualTo(limitsBefore), "and max and min");
        });
    }

    /// <summary>A monitor its board does not answer for is not recorded</summary>
    /// <remarks>
    /// RepRapFirmware changes the monitor before it sends it to the heater's board, and keeps the change when the
    /// board does not answer
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heater.cpp#L541-L551">Heater::ConfigureMonitor</see>),
    /// so heat.heaters[].monitors shows a monitor the board may not have. DSF records only what the board is known to
    /// have, as it does for M570 (rrf-differences.md section 6.1)
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    [RrfDifference]
    public async Task AMonitorTheBoardDoesNotAnswerForIsNotRecorded()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);
        bench.CanMaster.NeverAnswer<CanMessageSetHeaterMonitors>();
        MonitorState[] before = await ReadMonitorsAsync(bench, 0);

        string reply = await bench.Host.ExecuteCodeAsync("M143 H0 S120");

        MonitorState[] after = await ReadMonitorsAsync(bench, 0);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.CanResponseTimeout(Machines.DriverBoard)));
            Assert.That(after, Is.EqualTo(before), "heat.heaters[0].monitors keeps what the board still has");
        });
    }

    /// <summary>A heater whose M143 its board refused still gets its function's default monitor</summary>
    /// <remarks>Heater::ConfigureMonitor sets monitorsSetByUser only when UpdateHeaterMonitors succeeds, and Heater::SetFunction tests it</remarks>
    [Test]
    public async Task ARefusedM143LeavesTheDefaultMonitorToTheHeatersFunction()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);
        bench.CanMaster.ReportWith<CanMessageSetHeaterMonitors>("Unknown heater 0", CodeResult.Error);
        await bench.Host.ExecuteCodeAsync("M143 H0 S120");

        Assert.That(await bench.Host.ExecuteCodeAsync("M140 H0"), Reply.IsNotError);

        MonitorState[] monitors = await ReadMonitorsAsync(bench, 0);
        Assert.That(monitors[0], Is.EqualTo(new MonitorState(0, HeatManager.DefaultBedTemperatureLimit, HeaterMonitorAction.GenerateFault,
                                                             HeaterMonitorCondition.TooHigh)),
                    "M140 gives heat.heaters[0].monitors[0] the bed default");
    }

    /// <summary>
    /// A heater that M950 replaces starts again with its monitors disabled and unset by the user: the next M143 sends only
    /// what it sets, and the heater's function gives it its default monitor
    /// </summary>
    /// <remarks>Heat::ConfigureHeater deletes the old heater and creates a new RemoteHeater, whose monitors and monitorsSetByUser start afresh</remarks>
    [Test]
    public async Task AReplacedHeaterStartsWithItsMonitorsUnset()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig + "\nM143 H0 S120\nM143 H0 P1 T1 S150 A2 C1");

        Assert.That(await bench.Host.ExecuteCodeAsync($"M950 H0 C\"{Expansion.Out(Machines.DriverBoard, 0)}\" T0"), Reply.IsEmpty);
        Assert.That(bench.CanMaster.CanMessages<CanMessageSetHeaterMonitors>(), Is.Empty, "M950 sends no monitors");
        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P2 S90"), Reply.IsEmpty);
        CanMessageSetHeaterMonitors message = bench.CanMaster.LastCanMessage<CanMessageSetHeaterMonitors>().Message;

        await bench.Host.ExecuteCodeAsync($"M950 H0 C\"{Expansion.Out(Machines.DriverBoard, 0)}\" T0");
        Assert.That(await bench.Host.ExecuteCodeAsync("M140 H0"), Reply.IsNotError);
        MonitorState[] monitors = await ReadMonitorsAsync(bench, 0);

        Assert.Multiple(() =>
        {
            AssertUnusedMonitor(message.Monitors[0], "monitors[0]");
            AssertUnusedMonitor(message.Monitors[1], "monitors[1]");
            AssertMonitor(message.Monitors[2], 90.0f, 0, 0, 0, "monitors[2]");
            Assert.That(monitors[0].Limit, Is.EqualTo(HeatManager.DefaultBedTemperatureLimit),
                        "M140 gives the replaced heater's monitors[0] the bed default, an M143 on the old heater notwithstanding");
        });
    }

    /// <summary>M143 on a heater that M950 has deleted is refused, and nothing is sent</summary>
    /// <remarks>Heat::ConfigureHeater with C"nil" deletes the heater; Heat::HandleM143 then finds none</remarks>
    [Test]
    public async Task M143OnADeletedHeaterIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig + "\nM143 H0 S120\nM950 H0 C\"nil\"");

        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 S100"), Reply.IsError("Heater 0"));
        Assert.That(bench.CanMaster.CanMessages<CanMessageSetHeaterMonitors>(), Is.Empty);
    }

    /// <summary>
    /// The object model holds every field of every monitor M143 sends, so that a board that reconnects can be given them
    /// again from the object model alone
    /// </summary>
    /// <remarks>AGENTS.md: the object model must hold enough to recreate the configuration of an expansion board</remarks>
    [Test]
    public async Task TheObjectModelHoldsEveryMonitorSent()
    {
        await using Bench bench = await Bench.StartAsync(MonitorConfig);
        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 S120 A1"), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P1 T1 S5 A3 C1"), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync("M143 H0 P2 T1 S150 A2 C-1"), Reply.IsEmpty);

        MonitorState[] monitors = await ReadMonitorsAsync(bench, 0);
        CanMessageSetHeaterMonitors message = bench.CanMaster.LastCanMessage<CanMessageSetHeaterMonitors>().Message;
        Assert.Multiple(() =>
        {
            Assert.That(monitors, Has.Length.EqualTo(message.NumMonitors), "a monitor in the object model for each sent");
            for (int index = 0; index < monitors.Length && index < message.NumMonitors; index++)
            {
                AssertMonitor(message.Monitors[index], monitors[index].Limit ?? float.NaN, monitors[index].Sensor,
                              (int)monitors[index].Action!, (int)monitors[index].Condition, $"monitors[{index}] against the object model");
            }
        });
    }
}
