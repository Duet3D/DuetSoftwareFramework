using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using NUnit.Framework;
using static SystemTests.Scenarios.Codes.Heat.HeatSetup;

namespace SystemTests.Scenarios.Codes.Heat;

/// <summary>M570, heater fault detection</summary>
/// <remarks>
/// RRF truth is GCodes2.cpp case 570, Heat::ConfigureHeaterMonitoring and
/// Heater::ConfigureFaultDetectionParameters (Heater.cpp), with RemoteHeater::UpdateFaultDetectionParameters
/// sending the result to the heater's board. The regression case is m570-heater-fault-detection
/// </remarks>
[TestFixture]
[GCode("M570")]
public class M570Tests : BenchFixture
{
    /// <summary>The heater the scenarios configure, on the driver board</summary>
    private const int HeaterNumber = 2;

    /// <summary>M570 sets the fault detection parameters the heater reports</summary>
    /// <remarks>
    /// RRF truth: Heater::ConfigureFaultDetectionParameters (Heater.cpp): P is
    /// maxHeatingFaultTime, T is maxTempExcursion, R is maxBadReadings; all three are in
    /// Heater::objectModelTable. The parameterless report quotes the same three values
    /// </remarks>
    [Test]
    public async Task M570ConfiguresFaultDetection()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig);
        await bench.Host.ExecuteCodeAsync("M570 H0 P120 T15 R5");

        Heater? heater = await bench.Host.ReadModelAsync(model => model.Heat.Heaters[0]);
        Assert.Multiple(() =>
        {
            Assert.That(heater!.MaxHeatingFaultTime, Is.EqualTo(120).Within(0.01),
                        "M570 P sets heat.heaters[0].maxHeatingFaultTime (RRF Heater.cpp ConfigureFaultDetectionParameters)");
            Assert.That(heater!.MaxTempExcursion, Is.EqualTo(15).Within(0.01),
                        "M570 T sets heat.heaters[0].maxTempExcursion (RRF Heater.cpp ConfigureFaultDetectionParameters)");
            Assert.That(heater!.MaxBadReadings, Is.EqualTo(5),
                        "M570 R sets heat.heaters[0].maxBadReadings (RRF Heater.cpp ConfigureFaultDetectionParameters)");
        });

        string report = await bench.Host.ExecuteCodeAsync("M570 H0");
        Assert.That(report, Reply.IsSuccess("15.0", "120.0", "5"),
                    "the M570 report matches the model's fault detection parameters (RRF Heater.cpp ConfigureFaultDetectionParameters)");
    }

    /// <summary>
    /// The heater's board is sent all three parameters, the ones the code did not give at their
    /// current values, with the flag that says the bad reading count is there
    /// </summary>
    /// <remarks>
    /// RemoteHeater::UpdateFaultDetectionParameters fills every field and sets version35. The
    /// regression reference m570-heater-fault-detection records
    /// <c>{heater: 2, maxBadTemperatureCount: 2, maxFaultTime: 4.0, maxTempExcursion: 12.0, version35: 1}</c>
    /// for <c>M570 H2 P4 T12 R2</c>
    /// </remarks>
    [Test]
    public async Task M570SendsTheBoardEveryFaultParameter()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig);

        string reply = await bench.Host.ExecuteCodeAsync($"M570 H{HeaterNumber} P4 T12 R2");
        (byte board, CanMessageSetHeaterFaultDetectionParameters sent) =
            bench.CanMaster.LastCanMessage<CanMessageSetHeaterFaultDetectionParameters>();
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(board, Is.EqualTo(Machines.DriverBoard), "to the board that runs the heater");
            Assert.That(sent.Heater, Is.EqualTo(HeaterNumber));
            Assert.That(sent.MaxFaultTime, Is.EqualTo(4.0f));
            Assert.That(sent.MaxTempExcursion, Is.EqualTo(12.0f));
            Assert.That(sent.MaxBadTemperatureCount, Is.EqualTo(2));
            Assert.That(sent.Version35, Is.True, "without it the board ignores the bad reading count");
        });

        await bench.Host.ExecuteCodeAsync($"M570 H{HeaterNumber} P6");
        (_, CanMessageSetHeaterFaultDetectionParameters partial) =
            bench.CanMaster.LastCanMessage<CanMessageSetHeaterFaultDetectionParameters>();
        Assert.Multiple(async () =>
        {
            Assert.That(partial.MaxFaultTime, Is.EqualTo(6.0f), "P is the new fault time");
            Assert.That(partial.MaxTempExcursion, Is.EqualTo(12.0f), "and the excursion is the heater's own");
            Assert.That(partial.MaxBadTemperatureCount, Is.EqualTo(2), "as is the bad reading count");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]!.MaxTempExcursion),
                        Is.EqualTo(12.0f), "which heat.heaters[2].maxTempExcursion keeps");
        });
    }

    /// <summary>M570 with only H reports the heater's fault detection without asking its board</summary>
    /// <remarks>
    /// Heater::ConfigureFaultDetectionParameters. The regression reference records
    /// <c>Heater 2 allowed excursion 12.0°C, fault trigger time 4.0 seconds, max 2 consecutive bad readings</c>
    /// </remarks>
    [Test]
    public async Task M570ReportsTheFaultDetectionOfAHeater()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig + $"\nM570 H{HeaterNumber} P4 T12 R2");

        string report = await bench.Host.ExecuteCodeAsync($"M570 H{HeaterNumber}");
        Assert.Multiple(() =>
        {
            Assert.That(report, Reply.IsSuccess(
                $"Heater {HeaterNumber} allowed excursion 12.0°C, fault trigger time 4.0 seconds, max 2 consecutive bad readings"));
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "the report is the heater's settings, kept here");
        });
    }

    /// <summary>A heater whose defaults have not been changed reports RepRapFirmware's defaults</summary>
    /// <remarks>
    /// DefaultMaxTempExcursion 15, DefaultMaxHeatingFaultTime 5 and DefaultMaxBadTemperatureCount 3
    /// (CANlib RRF3Common.h); the regression reference's om delta starts from these
    /// </remarks>
    [Test]
    public async Task ANewHeaterReportsTheDefaultFaultDetection()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync($"M570 H{HeaterNumber}"), Reply.IsSuccess(
            $"Heater {HeaterNumber} allowed excursion 15.0°C, fault trigger time 5.0 seconds, max 3 consecutive bad readings"));
    }

    /// <summary>M570 without H is refused</summary>
    /// <remarks>GCodes2.cpp case 570: <c>gb.MustSee('H')</c></remarks>
    [Test]
    public async Task M570WithoutHIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M570 P4"), Reply.IsError(CodeErrors.MissingParameter('H')));
        Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
    }

    /// <summary>M570 for a heater that does not exist is refused</summary>
    /// <remarks>Heat::ConfigureHeaterMonitoring: <c>Heater %u not found</c></remarks>
    [Test]
    public async Task M570RefusesAHeaterThatDoesNotExist()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig);

        Assert.That(await bench.Host.ExecuteCodeAsync("M570 H5 P4"), Reply.IsError("Heater 5 not found"));
        Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
    }

    /// <summary>A value out of range refuses the code, and nothing of it is applied or sent</summary>
    /// <remarks>
    /// Heater::ConfigureFaultDetectionParameters reads P and T with TryGetNonNegativeFValue and R with
    /// TryGetLimitedUIValue below 51
    /// </remarks>
    [TestCase("P-1 T12", 'P', false)]
    [TestCase("P4 T-1", 'T', false)]
    [TestCase("P4 R51", 'R', true)]
    public async Task M570RefusesAValueOutOfRange(string parameters, char letter, bool tooHigh)
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig);

        string reply = await bench.Host.ExecuteCodeAsync($"M570 H{HeaterNumber} {parameters}");
        Heater? heater = await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(tooHigh ? CodeErrors.ParameterTooHigh(letter) : CodeErrors.ParameterTooLow(letter)));
            Assert.That(heater!.MaxHeatingFaultTime, Is.EqualTo(5.0f), "heat.heaters[2] keeps its fault time");
            Assert.That(heater!.MaxTempExcursion, Is.EqualTo(15.0f), "and its excursion");
            Assert.That(heater!.MaxBadReadings, Is.EqualTo(3), "and its bad reading count");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "and the board is told nothing");
        });
    }

    /// <summary>Settings the heater's board refuses are not recorded</summary>
    /// <remarks>
    /// RepRapFirmware reads P, T and R straight into the heater's settings before it sends them to the heater's board,
    /// and keeps them whatever the board answers
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heater.cpp#L493-L504">Heater::ConfigureFaultDetectionParameters</see>).
    /// DSF records only what the board took, so that the object model and the board agree
    /// (rrf-differences.md section 6.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task ARefusedFaultDetectionChangeIsNotRecorded()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig);
        bench.CanMaster.ReportWith<CanMessageSetHeaterFaultDetectionParameters>("Unknown heater 2", CodeResult.Error);

        string reply = await bench.Host.ExecuteCodeAsync($"M570 H{HeaterNumber} P4 T12 R2");
        Heater? heater = await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError("Unknown heater 2"), "the board's refusal is the result");
            Assert.That(heater!.MaxHeatingFaultTime, Is.EqualTo(5.0f), "heat.heaters[2] keeps what the board still has");
            Assert.That(heater!.MaxTempExcursion, Is.EqualTo(15.0f));
            Assert.That(heater!.MaxBadReadings, Is.EqualTo(3));
        });
    }

    /// <summary>
    /// The values a code gives are sent, the ones it leaves out are the heater's own, and the ends of each
    /// range are accepted
    /// </summary>
    /// <remarks>
    /// Heater::ConfigureFaultDetectionParameters reads each parameter over the heater's own value, with P and T
    /// non-negative and R below 51, and RemoteHeater::UpdateFaultDetectionParameters sends all three
    /// </remarks>
    [TestCase("T20", 4.0f, 20.0f, 2u, TestName = "M570 T alone keeps the heater's P and R")]
    [TestCase("R7", 4.0f, 12.0f, 7u, TestName = "M570 R alone keeps the heater's P and T")]
    [TestCase("P0 T0 R0", 0.0f, 0.0f, 0u, TestName = "M570 accepts P0, T0 and R0")]
    [TestCase("R50", 4.0f, 12.0f, 50u, TestName = "M570 accepts R50")]
    public async Task M570SendsWhatItGivesAndTheHeatersOwnValuesForTheRest(string parameters, float faultTime, float excursion,
                                                                           uint badReadings)
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig, $"M570 H{HeaterNumber} P4 T12 R2");

        string reply = await bench.Host.ExecuteCodeAsync($"M570 H{HeaterNumber} {parameters}");
        (byte board, CanMessageSetHeaterFaultDetectionParameters sent) =
            bench.CanMaster.LastCanMessage<CanMessageSetHeaterFaultDetectionParameters>();
        Heater? heater = await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(board, Is.EqualTo(Machines.DriverBoard));
            Assert.That(sent.Heater, Is.EqualTo(HeaterNumber));
            Assert.That(sent.MaxFaultTime, Is.EqualTo(faultTime));
            Assert.That(sent.MaxTempExcursion, Is.EqualTo(excursion));
            Assert.That(sent.MaxBadTemperatureCount, Is.EqualTo(badReadings));
            Assert.That(sent.Version35, Is.True);
            Assert.That(heater!.MaxHeatingFaultTime, Is.EqualTo(faultTime), "heat.heaters[2].maxHeatingFaultTime");
            Assert.That(heater!.MaxTempExcursion, Is.EqualTo(excursion), "heat.heaters[2].maxTempExcursion");
            Assert.That(heater!.MaxBadReadings, Is.EqualTo(badReadings), "heat.heaters[2].maxBadReadings");
        });
    }

    /// <summary>Settings the heater's board takes with a warning are recorded, and the warning is the result</summary>
    /// <remarks>
    /// RemoteHeater::UpdateFaultDetectionParameters returns the board's standard reply, and
    /// Heater::ConfigureFaultDetectionParameters has already kept the new values
    /// </remarks>
    [Test]
    public async Task AFaultDetectionChangeTheBoardWarnsAboutIsRecorded()
    {
        const string warning = "Heater 2 fault detection is not supported";
        await using Bench bench = await Bench.StartAsync(HeatConfig);
        bench.CanMaster.ReportWith<CanMessageSetHeaterFaultDetectionParameters>(warning, CodeResult.Warning);

        string reply = await bench.Host.ExecuteCodeAsync($"M570 H{HeaterNumber} P4 T12 R2");
        Heater? heater = await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsWarning(warning), "the board's warning is the result");
            Assert.That(heater!.MaxHeatingFaultTime, Is.EqualTo(4.0f), "heat.heaters[2].maxHeatingFaultTime");
            Assert.That(heater!.MaxTempExcursion, Is.EqualTo(12.0f), "heat.heaters[2].maxTempExcursion");
            Assert.That(heater!.MaxBadReadings, Is.EqualTo(2), "heat.heaters[2].maxBadReadings");
        });
    }

    /// <summary>A board that never answers fails the code, and nothing of it is recorded</summary>
    /// <remarks>
    /// RepRapFirmware reads P, T and R straight into the heater's settings before it sends them to the heater's board,
    /// and keeps them when the board does not answer
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heater.cpp#L493-L504">Heater::ConfigureFaultDetectionParameters</see>).
    /// DSF reports the timeout and keeps the object model to what the board is known to have, as it does when the
    /// board refuses them (rrf-differences.md section 6.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task AFaultDetectionChangeTheBoardNeverAnswersIsNotRecorded()
    {
        await using Bench bench = await Bench.StartAsync(HeatConfig);
        bench.CanMaster.NeverAnswer<CanMessageSetHeaterFaultDetectionParameters>();

        string reply = await bench.Host.ExecuteCodeAsync($"M570 H{HeaterNumber} P4 T12 R2");
        Heater? heater = await bench.Host.ReadModelAsync(model => model.Heat.Heaters[HeaterNumber]);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.CanResponseTimeout(Machines.DriverBoard,
                                                                           CanMessageType.SetHeaterFaultDetection)));
            Assert.That(heater!.MaxHeatingFaultTime, Is.EqualTo(5.0f), "heat.heaters[2] keeps its fault time");
            Assert.That(heater!.MaxTempExcursion, Is.EqualTo(15.0f), "and its excursion");
            Assert.That(heater!.MaxBadReadings, Is.EqualTo(3), "and its bad reading count");
        });
    }
}
