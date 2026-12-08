using System.Globalization;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Heat;
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Linq;
using static SystemTests.Scenarios.Codes.Heat.BedChamberSetup;
using static SystemTests.Scenarios.Codes.Heat.HeatSetup;

namespace SystemTests.Scenarios.Codes.Heat;

/// <summary>
/// M140 and M141, assigning and driving the bed and chamber heaters, asserted against RepRapFirmware's
/// GCodes2.cpp case 140/141, Heat::SetBedHeaters/SetChamberHeaters/ClearBedHeaters/ClearChamberHeaters,
/// Heater::SetFunction and Heater::SetTemperature, and against the regression suite's m140-* and m141-*
/// references, which use heaters 3 and 4 on one expansion board
/// </summary>
[TestFixture]
[GCode("M140", "M141")]
public class M140M141Tests : BenchFixture
{
    private static Task<int[][]> ReadMappingAsync(Bench bench, bool chamber)
        => bench.Host.ReadModelAsync(model => (chamber ? model.Heat.ChamberHeaterMapping : model.Heat.BedHeaterMapping)
                                              .Select(slot => slot.ToArray()).ToArray());

#pragma warning disable CS0618
    private static Task<int[]> ReadObsoleteHeatersAsync(Bench bench, bool chamber)
        => bench.Host.ReadModelAsync(model => (chamber ? model.Heat.ChamberHeaters : model.Heat.BedHeaters).ToArray());
#pragma warning restore CS0618

    /// <summary>
    /// A board that takes a setpoint but warns about it has its warning reported, not dropped
    /// </summary>
    /// <remarks>
    /// The setpoint reaches the board as CanMessageSetHeaterTemperature and comes back with a result
    /// code (RemoteHeater::SetTemperature). A warning means the heater is heating and the board had
    /// something to say, which is exactly the case a code that reports only errors says nothing about
    /// </remarks>
    [Test]
    public async Task M140ReportsABoardWarningAboutTheSetpoint()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig);
        bench.CanMaster.ReportWith<CanMessageSetHeaterTemperatureV1>("heater 0 is still tuning",
                                                                     CodeResult.Warning);

        string reply = await bench.Host.ExecuteCodeAsync("M140 S60");
        Assert.That(reply, Reply.IsWarning("heater 0 is still tuning"),
                    "the board took the setpoint and warned about it, and the warning is the code's result");
    }

    /// <summary>
    /// M140 H assigns a heater to bed slot 0, asks its board for the default bed model, and sets the default bed
    /// over-temperature monitor
    /// </summary>
    /// <remarks>
    /// RRF truth: Heat::SetBedHeaters, Heater::SetFunction, RemoteHeater::SetDefaultModel and FopDt::SetDefaultModel,
    /// which calculates the PID constants at the model's typical temperature. Regression: m140-configure-bed-heater
    /// </remarks>
    [Test]
    public async Task AssigningBedHeaterSetsDefaultModelAndMonitor()
    {
        await using Bench bench = await StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("M140 H3"), Reply.IsEmpty, "assigning a bed heater replies nothing");

        (byte board, CanMessageSetDefaultHeaterModel request) = bench.CanMaster.LastCanMessage<CanMessageSetDefaultHeaterModel>();
        Heater heater = await ReadHeaterAsync(bench, 3);
        Assert.Multiple(async () =>
        {
            Assert.That(board, Is.EqualTo(Machines.DriverBoard), "the request goes to the heater's board");
            Assert.That(request.Heater, Is.EqualTo(3), "setDefaultHeaterModel.heater");
            Assert.That(request.HeaterFunction, Is.EqualTo(HeaterFunction.Bed), "setDefaultHeaterModel.heaterFunction");
            Assert.That(TemperatureMessages(bench), Is.Empty, "a slot with no heaters has nothing to switch off");

            Assert.That(await ReadMappingAsync(bench, chamber: false), Is.EqualTo(new[] { new[] { 3 } }), "heat.bedHeaterMapping");
            int[] obsolete = await ReadObsoleteHeatersAsync(bench, chamber: false);
            Assert.That(obsolete, Has.Length.EqualTo(12), "heat.bedHeaters has MaxBedHeaters entries");
            Assert.That(obsolete, Is.EqualTo(new[] { 3 }.Concat(Enumerable.Repeat(-1, 11))), "heat.bedHeaters is the first heater of each slot");

            Assert.That(heater.Model.Enabled, Is.True, "model.enabled");
            Assert.That(heater.Model.HeatingRate, Is.EqualTo(0.13).Within(1e-4), "model.heatingRate");
            Assert.That(heater.Model.CoolingRate, Is.EqualTo(0.15).Within(1e-4), "model.coolingRate");
            Assert.That(heater.Model.DeadTime, Is.EqualTo(10.0).Within(1e-4), "model.deadTime");
            Assert.That(heater.Model.CoolingExp, Is.EqualTo(1.35).Within(1e-4), "model.coolingExp");
            Assert.That(heater.Model.PID.Used, Is.False, "model.pid.used");
            Assert.That(heater.Model.PID.P, Is.EqualTo(0.53846).Within(1e-5), "model.pid.p at 60C");
            Assert.That(heater.Model.PID.I, Is.EqualTo(0.01508).Within(1e-5), "model.pid.i at 60C");
            Assert.That(heater.Model.PID.D, Is.EqualTo(3.769).Within(1e-3), "model.pid.d at 60C");

            Assert.That(heater.Monitors, Has.Count.EqualTo(3), "a heater has MaxMonitorsPerHeater monitors");
            Assert.That(heater.Monitors[0]!.Sensor, Is.EqualTo(3), "monitors[0].sensor is the heater's sensor");
            Assert.That(heater.Monitors[0]!.Condition, Is.EqualTo(HeaterMonitorCondition.TooHigh), "monitors[0].condition");
            Assert.That(heater.Monitors[0]!.Limit, Is.EqualTo(125.0f), "monitors[0].limit is DefaultBedTemperatureLimit");
            Assert.That(heater.Monitors[0]!.Action, Is.EqualTo(HeaterMonitorAction.GenerateFault), "monitors[0].action");
            Assert.That(heater.Max, Is.EqualTo(125.0f), "max follows the monitor");
        });
    }

    /// <summary>M141 H does the same for a chamber, with the chamber defaults</summary>
    /// <remarks>RRF truth: Heat::SetChamberHeaters. Regression: m141-configure-chamber-heater</remarks>
    [Test]
    public async Task AssigningChamberHeaterSetsDefaultModelAndMonitor()
    {
        await using Bench bench = await StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("M141 H3"), Reply.IsEmpty, "assigning a chamber heater replies nothing");

        CanMessageSetDefaultHeaterModel request = bench.CanMaster.LastCanMessage<CanMessageSetDefaultHeaterModel>().Message;
        Heater heater = await ReadHeaterAsync(bench, 3);
        Assert.Multiple(async () =>
        {
            Assert.That(request.HeaterFunction, Is.EqualTo(HeaterFunction.Chamber), "setDefaultHeaterModel.heaterFunction");
            Assert.That(await ReadMappingAsync(bench, chamber: true), Is.EqualTo(new[] { new[] { 3 } }), "heat.chamberHeaterMapping");
            int[] obsolete = await ReadObsoleteHeatersAsync(bench, chamber: true);
            Assert.That(obsolete, Is.EqualTo(new[] { 3 }.Concat(Enumerable.Repeat(-1, 7))), "heat.chamberHeaters has MaxChamberHeaters entries");
            Assert.That(heater.Model.DeadTime, Is.EqualTo(30.0).Within(1e-4), "model.deadTime");
            Assert.That(heater.Model.PID.P, Is.EqualTo(0.17949).Within(1e-5), "model.pid.p at 60C");
            Assert.That(heater.Model.PID.I, Is.EqualTo(0.002205).Within(1e-6), "model.pid.i at 60C");
            Assert.That(heater.Monitors[0]!.Limit, Is.EqualTo(100.0f), "monitors[0].limit is DefaultChamberTemperatureLimit");
            Assert.That(heater.Max, Is.EqualTo(100.0f), "max follows the monitor");
        });
    }

    /// <summary>
    /// Reassigning a slot switches its old heaters off before the new ones get their function, a slot may hold
    /// several heaters and a heater may be in several bed slots, and H-1 switches a slot's heaters off and empties it
    /// </summary>
    /// <remarks>RRF truth: Heat::SetBedHeaters and Heat::ClearBedHeaters. Regression: m140-configure-bed-heater</remarks>
    [Test]
    public async Task ReassigningAndClearingSlots()
    {
        await using Bench bench = await StartAsync();

        await bench.Host.ExecuteCodeAsync("M140 H3");
        await bench.Host.ExecuteCodeAsync("M140 P1 H4");
        bench.CanMaster.ClearCapture();

        Assert.That(await bench.Host.ExecuteCodeAsync("M140 H3:4"), Reply.IsEmpty, "M140 H3:4 replies nothing");
        CanMessageSetHeaterTemperatureV1[] off = TemperatureMessages(bench);
        CanMessageSetDefaultHeaterModel[] defaults = bench.CanMaster.CanMessages<CanMessageSetDefaultHeaterModel>().Select(m => m.Message).ToArray();
        Assert.Multiple(async () =>
        {
            Assert.That(off.Select(m => (m.HeaterNumber, m.Command, m.Function, m.SetPoint)),
                        Is.EqualTo(new[] { ((byte)3, CanMessageSetHeaterTemperatureV1.CommandOff, (byte)HeaterFunction.Bed, 0.0f) }),
                        "the slot's old heater is switched off");
            Assert.That(defaults.Select(m => m.Heater), Is.EqualTo(new byte[] { 3, 4 }), "both new heaters get the default bed model");
            Assert.That(await ReadMappingAsync(bench, chamber: false), Is.EqualTo(new[] { new[] { 3, 4 }, new[] { 4 } }), "heat.bedHeaterMapping");
        });

        bench.CanMaster.ClearCapture();
        await bench.Host.ExecuteCodeAsync("M140 P1 H-1");
        Assert.Multiple(async () =>
        {
            Assert.That(TemperatureMessages(bench).Select(m => (m.HeaterNumber, m.Command)),
                        Is.EqualTo(new[] { ((byte)4, CanMessageSetHeaterTemperatureV1.CommandOff) }), "H-1 switches slot 1's heater off");
            Assert.That(await ReadMappingAsync(bench, chamber: false), Is.EqualTo(new[] { new[] { 3, 4 } }), "the empty last slot is not reported");
        });

        bench.CanMaster.ClearCapture();
        await bench.Host.ExecuteCodeAsync("M140 H-1");
        Heater heater = await ReadHeaterAsync(bench, 3);
        Assert.Multiple(async () =>
        {
            Assert.That(TemperatureMessages(bench).Select(m => (m.HeaterNumber, m.Command)),
                        Is.EqualTo(new[] { ((byte)3, CanMessageSetHeaterTemperatureV1.CommandOff), ((byte)4, CanMessageSetHeaterTemperatureV1.CommandOff) }),
                        "H-1 switches both of slot 0's heaters off");
            Assert.That(await ReadMappingAsync(bench, chamber: false), Is.Empty, "heat.bedHeaterMapping");
            Assert.That(await ReadObsoleteHeatersAsync(bench, chamber: false), Is.EqualTo(Enumerable.Repeat(-1, 12)), "heat.bedHeaters");
            Assert.That(heater.Model.Enabled, Is.True, "clearing a slot keeps the heater's model");
            Assert.That(heater.Max, Is.EqualTo(125.0f), "clearing a slot keeps the heater's monitor");
        });
    }

    /// <summary>A model set by M307 and monitors set by M143 are kept when the heater is given a function</summary>
    /// <remarks>RRF truth: Heater::SetFunction tests modelSetByUser and monitorsSetByUser</remarks>
    [TestCase("M140")]
    [TestCase("M141")]
    public async Task UserModelAndMonitorsAreKept(string code)
    {
        await using Bench bench = await StartAsync();

        await bench.Host.ExecuteCodeAsync("M307 H3 R2.5 K0.35 D5.5 B0");
        await bench.Host.ExecuteCodeAsync("M143 H3 S200");
        bench.CanMaster.ClearCapture();
        await bench.Host.ExecuteCodeAsync($"{code} H3");

        Heater heater = await ReadHeaterAsync(bench, 3);
        Assert.Multiple(() =>
        {
            Assert.That(bench.CanMaster.CanMessages<CanMessageSetDefaultHeaterModel>(), Is.Empty, "no default model is asked for");
            Assert.That(heater.Model.HeatingRate, Is.EqualTo(2.5).Within(1e-4), "the M307 model stays");
            Assert.That(heater.Monitors[0]!.Limit, Is.EqualTo(200.0f), "the M143 monitor stays");
            Assert.That(heater.Max, Is.EqualTo(200.0f), "max stays");
        });
    }

    /// <summary>
    /// H refuses a heater number out of range, a heater a tool uses, a heater that is the other kind of slot's, a
    /// negative number in a list and too many heaters, and changes nothing when it does. A heater number in range
    /// that has no heater is accepted
    /// </summary>
    /// <remarks>RRF truth: GCodes2.cpp case 140/141</remarks>
    [TestCase("M140 H40", "Invalid heater number '40'")]
    [TestCase("M140 H-1:3", "Invalid heater number '-1'")]
    [TestCase("M140 H1", "Heater 1 is already assigned to a tool")]
    [TestCase("M141 H4", "Heater 4 is already assigned as a bed heater")]
    [TestCase("M140 H3:4:5:6:7", "")]
    [TestCase("M140 P12 H3", "")]
    [TestCase("M141 H40", "Invalid heater number '40'")]
    [TestCase("M141 H-1:3", "Invalid heater number '-1'")]
    [TestCase("M141 H1", "Heater 1 is already assigned to a tool")]
    [TestCase("M141 H3:5:6:7:8", "")]
    [TestCase("M141 P8 H3", "")]
    public async Task RefusesBadAssignment(string code, string error)
    {
        await using Bench bench = await StartAsync("M140 P1 H4");

        string reply = await bench.Host.ExecuteCodeAsync(code);
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError(error), "the assignment is refused");
            Assert.That(await ReadMappingAsync(bench, chamber: false), Is.EqualTo(new[] { System.Array.Empty<int>(), new[] { 4 } }), "heat.bedHeaterMapping is unchanged");
            Assert.That(await ReadMappingAsync(bench, chamber: true), Is.Empty, "heat.chamberHeaterMapping is unchanged");
        });
    }

    /// <summary>A heater number in range that has no heater is accepted into the slot, and gets no function</summary>
    [TestCase("M140", false)]
    [TestCase("M141", true)]
    public async Task AcceptsUndefinedHeater(string code, bool chamber)
    {
        await using Bench bench = await StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync($"{code} H7"), Reply.IsEmpty, "an undefined heater is accepted");
        Assert.Multiple(async () =>
        {
            Assert.That(await ReadMappingAsync(bench, chamber), Is.EqualTo(new[] { new[] { 7 } }), "the slot mapping");
            Assert.That(bench.CanMaster.CanMessages<CanMessageSetDefaultHeaterModel>(), Is.Empty, "nothing is sent for it");
            Assert.That(await bench.Host.ExecuteCodeAsync($"{code} S50"), Reply.IsError("Heater 7 not found"),
                        "switching it on is refused (RRF Heat::SetActiveOrStandby)");
        });
    }

    /// <summary>S sets the active temperature and switches the heater on, sending the bed function</summary>
    /// <remarks>RRF truth: Heater::SetTemperature and RemoteHeater::SwitchOn. Regression: m140-set-bed-temperature, m141-set-chamber-temperature</remarks>
    [TestCase("M140", HeaterFunction.Bed)]
    [TestCase("M141", HeaterFunction.Chamber)]
    public async Task SetsActiveTemperatureAndSwitchesOn(string code, HeaterFunction function)
    {
        await using Bench bench = await StartAsync($"{code} H3");

        Assert.That(await bench.Host.ExecuteCodeAsync($"{code} S35"), Reply.IsEmpty, "S replies nothing");
        Heater heater = await ReadHeaterAsync(bench, 3);
        Assert.Multiple(() =>
        {
            Assert.That(TemperatureMessages(bench).Select(m => (m.HeaterNumber, m.Command, m.Function, m.SetPoint)),
                        Is.EqualTo(new[] { ((byte)3, CanMessageSetHeaterTemperatureV1.CommandOn, (byte)function, 35.0f) }),
                        "one setHeaterTemperature switches the heater on at the active temperature");
            Assert.That(heater.Active, Is.EqualTo(35.0f), "active");
            Assert.That(heater.State, Is.EqualTo(HeaterState.Active), "state");
        });
    }

    /// <summary>S with R sets both, switching the heater on once at the active temperature</summary>
    /// <remarks>Regression: m140-bed-standby</remarks>
    [TestCase("M140")]
    [TestCase("M141")]
    public async Task ActiveAndStandbyTogether(string code)
    {
        await using Bench bench = await StartAsync($"{code} H3");

        await bench.Host.ExecuteCodeAsync($"{code} S35 R30");
        Heater heater = await ReadHeaterAsync(bench, 3);
        Assert.Multiple(() =>
        {
            Assert.That(TemperatureMessages(bench).Select(m => (m.Command, m.SetPoint)),
                        Is.EqualTo(new[] { (CanMessageSetHeaterTemperatureV1.CommandOn, 35.0f) }), "one message, at the active temperature");
            Assert.That(heater.Active, Is.EqualTo(35.0f), "active");
            Assert.That(heater.Standby, Is.EqualTo(30.0f), "standby");
            Assert.That(heater.State, Is.EqualTo(HeaterState.Active), "state");
        });
    }

    /// <summary>R alone stores the standby temperature without switching an off heater on</summary>
    /// <remarks>RRF truth: Heater::SetTemperature only resends when the heater is on in the matching mode</remarks>
    [TestCase("M140")]
    [TestCase("M141")]
    public async Task StandbyAloneDoesNotSwitchOn(string code)
    {
        await using Bench bench = await StartAsync($"{code} H3");

        Assert.That(await bench.Host.ExecuteCodeAsync($"{code} R40"), Reply.IsEmpty, "R replies nothing");
        Heater heater = await ReadHeaterAsync(bench, 3);
        Assert.Multiple(() =>
        {
            Assert.That(TemperatureMessages(bench), Is.Empty, "nothing is sent");
            Assert.That(heater.Standby, Is.EqualTo(40.0f), "standby");
            Assert.That(heater.State, Is.EqualTo(HeaterState.Off), "state");
        });
    }

    /// <summary>
    /// S on a heater that is already active resends the setpoint and then switches it on again, two messages, and
    /// recalculates the PID constants at the new temperature
    /// </summary>
    /// <remarks>RRF truth: Heater::SetTemperature (SwitchOn, CalcPidConstants(activeTemperature)) then Heater::SetActiveOrStandby</remarks>
    [TestCase("M140", 0.01612)]
    [TestCase("M141", 0.002357)]
    public async Task ActiveHeaterIsUpdatedTwice(string code, double integral)
    {
        await using Bench bench = await StartAsync($"{code} H3\n{code} S35");

        await bench.Host.ExecuteCodeAsync($"{code} S100");
        Heater heater = await ReadHeaterAsync(bench, 3);
        Assert.Multiple(() =>
        {
            Assert.That(TemperatureMessages(bench).Select(m => (m.Command, m.SetPoint)),
                        Is.EqualTo(new[] { (CanMessageSetHeaterTemperatureV1.CommandOn, 100.0f), (CanMessageSetHeaterTemperatureV1.CommandOn, 100.0f) }),
                        "the setpoint goes out from SetTemperature and again from SetActiveOrStandby");
            Assert.That(heater.Model.PID.I, Is.EqualTo(integral).Within(1e-6), "model.pid.i is recalculated at 100C, not the 60C default");
        });
    }

    /// <summary>S0 is a temperature like any other: it sets 0 and switches the heater on</summary>
    /// <remarks>RRF truth: only S <= NEARLY_ABS_ZERO (-273) switches off</remarks>
    [TestCase("M140")]
    [TestCase("M141")]
    public async Task ZeroSwitchesOnAtZero(string code)
    {
        await using Bench bench = await StartAsync($"{code} H3");

        await bench.Host.ExecuteCodeAsync($"{code} S0");
        Heater heater = await ReadHeaterAsync(bench, 3);
        Assert.Multiple(() =>
        {
            Assert.That(TemperatureMessages(bench).Select(m => (m.Command, m.SetPoint)),
                        Is.EqualTo(new[] { (CanMessageSetHeaterTemperatureV1.CommandOn, 0.0f) }), "the heater is switched on at 0");
            Assert.That(heater.State, Is.EqualTo(HeaterState.Active), "state");
        });
    }

    /// <summary>S at or below -273 switches the heater off and leaves its active temperature alone</summary>
    /// <remarks>RRF truth: Heat::SwitchOff and RemoteHeater::SwitchOff, which sends the target temperature</remarks>
    [TestCase("M140", HeaterFunction.Bed)]
    [TestCase("M141", HeaterFunction.Chamber)]
    public async Task BelowAbsoluteZeroSwitchesOff(string code, HeaterFunction function)
    {
        await using Bench bench = await StartAsync($"{code} H3\n{code} S35");

        Assert.That(await bench.Host.ExecuteCodeAsync($"{code} S-273.1"), Reply.IsEmpty, "switching off replies nothing");
        Heater heater = await ReadHeaterAsync(bench, 3);
        Assert.Multiple(() =>
        {
            Assert.That(TemperatureMessages(bench).Select(m => (m.Command, m.Function, m.SetPoint)),
                        Is.EqualTo(new[] { (CanMessageSetHeaterTemperatureV1.CommandOff, (byte)function, 35.0f) }),
                        "the heater is switched off");
            Assert.That(heater.Active, Is.EqualTo(35.0f), "active is unchanged");
            Assert.That(heater.State, Is.EqualTo(HeaterState.Off), "state");
        });
    }

    /// <summary>A temperature outside the heater's monitored limits is refused before anything changes</summary>
    /// <remarks>RRF truth: Heater::SetTemperature</remarks>
    [TestCase("M140 S130", "Temperature too high for heater 3")]
    [TestCase("M140 R130", "Temperature too high for heater 3")]
    [TestCase("M140 S-10", "Temperature too low for heater 3")]
    [TestCase("M141 S130", "Temperature too high for heater 3")]
    [TestCase("M141 R130", "Temperature too high for heater 3")]
    [TestCase("M141 S-10", "Temperature too low for heater 3")]
    public async Task RefusesTemperatureOutsideLimits(string code, string error)
    {
        await using Bench bench = await StartAsync($"{code[..4]} H3\nM143 H3 P1 S0 C1");

        string reply = await bench.Host.ExecuteCodeAsync(code);
        Heater heater = await ReadHeaterAsync(bench, 3);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(error), "the temperature is refused");
            Assert.That(TemperatureMessages(bench), Is.Empty, "nothing is sent");
            Assert.That(heater.Active, Is.EqualTo(0.0f), "active is unchanged");
            Assert.That(heater.Standby, Is.EqualTo(0.0f), "standby is unchanged");
            Assert.That(heater.Min, Is.EqualTo(0.0f), "min follows the too-low monitor");
        });
    }

    /// <summary>A heater in a fault is not switched on, though its active temperature is set</summary>
    /// <remarks>RRF truth: Heater::SetActiveOrStandby</remarks>
    [TestCase("M140")]
    [TestCase("M141")]
    public async Task RefusesToSwitchOnFaultedHeater(string code)
    {
        await using Bench bench = await StartAsync($"{code} H3");
        bench.CanMaster.InjectHeatersStatus(srcAddress: Machines.DriverBoard, heaterNumber: 3, HeaterMode.Fault, currentTemperature: 25.0f);
        await bench.Host.WaitForModelAsync(model => model.Heat.Heaters[3]?.State, HeaterState.Fault, "heater 3's state");

        string reply = await bench.Host.ExecuteCodeAsync($"{code} S50");
        Heater heater = await ReadHeaterAsync(bench, 3);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError("Can't turn heater 3 on while in fault state"), "switching on is refused");
            Assert.That(TemperatureMessages(bench), Is.Empty, "nothing is sent");
            Assert.That(heater.Active, Is.EqualTo(50.0f), "active is still set");
        });
    }

    /// <summary>Every heater of a slot is set</summary>
    [TestCase("M140")]
    [TestCase("M141")]
    public async Task SetsEveryHeaterOfSlot(string code)
    {
        await using Bench bench = await StartAsync($"{code} H3:4");

        await bench.Host.ExecuteCodeAsync($"{code} S50");
        Assert.That(TemperatureMessages(bench).Select(m => (m.HeaterNumber, m.Command, m.SetPoint)),
                    Is.EqualTo(new[] { ((byte)3, CanMessageSetHeaterTemperatureV1.CommandOn, 50.0f), ((byte)4, CanMessageSetHeaterTemperatureV1.CommandOn, 50.0f) }),
                    "both heaters are switched on");
    }

    /// <summary>
    /// With no heater in the slot, S above zero and R are refused, and S at or below zero is accepted because turning
    /// off a heater that does not exist is not an error
    /// </summary>
    /// <remarks>RRF truth: GCodes2.cpp case 140/141</remarks>
    [TestCase("M140 S50", "No bed heater has been configured for slot 0")]
    [TestCase("M140 R40", "No bed heater has been configured for slot 0")]
    [TestCase("M141 P2 S10", "No chamber heater has been configured for slot 2")]
    [TestCase("M140 S0", null)]
    [TestCase("M140 S-273.1", null)]
    [TestCase("M141 S50", "No chamber heater has been configured for slot 0")]
    [TestCase("M141 R40", "No chamber heater has been configured for slot 0")]
    [TestCase("M141 S0", null)]
    [TestCase("M141 S-273.1", null)]
    public async Task EmptySlot(string code, string? error)
    {
        await using Bench bench = await StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync(code);
        if (error is null)
        {
            Assert.That(reply, Reply.IsEmpty, "accepted");
        }
        else
        {
            Assert.That(reply, Reply.IsError(error), "refused");
        }
    }

    /// <summary>With neither H, S nor R, the slot's heaters are reported with their temperatures</summary>
    /// <remarks>RRF truth: GCodes2.cpp case 140/141; Heat::GetHeaterTemperature is ABS_ZERO for a heater that does not exist</remarks>
    [Test]
    public async Task ReportsSlot()
    {
        await using Bench bench = await StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("M140"), Reply.IsSuccess("No bed heater has been configured for slot 0"), "an empty slot");

        await bench.Host.ExecuteCodeAsync("M141 P1 H3:7");
        bench.CanMaster.InjectHeatersStatus(srcAddress: Machines.DriverBoard, heaterNumber: 3, HeaterMode.Off, currentTemperature: 21.5f);
        await bench.Host.WaitForNumberAsync(model => model.Heat.Heaters[3]?.Current, 21.5, "heater 3's temperature");
        Assert.That(await bench.Host.ExecuteCodeAsync("M141 P1"), Reply.IsSuccess("Chamber heaters for slot 1: 3 (21.5°C) 7 (-273.1°C)"),
                    "the slot's heaters");
    }

    /// <summary>A refused H changes nothing, so S and R on the same line are not applied either</summary>
    /// <remarks>
    /// RepRapFirmware reports the bad heater number but goes on with the rest of the line: it sets the slot's existing
    /// heaters to S and R and switches them on
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes2.cpp#L2330-L2441">M140/M141</see>),
    /// and because switching a heater on sets the code's result, the refusal can be reported as a success. DSF refuses
    /// the whole code, as it does any code with a refused parameter (rrf-differences.md section 6.1)
    /// </remarks>
    [TestCase("M140 P1 H40 S50 R40", false)]
    [TestCase("M141 H40 S50 R40", true)]
    [RrfDifference]
    public async Task ARefusedHChangesNothing(string code, bool chamber)
    {
        await using Bench bench = await StartAsync(chamber ? "M141 H4" : "M140 P1 H4");
        Heater heater = await ReadHeaterAsync(bench, 4);
        (float Active, float Standby, HeaterState State) before = (heater.Active, heater.Standby, heater.State);
        int[][] mapping = await ReadMappingAsync(bench, chamber);

        string reply = await bench.Host.ExecuteCodeAsync(code);
        heater = await ReadHeaterAsync(bench, 4);
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("Invalid heater number '40'"));
            Assert.That(TemperatureMessages(bench), Is.Empty, "no heater is switched on");
            Assert.That((heater.Active, heater.Standby, heater.State), Is.EqualTo(before), "heater 4 keeps its temperatures");
            Assert.That(await ReadMappingAsync(bench, chamber), Is.EqualTo(mapping), "and the slot its heaters");
        });
    }

    /// <summary>A warning from any heater of a slot is the reply, even if the last heater succeeds</summary>
    /// <remarks>
    /// RepRapFirmware passes on the text every heater's board answers with, but the code's result is that of the last
    /// heater it switches on
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes2.cpp#L2392-L2421">M140/M141</see>,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/CAN/CanInterface.cpp#L940-L946">CanInterface::SendRequestAndGetStandardReply</see>),
    /// so an earlier heater's warning or error is reported as a success when the last heater takes its setpoint. DSF
    /// reports the most severe result of all the heaters, so heater 3's warning here is a warning reply where
    /// RepRapFirmware would reply with success (rrf-differences.md section 6.1)
    /// </remarks>
    [TestCase("M140")]
    [TestCase("M141")]
    [RrfDifference]
    public async Task ReportsEveryHeaterOfSlot(string code)
    {
        await using Bench bench = await StartAsync($"{code} H3:4");
        bench.CanMaster.AnswerWith<CanMessageSetHeaterTemperatureV1>(message =>
            message.HeaterNumber == 3 ? (CodeResult.Warning, "heater 3 is still tuning") : (CodeResult.Ok, ""));

        string reply = await bench.Host.ExecuteCodeAsync($"{code} S50");
        Assert.That(reply, Reply.IsWarning("heater 3 is still tuning"),
                    "heater 3's warning stands, although heater 4, switched on after it, took its setpoint");
    }
}
