using System;
using System.Globalization;
using System.Linq;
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

/// <summary>M105, the temperature report</summary>
[TestFixture]
[GCode("M105")]
public class M105Tests : BenchFixture
{
    /// <summary>One decimal place, invariant culture, the format RRF reports temperatures in</summary>
    private static string OneDecimal(float value) => value.ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>Sensor and heater <paramref name="number"/> on the driver board's input and output of that number, with no function</summary>
    private static string SpareHeater(int number) => $"""
        M308 S{number} P"{Expansion.Temp(Machines.DriverBoard, number)}" Y"thermistor"
        M950 H{number} C"{Expansion.Out(Machines.DriverBoard, number)}" T{number}
        """;

    /// <summary>Report each heater from the driver board, and wait until every reading has reached the model</summary>
    private static async Task ReportHeatersAsync(Bench bench, params (int Heater, HeaterMode Mode, float Current)[] reports)
    {
        foreach ((int heater, HeaterMode mode, float current) in reports)
        {
            bench.CanMaster.InjectHeatersStatus(srcAddress: Machines.DriverBoard, heaterNumber: heater, mode, currentTemperature: current);
        }
        await bench.CanMaster.WaitUntilAsync(
            () => reports.All(report => ReadHeater(bench.Host, report.Heater) is Heater heater && Math.Abs(heater.Current - report.Current) < 0.1f),
            what: "the heater reports reaching the model");
    }

    /// <summary>
    /// M105 reports every tool and the bed in the Marlin-compatible format, and the numbers are
    /// the model's current and target temperatures
    /// </summary>
    /// <remarks>
    /// RRF truth: GCodes::GenerateTemperatureReport and ReportToolTemperatures (GCodes.cpp,
    /// GCodes5.cpp): each tool as "Tn:current /target", the bed as "B:current /target", one
    /// decimal place. The target is the active temperature for an active heater and 0.0 for one
    /// that is off (Heat.cpp GetTargetTemperature)
    /// </remarks>
    [Test]
    public async Task M105ReportsTemperaturesConsistentWithModel()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig);
        await bench.Host.ExecuteCodeAsync("M140 S60");

        bench.CanMaster.InjectHeatersStatus(srcAddress: Machines.DriverBoard, heaterNumber: 0, HeaterMode.Heating, currentTemperature: 28.5f);
        bench.CanMaster.InjectHeatersStatus(srcAddress: Machines.DriverBoard, heaterNumber: 1, HeaterMode.Off, currentTemperature: 25.0f);
        await bench.CanMaster.WaitUntilAsync(
            () => ReadHeater(bench.Host, 0) is { Current: > 28.0f and < 29.0f }
                  && ReadHeater(bench.Host, 1) is { Current: > 24.0f and < 26.0f },
            what: "both heater reports reaching the model");

        Heater bed = ReadHeater(bench.Host, 0)!;
        Heater toolHeater = ReadHeater(bench.Host, 1)!;
        string reply = await bench.Host.ExecuteCodeAsync("M105");

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsSuccess($"T0:{OneDecimal(toolHeater.Current)} /0.0"),
                        "M105 reports the tool heater's current and a 0.0 target while it is off (RRF GCodes5.cpp ReportToolTemperatures, Heat.cpp GetTargetTemperature)");
            Assert.That(reply, Reply.IsSuccess($"B:{OneDecimal(bed.Current)} /{OneDecimal(bed.Active)}"),
                        "M105 reports the bed's current and active temperatures (RRF GCodes.cpp GenerateTemperatureReport)");
        });
    }

    /// <summary>
    /// Each tool is listed by number, then the bed and chamber slots, each with the current and target
    /// temperature of its heater, and nothing else
    /// </summary>
    /// <remarks>
    /// GCodes::GenerateTemperatureReport: the tools in order, then <c>B:</c> for bed slot 0 and
    /// <c>C:</c> for chamber slot 0, with no heater listed on its own. The regression reference
    /// m105-report-temperatures records <c>T0:2000.0 /40.0</c> for a machine with one tool and no bed
    /// (its 2000 is the fault reading of a missing sensor, which is why it is known_bad)
    /// </remarks>
    [Test]
    public async Task M105ReportsEveryToolThenTheBedAndTheChamber()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig);
        await bench.Host.ExecuteCodeAsync("M140 S60");

        bench.CanMaster.InjectHeatersStatus(srcAddress: Machines.DriverBoard, heaterNumber: 0, HeaterMode.Heating, currentTemperature: 28.5f);
        bench.CanMaster.InjectHeatersStatus(srcAddress: Machines.DriverBoard, heaterNumber: 1, HeaterMode.Off, currentTemperature: 25.0f);
        bench.CanMaster.InjectHeatersStatus(srcAddress: Machines.DriverBoard, heaterNumber: 2, HeaterMode.Off, currentTemperature: 30.0f);
        await bench.CanMaster.WaitUntilAsync(
            () => ReadHeater(bench.Host, 0) is { Current: > 28.0f and < 29.0f }
                  && ReadHeater(bench.Host, 1) is { Current: > 24.0f and < 26.0f }
                  && ReadHeater(bench.Host, 2) is { Current: > 29.0f and < 31.0f },
            what: "the heater reports reaching the model");

        Assert.That(await bench.Host.ExecuteCodeAsync("M105"), Reply.IsSuccess("T0:25.0 /0.0 B:28.5 /60.0 C:30.0 /0.0"));
    }

    /// <summary>The current tool comes first, as <c>T:</c> with no number, and again under its number</summary>
    /// <remarks>
    /// GCodes::GenerateTemperatureReport calls ReportToolTemperatures for the current tool without its
    /// number before it lists every tool, which is what a Marlin host reads as the hot end
    /// </remarks>
    [Test]
    public async Task M105ReportsTheCurrentToolFirst()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig + "\nT0");
        await bench.Host.ExecuteCodeAsync("M104 S200");

        bench.CanMaster.InjectHeatersStatus(srcAddress: Machines.DriverBoard, heaterNumber: 1, HeaterMode.Heating, currentTemperature: 25.0f);
        await bench.CanMaster.WaitUntilAsync(() => ReadHeater(bench.Host, 1) is { Current: > 24.0f and < 26.0f, State: HeaterState.Active },
                                             what: "the tool heater's report reaching the model");

        Assert.That(await bench.Host.ExecuteCodeAsync("M105"), Reply.IsSuccess("T:25.0 /200.0 T0:25.0 /200.0 B:"));
    }

    /// <summary>
    /// A tool with several heaters lists each of them after its one <c>Tn:</c>, separated by spaces, and a
    /// tool with no heaters is left out
    /// </summary>
    /// <remarks>
    /// GCodes::ReportToolTemperatures: nothing for a tool whose HeaterCount is 0, otherwise <c>Tn</c> and then
    /// <c>:current /target</c> for the first heater and <c> current /target</c> for each one after it
    /// </remarks>
    [Test]
    public async Task M105ListsEveryHeaterOfEveryToolThatHasHeaters()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig, SpareHeater(3), SpareHeater(4), """
            M563 P1 S"no heaters"
            M563 P2 H3:4
            M568 P2 S200:210 A2
            """);

        await ReportHeatersAsync(bench, (0, HeaterMode.Off, 28.5f), (1, HeaterMode.Off, 25.0f), (2, HeaterMode.Off, 30.0f),
                                 (3, HeaterMode.Heating, 40.0f), (4, HeaterMode.Heating, 50.0f));

        Assert.That(await bench.Host.ExecuteCodeAsync("M105"),
                    Reply.IsSuccess("T0:25.0 /0.0 T2:40.0 /200.0 50.0 /210.0 B:28.5 /0.0 C:30.0 /0.0"));
    }

    /// <summary>Bed and chamber slots after the first are listed as <c>Bn:</c> and <c>Cn:</c></summary>
    /// <remarks>
    /// GCodes::GenerateTemperatureReport: <c>B:</c> and <c>C:</c> for slot 0, <c> B%u:</c> and <c> C%u:</c> for
    /// each slot after it, each with the slot's first heater
    /// </remarks>
    [Test]
    public async Task M105ListsTheLaterBedAndChamberSlotsByNumber()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig, SpareHeater(3), SpareHeater(4), "M140 P1 H3\nM141 P1 H4");

        await ReportHeatersAsync(bench, (0, HeaterMode.Off, 28.5f), (1, HeaterMode.Off, 25.0f), (2, HeaterMode.Off, 30.0f),
                                 (3, HeaterMode.Off, 40.0f), (4, HeaterMode.Off, 50.0f));

        Assert.That(await bench.Host.ExecuteCodeAsync("M105"),
                    Reply.IsSuccess("T0:25.0 /0.0 B:28.5 /0.0 B1:40.0 /0.0 C:30.0 /0.0 C1:50.0 /0.0"));
    }

    /// <summary>The bed and chamber lists stop at the first empty slot, so a slot after an empty one is not reported</summary>
    /// <remarks>
    /// GCodes::GenerateTemperatureReport loops while <c>heat.GetBedHeater(hn) >= 0</c> (and the same for the
    /// chamber), so with slot 0 empty the loop ends before slot 1
    /// </remarks>
    [Test]
    public async Task M105StopsAtTheFirstEmptyBedOrChamberSlot()
    {
        await using Bench bench = await Bench.StartAsync(SpareHeater(3), SpareHeater(4), "M140 P1 H3\nM141 P1 H4");

        await ReportHeatersAsync(bench, (3, HeaterMode.Off, 40.0f), (4, HeaterMode.Off, 50.0f));

        Assert.That(await bench.Host.ExecuteCodeAsync("M105"), Reply.IsEmpty);
    }

    /// <summary>A heater in standby reports its standby temperature as the target</summary>
    /// <remarks>Heat::GetTargetTemperature returns GetStandbyTemperature for a heater whose status is standby</remarks>
    [Test]
    public async Task M105ReportsTheStandbyTemperatureOfAHeaterInStandby()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig, "M568 P0 S200 R150 A1");

        await ReportHeatersAsync(bench, (1, HeaterMode.Heating, 25.0f));
        await bench.Host.WaitForModelAsync(model => model.Heat.Heaters[1]!.State, HeaterState.Standby, "heat.heaters[1].state");

        Assert.That(await bench.Host.ExecuteCodeAsync("M105"), Reply.IsSuccess("T0:25.0 /150.0"));
    }

    /// <summary>A heater that is faulted, offline or tuning reports a target of 0.0, whatever it was set to</summary>
    /// <remarks>
    /// Heat::GetTargetTemperature returns 0 for any status but active and standby, and Heater::GetStatus maps
    /// the board's fault, offline and tuning modes to those statuses
    /// </remarks>
    [TestCase(HeaterMode.Fault, HeaterState.Fault)]
    [TestCase(HeaterMode.Offline, HeaterState.Offline)]
    [TestCase(HeaterMode.Tuning0Settling, HeaterState.Tuning)]
    public async Task M105ReportsNoTargetForAHeaterThatIsNotHeating(HeaterMode mode, HeaterState state)
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig, "M140 S60");

        await ReportHeatersAsync(bench, (0, HeaterMode.Heating, 28.5f));
        await ReportHeatersAsync(bench, (0, mode, 30.0f));
        await bench.Host.WaitForModelAsync(model => model.Heat.Heaters[0]!.State, state, "heat.heaters[0].state");

        Assert.That(await bench.Host.ExecuteCodeAsync("M105"), Reply.IsSuccess("B:30.0 /0.0"));
    }

    /// <summary>A tool whose heater has been deleted reports absolute zero and no target for it</summary>
    /// <remarks>
    /// Heat::GetHeaterTemperature returns ABS_ZERO for a heater that does not exist, which <c>%.1f</c> prints as
    /// -273.1, and Heat::GetStatus says off, so the target is 0. Heat::ConfigureHeater deletes the heater with
    /// <c>C"nil"</c> whatever tool uses it
    /// </remarks>
    [Test]
    public async Task M105ReportsAbsoluteZeroForAToolHeaterThatWasDeleted()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig, "M568 P0 S200 A2");
        await ReportHeatersAsync(bench, (1, HeaterMode.Heating, 25.0f));
        Assert.That(await bench.Host.ExecuteCodeAsync("M105"), Reply.IsSuccess("T0:25.0 /200.0"), "before the heater is deleted");

        await bench.Host.ExecuteCodeAsync("M950 H1 C\"nil\"");
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Tools[0]!.Heaters), Is.EqualTo(new[] { 1 }), "tools[0].heaters keeps heater 1");
            Assert.That(await bench.Host.ExecuteCodeAsync("M105"), Reply.IsSuccess("T0:-273.1 /0.0"));
        });
    }

    /// <summary>
    /// A heater whose board stops reporting goes offline, so its target is reported as 0.0 and its current
    /// temperature becomes its sensor's, which reads the error temperature once the sensor has timed out too
    /// </summary>
    /// <remarks>
    /// RemoteHeater::GetMode returns offline when no status has arrived for RemoteStatusTimeout (2 s), which
    /// Heater::GetStatus reports as offline and Heat::GetTargetTemperature as 0. RemoteHeater::GetTemperature
    /// then returns the sensor's reading, which TemperatureSensor::CheckTimeout makes BadErrorTemperature (2000)
    /// after DefaultTemperatureReadingTimeout (2 s). heat.heaters[].state and current follow the same calls
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task M105ReportsAHeaterWhoseBoardStopsReportingAsOffline()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig, "M140 S60");

        bench.CanMaster.InjectSensorReport(Machines.DriverBoard, 0, 28.5f);
        await ReportHeatersAsync(bench, (0, HeaterMode.Heating, 28.5f));
        await bench.Host.WaitForModelAsync(model => model.Sensors.Analog[0]!.State, TemperatureError.Timeout,
                                           "sensors.analog[0].state without reports", timeoutMs: 6_000);

        string reply = await bench.Host.ExecuteCodeAsync("M105");
        Heater heater = await bench.Host.ReadModelAsync(model => model.Heat.Heaters[0]!);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsSuccess($"B:{OneDecimal(HeatManager.BadErrorTemperature)} /0.0"),
                        "the bed reports its sensor's error temperature and no target");
            Assert.That(heater.State, Is.EqualTo(HeaterState.Offline), "heat.heaters[0].state is offline (RRF RemoteHeater::GetMode)");
            Assert.That(heater.Current, Is.EqualTo(HeatManager.BadErrorTemperature),
                        "heat.heaters[0].current is the sensor's reading (RRF RemoteHeater::GetTemperature)");
        });
    }

    /// <summary>A machine with no tool, bed or chamber heaters reports nothing</summary>
    /// <remarks>GCodes::GenerateTemperatureReport leaves the reply empty</remarks>
    [Test]
    public async Task M105WithNothingToReportIsEmpty()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("M105"), Reply.IsEmpty);
    }
}
