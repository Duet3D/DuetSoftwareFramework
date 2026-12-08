using System.Linq;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Heat;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using NUnit.Framework;
using static System.FormattableString;

namespace SystemTests.Scenarios.Codes.Heat;

/// <summary>M950 H, creating, reconfiguring, reporting and deleting a heater</summary>
[TestFixture]
[GCode("M950")]
public class M950HeaterTests : BenchFixture
{
    /// <summary>The heater the scenarios create</summary>
    private const int HeaterNumber = 2;

    /// <summary>The sensor that heater reads</summary>
    private const int SensorNumber = 2;

    /// <summary>A second sensor, for the ambient temperature</summary>
    private const int AmbientSensorNumber = 3;

    /// <summary>The output the heater drives</summary>
    private static readonly string HeaterPort = Expansion.Out(Machines.DriverBoard, 0);

    /// <summary>Sensors 2 and 3 on the driver board, which a heater on that board can read</summary>
    private static readonly string Sensors = $"""
        M308 S{SensorNumber} P"{Expansion.Temp(Machines.DriverBoard, 0)}" Y"thermistor" T100000 B4138
        M308 S{AmbientSensorNumber} P"{Expansion.Temp(Machines.DriverBoard, 1)}" Y"thermistor" T100000 B4138
        """;

    /// <summary>The sensors and heater 2 reading sensor 2</summary>
    private static readonly string SensorsAndHeater = Sensors + $"\nM950 H{HeaterNumber} C\"{HeaterPort}\" T{SensorNumber}";

    /// <summary>
    /// M950 H creates a heater bound to its sensor: heat.heaters[] gains an entry that is off,
    /// whose model is disabled until the heater is given a function, and whose temperature limits
    /// are wide open because no monitor is set yet
    /// </summary>
    /// <remarks>
    /// RepRapFirmware's heater object model has no port, frequency or ambient sensor
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heater.cpp#L40-L58">heater object model</see>);
    /// DSF records them so that it can create the heater again on a board that reconnects (rrf-differences.md
    /// section 3). The rest is as in RepRapFirmware: the model is disabled until the heater is given a function,
    /// monitors get defaults only from that function, and with every monitor disabled max is BadErrorTemperature
    /// (2000) and min is ABS_ZERO (-273.15)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M950CreatesHeaterBoundToSensor()
    {
        await using Bench bench = await Bench.StartAsync();
        await bench.Host.ExecuteCodeAsync($"M308 S3 P\"{Expansion.Temp(Machines.DriverBoard, 3)}\" Y\"thermistor\"");
        await bench.Host.ExecuteCodeAsync($"M950 H3 C\"{Expansion.Out(Machines.DriverBoard, 3)}\" T3");

        Heater? heater = await bench.Host.ReadModelAsync(model => model.Heat.Heaters[3]);
        Assert.Multiple(() =>
        {
            Assert.NotNull(heater);
            Assert.That(heater!.Sensor, Is.EqualTo(3),
                        "M950 T binds heat.heaters[3].sensor (RRF Heat.cpp ConfigureHeater)");
            Assert.That(heater!.State, Is.EqualTo(HeaterState.Off),
                        "a new heater starts off (RRF Heater.cpp GetStatus)");
            Assert.That(heater!.Model.Enabled, Is.False,
                        "M950 H alone leaves heat.heaters[3].model.enabled false until a function is assigned (RRF FOPDT.cpp)");
            Assert.That(heater!.Monitors, Has.Count.EqualTo(3),
                        "a heater carries MaxMonitorsPerHeater monitor slots (RRF Heater.cpp objectModelTable monitors[])");
            Assert.That(heater!.Monitors.Count > 0
                            ? heater!.Monitors[0]?.Condition
                            : null,
                        Is.EqualTo(HeaterMonitorCondition.Disabled),
                        "a new heater's monitors are all disabled (RRF HeaterMonitor.cpp GetTriggerName)");
            Assert.That(heater!.Max, Is.EqualTo(2000).Within(0.01),
                        "with no monitor heat.heaters[3].max is BadErrorTemperature (RRF Heater.cpp GetHighestTemperatureLimit)");
            Assert.That(heater!.Min, Is.EqualTo(-273.15).Within(0.01),
                        "with no monitor heat.heaters[3].min is ABS_ZERO (RRF Heater.cpp GetLowestTemperatureLimit)");
            Assert.That(heater!.Port, Is.EqualTo($"{Expansion.Out(Machines.DriverBoard, 3)}"),
                        "M950 C is kept in heat.heaters[3].port (DSF addition, rrf-differences.md section 3)");
            Assert.That(heater!.Frequency, Is.EqualTo(250),
                        "heat.heaters[3].frequency defaults to DefaultHeaterPwmFreq (DSF addition, rrf-differences.md section 3)");
            Assert.That(heater!.AmbientSensor, Is.EqualTo(-1),
                        "with no B heat.heaters[3].ambientSensor is -1 (DSF addition, rrf-differences.md section 3)");
        });
    }

    /// <summary>
    /// The heater's board is sent every parameter of the heater, defaults included, with the board
    /// address taken off the port
    /// </summary>
    /// <remarks>
    /// RemoteHeater::ConfigurePortAndSensor (RemoteHeater.cpp) adds H, Q, T, C and B every time. The
    /// regression references m950-heater-on-expansion and m950-heater-on-6hc record
    /// <c>{B: -1, C: "out0", H: 3, Q: 250, T: 3}</c> and the same with <c>Q: 100</c>
    /// </remarks>
    [Test]
    public async Task M950SendsTheBoardTheWholeHeater()
    {
        await using Bench bench = await Bench.With(SensorsAndHeater).KeepingConfigTraffic().StartAsync();

        (byte board, CanMessageM950Heater sent) = bench.CanMaster.LastCanMessage<CanMessageM950Heater>();
        Assert.Multiple(() =>
        {
            Assert.That(board, Is.EqualTo(Machines.DriverBoard), "the heater is created on the board its port names");
            Assert.That(sent.H, Is.EqualTo(HeaterNumber), "H is the heater number");
            Assert.That(sent.C, Is.EqualTo("out0"), "C is the pin as the board knows it");
            Assert.That(sent.T, Is.EqualTo(SensorNumber), "T is the sensor the board reads");
            Assert.That(sent.Q, Is.EqualTo(Heater.DefaultFrequency), "Q states DefaultHeaterPwmFreq");
            Assert.That(sent.B, Is.EqualTo(-1), "B states that there is no ambient sensor");
        });
    }

    /// <summary>
    /// M950 H B names the sensor the heater takes as its ambient temperature, which the board is told
    /// and heat.heaters[].ambientSensor records
    /// </summary>
    /// <remarks>
    /// RepRapFirmware passes B on to the heater's board
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heat.cpp#L564-L568">Heat::ConfigureHeater</see>)
    /// but does not report it; DSF records it in heat.heaters[].ambientSensor so that it can create the heater again on
    /// a board that reconnects (rrf-differences.md section 3). The regression reference m950-heater-ambient-sensor
    /// records <c>{B: 3, C: "out0", H: 2, Q: 250, T: 2}</c>
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M950BSetsTheAmbientSensor()
    {
        await using Bench bench = await Bench.StartAsync(Sensors);

        string reply = await bench.Host.ExecuteCodeAsync(
            $"M950 H{HeaterNumber} C\"{HeaterPort}\" T{SensorNumber} B{AmbientSensorNumber}");
        Heater? heater = await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]);
        (_, CanMessageM950Heater sent) = bench.CanMaster.LastCanMessage<CanMessageM950Heater>();
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty, "the heater is created without comment");
            Assert.That(sent.B, Is.EqualTo(AmbientSensorNumber), "B reaches the board that runs the heater model");
            Assert.That(heater?.AmbientSensor, Is.EqualTo(AmbientSensorNumber),
                        "and heat.heaters[2].ambientSensor records it (DSF addition)");
            Assert.That(heater?.Sensor, Is.EqualTo(SensorNumber), "the controlling sensor is still T");
        });
    }

    /// <summary>
    /// M950 H Q sets the PWM frequency, one above MaxHeaterPwmFrequency is clamped to it, and 0 is
    /// raised to 1
    /// </summary>
    /// <remarks>
    /// RepRapFirmware limits Q as DSF does, to between 1 and 1000 Hz so as not to overheat the heater's MOSFET
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heat.cpp#L573">Heat::ConfigureHeater</see>),
    /// and sends it to the board, but does not report the frequency; DSF records it in heat.heaters[].frequency so
    /// that it can create the heater again on a board that reconnects (rrf-differences.md section 3)
    /// </remarks>
    [TestCase(100, 100)]
    [TestCase(5000, 1000)]
    [TestCase(0, 1)]
    [RrfDifference]
    public async Task M950QSetsTheHeaterFrequency(int requested, int expected)
    {
        await using Bench bench = await Bench.StartAsync(Sensors);

        await bench.Host.ExecuteCodeAsync($"M950 H{HeaterNumber} C\"{HeaterPort}\" T{SensorNumber} Q{requested}");
        (_, CanMessageM950Heater sent) = bench.CanMaster.LastCanMessage<CanMessageM950Heater>();
        Assert.Multiple(async () =>
        {
            Assert.That(sent.Q, Is.EqualTo(expected), "the board is sent the frequency, at most MaxHeaterPwmFrequency");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]!.Frequency),
                        Is.EqualTo(expected), "and heat.heaters[2].frequency records the same figure");
        });
    }

    /// <summary>
    /// M950 H with a port and no T is refused before anything is touched, so a heater that held the
    /// number keeps its pin
    /// </summary>
    /// <remarks>
    /// Heat::ConfigureHeater does <c>gb.MustSee('T')</c> before it deletes the old heater. The
    /// regression reference error-missing-parameters-heaters records
    /// <c>Error: M950: missing parameter 'T'</c> and no CAN traffic
    /// </remarks>
    [Test]
    public async Task M950WithoutTIsRefusedAndKeepsTheHeater()
    {
        await using Bench bench = await Bench.StartAsync(SensorsAndHeater);

        string reply = await bench.Host.ExecuteCodeAsync($"M950 H{HeaterNumber} C\"{Expansion.Out(Machines.DriverBoard, 1)}\"");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.MissingParameter('T')),
                        "a heater needs the sensor it reads (Heat.cpp ConfigureHeater, MustSee)");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]?.Port),
                        Is.EqualTo(HeaterPort), "heater 2 is untouched");
            Assert.That(bench.CanMaster.CanMessages<CanMessageM950Heater>(), Is.Empty, "and no board was told anything");
        });
    }

    /// <summary>
    /// M950 H C"nil" deletes a heater: it leaves heat.heaters[] and its board is told to release the
    /// pin, and what the board says to that is not the code's result
    /// </summary>
    /// <remarks>
    /// Heat::ConfigureHeater deletes the heater, and <c>~RemoteHeater</c> sends the board H and
    /// C"nil" only, ignoring the reply. The regression reference m950-heater-delete records exactly
    /// that, with the expansion board answering <c>Missing sensor number</c> (result 4) and the code
    /// still succeeding; reporting the heater afterwards is <c>Error: Heater 2 does not exist</c>
    /// </remarks>
    [Test]
    public async Task M950DeletesAHeaterWithCNil()
    {
        await using Bench bench = await Bench.StartAsync(SensorsAndHeater);
        bench.CanMaster.AnswerWith<CanMessageM950Heater>(message => message.T is null && message.C is not null
            ? (CodeResult.Error, "Missing sensor number")
            : (CodeResult.Ok, string.Empty));

        string deleted = await bench.Host.ExecuteCodeAsync($"M950 H{HeaterNumber} C\"nil\"");
        (byte board, CanMessageM950Heater released) = bench.CanMaster.LastCanMessage<CanMessageM950Heater>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(deleted, Reply.IsEmpty, "deleting is not refused by what the board says about it");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters.ElementAtOrDefault(HeaterNumber)),
                        Is.Null, "heater 2 leaves heat.heaters[]");
            Assert.That(board, Is.EqualTo(Machines.DriverBoard), "the release goes to the heater's board");
            Assert.That(released.H, Is.EqualTo(HeaterNumber));
            Assert.That(released.C, Is.EqualTo("nil"), "naming nil, which frees the pin there");
            Assert.That(released.T, Is.Null, "and nothing else (RemoteHeater destructor)");
            Assert.That(released.Q, Is.Null);
        });

        bench.CanMaster.ClearCapture();
        string report = await bench.Host.ExecuteCodeAsync($"M950 H{HeaterNumber}");
        Assert.Multiple(() =>
        {
            Assert.That(report, Reply.IsError($"Heater {HeaterNumber} does not exist"),
                        "a deleted heater cannot be reported (Heat.cpp ConfigureHeater)");
            Assert.That(bench.CanMaster.CanMessages<CanMessageM950Heater>(), Is.Empty, "and no board is asked about it");
        });
    }

    /// <summary>
    /// M950 H with a port over an existing heater deletes the old one first, releasing its pin, and
    /// then creates the new one
    /// </summary>
    /// <remarks>Heat::ConfigureHeater calls DeleteObject on the old heater before it creates the new</remarks>
    [Test]
    public async Task M950ReplacesAHeaterReleasingTheOldPinFirst()
    {
        await using Bench bench = await Bench.StartAsync(SensorsAndHeater);

        string newPort = Expansion.Out(Machines.DriverBoard, 1);
        await bench.Host.ExecuteCodeAsync($"M950 H{HeaterNumber} C\"{newPort}\" T{SensorNumber}");
        var sent = bench.CanMaster.CanMessages<CanMessageM950Heater>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(sent.Select(m => m.Message.C), Is.EqualTo(new[] { "nil", "out1" }),
                        "the old pin is released before the new one is claimed");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]!.Port),
                        Is.EqualTo(newPort), "and heat.heaters[2].port is the new port");
        });
    }

    /// <summary>
    /// A board that refuses the port leaves the heater number empty, rather than a heater in the
    /// object model that no board drives
    /// </summary>
    /// <remarks>
    /// Heat::ConfigureHeater deletes the new heater when ConfigurePortAndSensor fails, and the old one
    /// was deleted before it. Both deletes send the board C"nil" (<c>~RemoteHeater</c>)
    /// </remarks>
    [Test]
    public async Task ARefusedHeaterPortLeavesNoHeater()
    {
        await using Bench bench = await Bench.StartAsync(SensorsAndHeater);
        bench.CanMaster.AnswerWith<CanMessageM950Heater>(message => message.C == "out6"
            ? (CodeResult.Error, "Pin 1.out6 is not free")
            : (CodeResult.Ok, string.Empty));

        string reply = await bench.Host.ExecuteCodeAsync(
            $"M950 H{HeaterNumber} C\"{Expansion.Out(Machines.DriverBoard, 6)}\" T{SensorNumber}");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError("is not free"), "the board's refusal is the result");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters.ElementAtOrDefault(HeaterNumber)),
                        Is.Null, "and heater 2 is gone: the old one was deleted before the new one was refused");
            Assert.That(bench.CanMaster.CanMessages<CanMessageM950Heater>().Select(m => m.Message.C),
                        Is.EqualTo(new[] { "nil", "out6", "nil" }),
                        "the refused heater is released again, as ~RemoteHeater does for the heater "
                        + "ConfigureHeater deletes");
        });
    }

    /// <summary>
    /// A board that warns about the heater, such as about a sensor it does not have, still creates it
    /// </summary>
    /// <remarks>
    /// LocalHeater::ConfigurePortAndSensor on the board answers a sensor it cannot find with the
    /// warning <c>Sensor number N has not been defined</c> and keeps the heater, and
    /// Heat::ConfigureHeater keeps a heater whose result Succeeded
    /// </remarks>
    [Test]
    public async Task ABoardWarningAboutTheSensorStillCreatesTheHeater()
    {
        await using Bench bench = await Bench.StartAsync();
        bench.CanMaster.ReportWith<CanMessageM950Heater>("Sensor number 5 has not been defined", CodeResult.Warning);

        string reply = await bench.Host.ExecuteCodeAsync($"M950 H{HeaterNumber} C\"{HeaterPort}\" T5");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsWarning("has not been defined"),
                        "the board's warning is the result");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]?.Sensor),
                        Is.EqualTo(5), "and the heater exists, bound to the sensor it was given");
        });
    }

    /// <summary>
    /// M950 H with no other parameter asks the heater's board to report it, and answers with what the
    /// board says
    /// </summary>
    /// <remarks>
    /// RemoteHeater::ReportDetails sends H alone. The regression reference m950-heater-ambient-sensor
    /// records the board's answer <c>Heater 2 pin(s) 3.out0 frequency 250Hz, sensor 2, ambient sensor 3</c>
    /// as the code's reply
    /// </remarks>
    [Test]
    public async Task M950AsksTheBoardToReportTheHeater()
    {
        const string report = "Heater 2 pin(s) 1.out0 frequency 250Hz, sensor 2, no ambient sensor";
        await using Bench bench = await Bench.StartAsync(SensorsAndHeater);
        bench.CanMaster.ReportWith<CanMessageM950Heater>(report);

        string reply = await bench.Host.ExecuteCodeAsync($"M950 H{HeaterNumber}");
        (byte board, CanMessageM950Heater query) = bench.CanMaster.LastCanMessage<CanMessageM950Heater>();
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsSuccess(report), "the board's report is the reply");
            Assert.That(board, Is.EqualTo(Machines.DriverBoard));
            Assert.That(query.H, Is.EqualTo(HeaterNumber), "the query names the heater");
            Assert.That(query.C, Is.Null, "and nothing else");
            Assert.That(query.T, Is.Null);
            Assert.That(query.Q, Is.Null);
            Assert.That(query.B, Is.Null);
        });
    }

    /// <summary>
    /// M950 H with T or B and no port is refused: the sensor of an existing heater cannot be changed
    /// </summary>
    /// <remarks>Heat::ConfigureHeater: <c>Can't change sensor number of existing heater</c></remarks>
    [TestCase("T3")]
    [TestCase("B3")]
    public async Task M950RefusesToChangeTheSensorOfAnExistingHeater(string parameter)
    {
        await using Bench bench = await Bench.StartAsync(SensorsAndHeater);

        string reply = await bench.Host.ExecuteCodeAsync($"M950 H{HeaterNumber} {parameter}");
        Heater? heater = await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError("Can't change sensor number"),
                        "the sensor is fixed when the heater is created (Heat.cpp ConfigureHeater)");
            Assert.That(heater?.Sensor, Is.EqualTo(SensorNumber), "heat.heaters[2].sensor is unchanged");
            Assert.That(heater?.AmbientSensor, Is.EqualTo(-1), "as is heat.heaters[2].ambientSensor");
            Assert.That(bench.CanMaster.CanMessages<CanMessageM950Heater>(), Is.Empty, "and no board was told anything");
        });
    }

    /// <summary>
    /// M950 H Q with no port changes the frequency of an existing heater on its board, and records it
    /// only once the board has taken it
    /// </summary>
    /// <remarks>RemoteHeater::SetPwmFrequency sends H and Q</remarks>
    [Test]
    public async Task M950QChangesTheFrequencyOfAnExistingHeater()
    {
        await using Bench bench = await Bench.StartAsync(SensorsAndHeater);

        await bench.Host.ExecuteCodeAsync($"M950 H{HeaterNumber} Q100");
        (_, CanMessageM950Heater sent) = bench.CanMaster.LastCanMessage<CanMessageM950Heater>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(sent.H, Is.EqualTo(HeaterNumber));
            Assert.That(sent.Q, Is.EqualTo(100), "Q is the new frequency");
            Assert.That(sent.C, Is.Null, "and the port is left alone");
            Assert.That(sent.T, Is.Null);
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]!.Frequency),
                        Is.EqualTo(100), "heat.heaters[2].frequency is the new frequency");
        });

        bench.CanMaster.ReportWith<CanMessageM950Heater>("Frequency out of range", CodeResult.Error);
        string refused = await bench.Host.ExecuteCodeAsync($"M950 H{HeaterNumber} Q200");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(refused, Reply.IsError(), "the board's refusal is the result");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]!.Frequency),
                        Is.EqualTo(100), "and heat.heaters[2].frequency keeps what the board still has");
        });
    }

    /// <summary>
    /// M950 H Q with no port limits the new frequency of an existing heater as it does a new heater's:
    /// above MaxHeaterPwmFrequency to it, and 0 to 1
    /// </summary>
    /// <remarks>
    /// RepRapFirmware limits Q to 1000 Hz only when it creates a heater; for an existing heater it sends the board any
    /// frequency from 1 to 65535
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heat.cpp#L606-L611">Heat::ConfigureHeater</see>).
    /// DSF limits it to 1000 Hz in both, since the limit is there to keep the heater's MOSFET from overheating
    /// (rrf-differences.md section 6.1)
    /// </remarks>
    [TestCase(5000, 1000)]
    [TestCase(0, 1)]
    [RrfDifference]
    public async Task M950QLimitsTheFrequencyOfAnExistingHeater(int requested, int expected)
    {
        await using Bench bench = await Bench.StartAsync(SensorsAndHeater);

        string reply = await bench.Host.ExecuteCodeAsync($"M950 H{HeaterNumber} Q{requested}");
        (byte board, CanMessageM950Heater sent) = bench.CanMaster.LastCanMessage<CanMessageM950Heater>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(board, Is.EqualTo(Machines.DriverBoard));
            Assert.That(sent.H, Is.EqualTo(HeaterNumber));
            Assert.That(sent.Q, Is.EqualTo(expected), "the board is sent the limited frequency");
            Assert.That(sent.C, Is.Null, "and the port is left alone");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]!.Frequency),
                        Is.EqualTo(expected), "and heat.heaters[2].frequency records the same figure");
        });
    }

    /// <summary>
    /// M950 H with a port over an existing heater gives the number a new heater: the old heater's
    /// model and monitors do not carry over, so heat.heaters[2] is back at a new heater's
    /// </summary>
    /// <remarks>
    /// Heat::ConfigureHeater deletes the old heater and creates a new RemoteHeater, whose FopDt starts
    /// at FopDt::Reset (DefaultToolHeaterModel, disabled) and whose monitors start disabled, so
    /// GetHighestTemperatureLimit and GetLowestTemperatureLimit are BadErrorTemperature and ABS_ZERO
    /// </remarks>
    [Test]
    public async Task ReplacingAHeaterResetsItsModelAndMonitors()
    {
        await using Bench bench = await Bench.StartAsync(SensorsAndHeater + $"""

            M307 H{HeaterNumber} R2.5 K0.35:0.15 D6.5 E1.35 S0.8 B0
            M143 H{HeaterNumber} S110
            M143 H{HeaterNumber} P1 T{SensorNumber} A2 C1 S5
            """);
        Heater? configured = await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]);
        Assert.Multiple(() =>
        {
            Assert.That(configured?.Model.Enabled, Is.True, "the old heater has a model");
            Assert.That(configured?.Monitors[0].Condition, Is.EqualTo(HeaterMonitorCondition.TooHigh), "and monitors");
        });

        string reply = await bench.Host.ExecuteCodeAsync(
            $"M950 H{HeaterNumber} C\"{Expansion.Out(Machines.DriverBoard, 1)}\" T{SensorNumber}");
        Heater? heater = await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(heater, Is.Not.Null);
            Assert.That(heater!.Model.Enabled, Is.False, "the new heater's model is disabled (FopDt::Reset)");
            Assert.That(heater.Model.HeatingRate, Is.EqualTo(2.43).Within(1e-4), "heatingRate is DefaultToolHeaterModel's");
            Assert.That(heater.Model.CoolingRate, Is.EqualTo(0.56).Within(1e-4), "coolingRate is DefaultToolHeaterModel's");
            Assert.That(heater.Model.FanCoolingRate, Is.EqualTo(0.0).Within(1e-4), "fanCoolingRate is DefaultToolHeaterModel's");
            Assert.That(heater.Model.DeadTime, Is.EqualTo(5.5).Within(1e-4), "deadTime is DefaultToolHeaterModel's");
            Assert.That(heater.Model.MaxPwm, Is.EqualTo(1.0).Within(1e-4), "maxPwm starts at 1 (FopDt::SetDefaultModel)");
            Assert.That(heater.Monitors, Has.Count.EqualTo(3));
            Assert.That(heater.Monitors.Select(monitor => monitor?.Condition),
                        Is.All.EqualTo(HeaterMonitorCondition.Disabled), "every monitor of the new heater is disabled");
            Assert.That(heater.Max, Is.EqualTo(2000).Within(0.01), "so heat.heaters[2].max is BadErrorTemperature");
            Assert.That(heater.Min, Is.EqualTo(-273.15).Within(0.01), "and heat.heaters[2].min is ABS_ZERO");
            Assert.That(heater.Port, Is.EqualTo(Expansion.Out(Machines.DriverBoard, 1)), "on the new port");
        });
    }

    /// <summary>
    /// A bad Q with a port over an existing heater refuses the code with the old heater kept whole
    /// </summary>
    /// <remarks>
    /// RepRapFirmware deletes the old heater, telling its board to release the pin, before it reads Q
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heat.cpp#L570-L573">Heat::ConfigureHeater</see>),
    /// so a bad Q leaves no heater at that number and the old pin released. DSF checks every parameter before it
    /// touches the heater (rrf-differences.md section 6.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task ABadFrequencyWithAPortKeepsTheOldHeater()
    {
        await using Bench bench = await Bench.StartAsync(SensorsAndHeater);

        string reply = await bench.Host.ExecuteCodeAsync(
            $"M950 H{HeaterNumber} C\"{Expansion.Out(Machines.DriverBoard, 1)}\" T{SensorNumber} Q-1");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError(), "a negative frequency is refused");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]?.Port),
                        Is.EqualTo(HeaterPort), "heater 2 keeps its port");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]?.Frequency),
                        Is.EqualTo(Heater.DefaultFrequency), "and its frequency");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "and no board was told anything");
        });
    }

    /// <summary>
    /// A board that refuses to report a heater makes its refusal the reply, and the heater is kept
    /// </summary>
    /// <remarks>
    /// RemoteHeater::ReportDetails returns what SendAndGetResponse returns. The board answers a heater it
    /// does not hold with <c>Board N does not have heater N</c> (Duet3Expansion Heat::ConfigureHeater,
    /// UnknownHeater)
    /// </remarks>
    [Test]
    public async Task ABoardRefusingToReportTheHeaterIsTheReply()
    {
        string refusal = $"Board {Machines.DriverBoard} does not have heater {HeaterNumber}";
        await using Bench bench = await Bench.StartAsync(SensorsAndHeater);
        bench.CanMaster.ReportWith<CanMessageM950Heater>(refusal, CodeResult.Error);

        string reply = await bench.Host.ExecuteCodeAsync($"M950 H{HeaterNumber}");
        (byte board, CanMessageM950Heater query) = bench.CanMaster.LastCanMessage<CanMessageM950Heater>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError(refusal), "the board's refusal is the reply");
            Assert.That(board, Is.EqualTo(Machines.DriverBoard));
            Assert.That(query.H, Is.EqualTo(HeaterNumber), "the query names the heater");
            Assert.That(query.C, Is.Null, "and nothing else");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]?.Port),
                        Is.EqualTo(HeaterPort), "a report changes nothing, refused or not");
        });
    }

    /// <summary>
    /// M950 H past the number of heaters is refused before the port is looked at
    /// </summary>
    /// <remarks>Heat::ConfigureHeater: <c>GetLimitedUIValue('H', MaxHeaters)</c></remarks>
    [Test]
    public async Task M950RefusesAHeaterNumberPastTheLimit()
    {
        await using Bench bench = await Bench.StartAsync(Sensors);

        string reply = await bench.Host.ExecuteCodeAsync(Invariant($"M950 H{HeatManager.MaxHeaters} C\"{HeaterPort}\" T{SensorNumber}"));
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(bench.CanMaster.CanMessages<CanMessageM950Heater>(), Is.Empty, "and no pin was claimed");
        });
    }

    /// <summary>
    /// The port name is reduced as RepRapFirmware reads it, so case, underscores and hyphens do not
    /// count, and the reduced form is what is recorded and sent
    /// </summary>
    /// <remarks>Heat::ConfigureHeater reads C with GetReducedString</remarks>
    [Test]
    public async Task M950ReducesTheHeaterPortName()
    {
        await using Bench bench = await Bench.StartAsync(Sensors);

        await bench.Host.ExecuteCodeAsync($"M950 H{HeaterNumber} C\"{Machines.DriverBoard}.OUT_0\" T{SensorNumber}");
        (_, CanMessageM950Heater sent) = bench.CanMaster.LastCanMessage<CanMessageM950Heater>();
        Assert.Multiple(async () =>
        {
            Assert.That(sent.C, Is.EqualTo("out0"), "the board is sent the reduced name");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]!.Port),
                        Is.EqualTo(HeaterPort), "and heat.heaters[2].port records it");
        });
    }
}
