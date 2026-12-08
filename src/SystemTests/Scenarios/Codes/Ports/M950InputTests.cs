using System.Linq;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Motion;
using DuetControlServer.Ports;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Ports;

/// <summary>M950 J, creating, reporting and deleting a general-purpose input</summary>
[TestFixture]
[GCode("M950")]
public class M950InputTests : BenchFixture
{
    /// <summary>The input the scenarios create</summary>
    private const int InputNumber = 1;

    /// <summary>Shortest interval between two input change reports (in ms), RepRapFirmware's <c>MinimumGpinReportInterval</c></summary>
    private const ushort MinimumGpinReportInterval = 30;

    /// <summary>The handle an input is monitored under: major is the input number, as in RepRapFirmware's <c>GpInputPort::Configure</c></summary>
    private static RemoteInputHandle GpInHandle(int inputNumber)
    {
        RemoteInputHandle handle = default;
        handle.Type = (byte)RemoteInputHandle.TypeGpIn;
        handle.Major = (byte)inputNumber;
        return handle;
    }

    /// <summary>The pin it watches, with the pull-up enabled</summary>
    private static readonly string InputPort = $"^{Expansion.GpioIn(Machines.DriverBoard, 2)}";

    /// <summary>Input 1 on the driver board</summary>
    private static readonly string InputConfig = $"M950 J{InputNumber} C\"{InputPort}\"";

    /// <summary>
    /// M950 J asks the pin's board to watch it under the input's handle, and sensors.gpIn[] takes the
    /// state the board answers with
    /// </summary>
    /// <remarks>
    /// RepRapFirmware reports only an input's value in the object model, not its port
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GPIO/GpInPort.cpp#L29-L34">the input's object model</see>).
    /// DSF records it as <c>sensors.gpIn[].port</c>, because the object model has to hold enough to recreate the
    /// machine (rrf-differences.md section 3). The message to the board and the state taken from its answer are as in
    /// RepRapFirmware
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GPIO/GpInPort.cpp#L143-L159">GpInputPort::Configure</see>):
    /// the regression reference <c>m950-gpio-input</c> records <c>{handle: 8256, minInterval: 30, pinName: "^io2.in",
    /// threshold: 0}</c>, a reply with extra 1, and <c>sensors.gpIn[1].value</c> 1 with <c>sensors.gpIn[0]</c> null
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M950JWatchesThePinOnItsBoard()
    {
        await using Bench bench = await Bench.StartAsync();
        bench.CanMaster.ReportWith<CanMessageCreateInputMonitorV1>(string.Empty, extra: 1);

        string reply = await bench.Host.ExecuteCodeAsync(InputConfig);
        (byte board, CanMessageCreateInputMonitorV1 sent) = bench.CanMaster.LastCanMessage<CanMessageCreateInputMonitorV1>();
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty, "the input is created without comment");
            Assert.That(board, Is.EqualTo(Machines.DriverBoard), "the board the port names watches it");
            Assert.That(sent.Handle.Type, Is.EqualTo(RemoteInputHandle.TypeGpIn), "under a gpIn handle");
            Assert.That(sent.Handle.Major, Is.EqualTo(InputNumber), "whose major is the input number");
            Assert.That(sent.Handle.Minor, Is.Zero);
            Assert.That(sent.Handle.All, Is.EqualTo(GpInHandle(InputNumber).All));
            Assert.That(sent.MinInterval, Is.EqualTo(MinimumGpinReportInterval),
                        "reporting at most every MinimumGpinReportInterval");
            Assert.That(sent.Threshold, Is.Zero, "as a digital input");
            Assert.That(sent.PinNameString, Is.EqualTo("^io2.in"), "the pull-up travels with the pin, the address does not");
        });

        Assert.Multiple(async () =>
        {
            GpInputPort? input = await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[InputNumber]);
            Assert.That(input?.Value, Is.EqualTo(1), "sensors.gpIn[1].value is the state the board answered with");
            Assert.That(input?.Port, Is.EqualTo(InputPort), "and sensors.gpIn[1].port the port (DSF addition)");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[0]), Is.Null,
                        "sensors.gpIn[0] is an empty slot");
        });
    }

    /// <summary>
    /// The board reports the input changing, and sensors.gpIn[].value follows it
    /// </summary>
    [Test]
    public async Task AnInputReportUpdatesTheValue()
    {
        await using Bench bench = await Bench.StartAsync(InputConfig);
        Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn.ElementAtOrDefault(InputNumber)?.Value), Is.Zero,
                    "the input exists, and reads inactive, before the board reports anything");

        bench.CanMaster.InjectInputChange(Machines.DriverBoard, GpInHandle(InputNumber), active: true);
        await bench.Host.WaitForModelAsync(model => model.Sensors.GpIn[InputNumber]!.Value, 1,
                                           $"sensors.gpIn[{InputNumber}].value");
    }

    /// <summary>
    /// M950 J C"nil" stops the board watching the pin and empties sensors.gpIn[], and a report the
    /// board sends afterwards does not bring the input back
    /// </summary>
    /// <remarks>
    /// GpInputPort::Configure deletes the remote handle (CanInterface::DeleteHandle) before it looks at
    /// the new pin name, and with "nil" the port is left unused, which the object model reports as null
    /// </remarks>
    [Test]
    public async Task M950JDeletesAnInputWithCNil()
    {
        const int markerInput = InputNumber + 1;
        await using Bench bench = await Bench.StartAsync(
            InputConfig + $"\nM950 J{markerInput} C\"{Expansion.GpioIn(Machines.DriverBoard, 1)}\"");

        string reply = await bench.Host.ExecuteCodeAsync($"M950 J{InputNumber} C\"nil\"");
        (byte board, CanMessageChangeInputMonitorV1 sent) = bench.CanMaster.LastCanMessage<CanMessageChangeInputMonitorV1>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(board, Is.EqualTo(Machines.DriverBoard), "the board watching the pin is told to stop");
            Assert.That(sent.Action, Is.EqualTo(CanMessageChangeInputMonitorV1.ActionDelete));
            Assert.That(sent.Handle.All, Is.EqualTo(GpInHandle(InputNumber).All));
            Assert.That(bench.CanMaster.CanMessages<CanMessageCreateInputMonitorV1>(), Is.Empty, "and nothing is created");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn.ElementAtOrDefault(InputNumber)),
                        Is.Null, "sensors.gpIn[1] is empty");
        });

        // Reports are applied in order, so once the marker input's report is in, the one before it has been seen
        bench.CanMaster.InjectInputChange(Machines.DriverBoard, GpInHandle(InputNumber), active: true);
        bench.CanMaster.InjectInputChange(Machines.DriverBoard, GpInHandle(markerInput), active: true);
        await bench.Host.WaitForModelAsync(model => model.Sensors.GpIn.ElementAtOrDefault(markerInput)?.Value, 1,
                                           $"sensors.gpIn[{markerInput}].value");
        Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn.ElementAtOrDefault(InputNumber)),
                    Is.Null, "a late report does not bring the input back");
    }

    /// <summary>
    /// A pin the board refuses leaves no input
    /// </summary>
    [Test]
    public async Task ARefusedInputPinLeavesNoInput()
    {
        await using Bench bench = await Bench.StartAsync();
        bench.CanMaster.ReportWith<CanMessageCreateInputMonitorV1>("Pin 1.io2.in is not free", CodeResult.Error);

        string reply = await bench.Host.ExecuteCodeAsync(InputConfig);
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError("is not free"));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn.ElementAtOrDefault(InputNumber)),
                        Is.Null);
        });
    }

    /// <summary>
    /// M950 J with no C asks the board for the pin's name and state, and reports both
    /// </summary>
    /// <remarks>
    /// GpInputPort::Configure sends ChangeInputMonitor with actionReturnPinName and answers
    /// <c>Pin &lt;name&gt;, active: true|false</c>, the state coming from the reply's extra byte
    /// </remarks>
    [Test]
    public async Task M950JReportsThePinAndItsState()
    {
        await using Bench bench = await Bench.StartAsync(InputConfig);
        bench.CanMaster.ReportWith<CanMessageChangeInputMonitorV1>("1.io2.in, pullup enabled", extra: 1);

        string reply = await bench.Host.ExecuteCodeAsync($"M950 J{InputNumber}");
        (_, CanMessageChangeInputMonitorV1 sent) = bench.CanMaster.LastCanMessage<CanMessageChangeInputMonitorV1>();
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsSuccess("Pin 1.io2.in, pullup enabled, active: true"));
            Assert.That(sent.Action, Is.EqualTo(CanMessageChangeInputMonitorV1.ActionReturnPinName));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[InputNumber]!.Value), Is.EqualTo(1),
                        "and sensors.gpIn[1].value takes the state the board answered with");
        });
    }

    /// <summary>An input with no pin is reported without asking any board</summary>
    [Test]
    public async Task AnInputWithNoPinIsReportedAsSuch()
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync("M950 J3");
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsSuccess("active: false"));
            Assert.That(bench.CanMaster.CanMessages<CanMessageChangeInputMonitorV1>(), Is.Empty);
        });
    }

    /// <summary>An input number past MaxGpInPorts is refused before the port is looked at</summary>
    /// <remarks>Platform::ConfigurePort: <c>GetLimitedUIValue('J', MaxGpInPorts)</c></remarks>
    [Test]
    public async Task M950RefusesAnInputNumberPastTheLimit()
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync($"M950 J{GpioManager.MaxGpInPorts} C\"{InputPort}\"");
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(bench.CanMaster.CanMessages<CanMessageCreateInputMonitorV1>(), Is.Empty);
        });
    }

    /// <summary>
    /// M950 J C"probe0" creates a virtual input that follows Z probe 0's triggered state, with no pin
    /// and no board
    /// </summary>
    /// <remarks>
    /// GpInputPort::Configure (RRF 3.7) recognises "probeN", "fmN.switch" and "fmN.motion" before it
    /// looks for a pin, and GpInputPort::GetState reads the probe or filament monitor
    /// </remarks>
    [Test]
    public async Task M950JCreatesAVirtualInputFollowingAProbe()
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync($"M950 J{InputNumber} C\"probe0\"");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty, "a virtual input needs no board");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn.ElementAtOrDefault(InputNumber)),
                        Is.Not.Null, "and appears in sensors.gpIn[]");
            Assert.That(bench.CanMaster.CanMessages<CanMessageCreateInputMonitorV1>(), Is.Empty);
        });
    }

    /// <summary>Z probe 0, watching a pin on the driver board</summary>
    private static readonly string ProbeConfig = $"M558 K0 P8 C\"{Expansion.GpioIn(Machines.DriverBoard, 3)}\" F300 H5";

    /// <summary>
    /// A virtual input follows its probe's triggered state, inverted by a '!' in front of its name, and
    /// reports it
    /// </summary>
    /// <remarks>
    /// GpInputPort::GetState reads ZProbe::Stopped for a probe source and inverts it with sourceInvert;
    /// GpInputPort::Configure reports it as <c>Pin [!]probeN, active: true|false</c>
    /// </remarks>
    [Test]
    public async Task AVirtualInputFollowsItsProbe()
    {
        await using Bench bench = await Bench.StartAsync(ProbeConfig + $"\nM950 J{InputNumber} C\"probe0\"\nM950 J2 C\"!probe0\"");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[InputNumber]!.Value), Is.Zero,
                        "the probe is not triggered, so neither is the input");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[2]!.Value), Is.EqualTo(1),
                        "and the inverted input is");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[InputNumber]!.Port), Is.EqualTo("probe0"),
                        "sensors.gpIn[1].port records what the input follows (DSF addition)");
        });

        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteProbes.HandleFor(0), active: true);
        await bench.Host.WaitForModelAsync(model => model.Sensors.GpIn[InputNumber]!.Value, 1, $"sensors.gpIn[{InputNumber}].value");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[2]!.Value), Is.Zero,
                        "the inverted input goes inactive");
            Assert.That(await bench.Host.ExecuteCodeAsync($"M950 J{InputNumber}"), Reply.IsSuccess("Pin probe0, active: true"));
            Assert.That(await bench.Host.ExecuteCodeAsync("M950 J2"), Reply.IsSuccess("Pin !probe0, active: false"));
            Assert.That(bench.CanMaster.CanMessages<CanMessageChangeInputMonitorV1>(), Is.Empty,
                        "a virtual input's report asks no board");
        });
    }

    /// <summary>The threshold of the analog probe the scenarios set with G31 P</summary>
    private const int AnalogThreshold = 500;

    /// <summary>
    /// A virtual input follows an analog probe's reading across its threshold, and the threshold as G31
    /// moves it
    /// </summary>
    /// <remarks>
    /// GpInputPort::GetState reads ZProbe::Stopped live, which compares the probe's latest reading
    /// with its threshold (targetAdcValue, set by G31 P). An analog probe's reading comes in the
    /// board's status reports
    /// </remarks>
    [Test]
    public async Task AVirtualInputFollowsAnAnalogProbesReadingAndThreshold()
    {
        await using Bench bench = await Bench.StartAsync(
            $"M558 K0 P1 C\"{Expansion.GpioIn(Machines.DriverBoard, 3)}\" F300 H5\nG31 K0 P{AnalogThreshold}\nM950 J{InputNumber} C\"probe0\"");
        Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[InputNumber]!.Value), Is.Zero,
                    "the probe reads below its threshold");

        bench.CanMaster.InjectBoardStatus(Machines.DriverBoard, analogReadings: [(RemoteProbes.HandleFor(0), AnalogThreshold + 100)]);
        await bench.Host.WaitForModelAsync(model => model.Sensors.Probes[0]!.Value[0], AnalogThreshold + 100, "sensors.probes[0].value[0]");
        Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[InputNumber]!.Value), Is.EqualTo(1),
                    "a reading above the threshold makes the input active");

        Assert.That(await bench.Host.ExecuteCodeAsync($"G31 K0 P{AnalogThreshold + 200}"), Reply.IsEmpty);
        Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[InputNumber]!.Value), Is.Zero,
                    "raising the threshold above the reading makes it inactive again");
    }

    /// <summary>
    /// A change the board reports while M950 J is creating the input is not lost
    /// </summary>
    /// <remarks>
    /// The board starts watching the pin when it answers the create request with the state it read
    /// (InputMonitor::Create), and reports every change after that, so a report that arrives before
    /// the input is recorded is newer than the answer
    /// </remarks>
    [Test]
    public async Task AChangeReportedWhileTheInputIsCreatedIsKept()
    {
        await using Bench bench = await Bench.StartAsync();
        bench.CanMaster.ReportChangeBeforeAnsweringCreate(Machines.DriverBoard, GpInHandle(InputNumber), active: true);

        Assert.That(await bench.Host.ExecuteCodeAsync(InputConfig), Reply.IsEmpty);
        await bench.Host.WaitForModelAsync(model => model.Sensors.GpIn.ElementAtOrDefault(InputNumber)?.Value, (float?)1,
                                           $"sensors.gpIn[{InputNumber}].value");
    }

    /// <summary>A name that starts like a virtual input's and does not end like one is refused</summary>
    /// <remarks>
    /// GpInputPort::Configure checks the probe number against MaxZProbes (8 on Duet 3, CANlib
    /// Duet3Common.h) and the extruder and suffix of a filament monitor
    /// </remarks>
    [TestCase("probe8", "Invalid Z probe input name")]
    [TestCase("probe9", "Invalid Z probe input name")]
    [TestCase("probe0x", "Invalid Z probe input name")]
    [TestCase("fm0.foo", "Invalid filament monitor input name")]
    [TestCase("fm99.switch", "Invalid filament monitor input name")]
    public async Task AnInvalidVirtualInputNameIsRefused(string port, string error)
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync($"M950 J{InputNumber} C\"{port}\"");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError(error));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn.ElementAtOrDefault(InputNumber)), Is.Null);
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty);
        });
    }

    /// <summary>
    /// M950 J with a new pin stops the board watching the old one before it asks for the new one
    /// </summary>
    /// <remarks>GpInputPort::Configure, "Remove any existing assignment", through CanInterface::DeleteHandle</remarks>
    [Test]
    public async Task M950JMovesAnInputReleasingTheOldPinFirst()
    {
        await using Bench bench = await Bench.StartAsync(InputConfig);

        string reply = await bench.Host.ExecuteCodeAsync($"M950 J{InputNumber} C\"{Expansion.GpioIn(Machines.DriverBoard, 4)}\"");
        var released = bench.CanMaster.CanMessages<CanMessageChangeInputMonitorV1>();
        var created = bench.CanMaster.CanMessages<CanMessageCreateInputMonitorV1>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(released, Has.Count.EqualTo(1), "the old handle is deleted");
            Assert.That(released[0].Message.Action, Is.EqualTo(CanMessageChangeInputMonitorV1.ActionDelete));
            Assert.That(released[0].Message.Handle.All, Is.EqualTo(GpInHandle(InputNumber).All));
            Assert.That(created, Has.Count.EqualTo(1), "and the new pin watched under the same handle");
            Assert.That(created[0].Message.PinNameString, Is.EqualTo("io4.in"));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[InputNumber]!.Port),
                        Is.EqualTo(Expansion.GpioIn(Machines.DriverBoard, 4)));
        });
    }

    /// <summary>
    /// A board that answers M950 J with a warning still watches the pin, so the input is created and
    /// the warning passed on
    /// </summary>
    /// <remarks>
    /// When the board takes the pin but answers with a warning, RepRapFirmware passes the warning on but does not
    /// create the input, so <c>sensors.gpIn[1]</c> stays null while the board goes on watching the pin
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GPIO/GpInPort.cpp#L145-L159">GpInputPort::Configure</see>).
    /// A heater whose board warns is kept
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heat.cpp#L580-L590">M950 H</see>),
    /// so DSF creates the input too and passes the warning on (rrf-differences.md section 6.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task ABoardWarningStillCreatesTheInput()
    {
        const string warning = "Pin io2.in has no pull-up";
        await using Bench bench = await Bench.StartAsync();
        bench.CanMaster.ReportWith<CanMessageCreateInputMonitorV1>(warning, CodeResult.Warning);

        string reply = await bench.Host.ExecuteCodeAsync(InputConfig);
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsWarning(warning));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn.ElementAtOrDefault(InputNumber)?.Port),
                        Is.EqualTo(InputPort), "sensors.gpIn[1] is created");
        });
    }

    /// <summary>
    /// A board that will not stop watching the old pin is a warning, and the input still moves to its new pin
    /// </summary>
    /// <remarks>
    /// When the board that held the old pin will not stop watching it, RepRapFirmware reports that in a separate
    /// message, an error if the board answered with an error, and goes on to the new pin
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GPIO/GpInPort.cpp#L82-L96">GpInputPort::Configure</see>).
    /// For an output it reports the same failure as a warning whatever the board said
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GPIO/GpOutPort.cpp#L75-L89">GpOutputPort::Configure</see>).
    /// DSF treats the input as the output and adds the board's message to the reply as a warning
    /// (rrf-differences.md section 6.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task ABoardRefusingToReleaseTheOldPinIsAWarning()
    {
        const string refusal = "Handle not found";
        await using Bench bench = await Bench.StartAsync(InputConfig);
        bench.CanMaster.ReportWith<CanMessageChangeInputMonitorV1>(refusal, CodeResult.Error);

        string reply = await bench.Host.ExecuteCodeAsync($"M950 J{InputNumber} C\"{Expansion.GpioIn(Machines.DriverBoard, 4)}\"");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsWarning(refusal));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[InputNumber]!.Port),
                        Is.EqualTo(Expansion.GpioIn(Machines.DriverBoard, 4)), "sensors.gpIn[1] is on its new pin");
        });
    }

    /// <summary>
    /// A virtual input may follow any of the Z probes a Duet 3 has, probe4 to probe7 included
    /// </summary>
    /// <remarks>
    /// GpInputPort::Configure accepts a probe number below MaxZProbes, which is 8 on Duet 3 (CANlib
    /// Duet3Common.h); a probe that is not configured reads inactive (GpInputPort::GetState)
    /// </remarks>
    [TestCase("probe4")]
    [TestCase("probe7")]
    [Category("KnownGap")]
    public async Task M950JAcceptsEveryProbeNumber(string port)
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync($"M950 J{InputNumber} C\"{port}\"");
        GpInputPort? input = await bench.Host.ReadModelAsync(model => model.Sensors.GpIn.ElementAtOrDefault(InputNumber));
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty, "the probe number is below MaxZProbes");
            Assert.That(input?.Port, Is.EqualTo(port), "sensors.gpIn[1] follows the probe");
            Assert.That(input?.Value, Is.Zero, "which is not configured, so it reads inactive");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "and no board is asked");
        });
    }

    /// <summary>The extruder the filament monitor scenarios watch</summary>
    private const int MonitoredExtruder = 0;

    /// <summary>Extruder 0 on the driver board</summary>
    private static readonly string ExtruderConfig = $"M584 E{Expansion.Driver(Machines.DriverBoard, Machines.EDriver)}";

    /// <summary>A simple filament switch on one of the driver board's pins, monitoring extruder 0</summary>
    private static readonly string FilamentMonitorConfig =
        $"M591 D{MonitoredExtruder} P1 C\"{Expansion.GpioIn(Machines.DriverBoard, 3)}\" S1";

    /// <summary>Report the extruder's filament monitor as its board does</summary>
    private static void InjectFilamentStatus(Bench bench, bool present, bool motion)
    {
        CanMessageFilamentMonitorsStatusV2 status = default;
        status.DriversReported = 1 << Machines.EDriver;
        status.Data[0].FilamentPresentValid = true;
        status.Data[0].FilamentPresent = present;
        status.Data[0].MotionDetected = motion;
        status.Data[0].Status = FilamentMonitorStatus.Ok;
        byte[] payload = new byte[status.GetActualDataLength()];
        CanMessageSerializer.Serialize(in status, payload);
        bench.CanMaster.InjectCanResponse(DuetControlServer.Link.LinkInterface.UnsolicitedTxToken,
                                          (ushort)CanMessageType.FilamentMonitorsStatusReportV2, Machines.DriverBoard, payload);
    }

    /// <summary>
    /// A virtual input named fmN.switch follows whether its filament monitor sees filament, and one
    /// named fmN.motion whether it sees the filament move, as the monitor's board reports them
    /// </summary>
    /// <remarks>
    /// GpInputPort::GetState reads FilamentMonitor::GetVirtualInputState, the LiveInputPresent or
    /// LiveInputMotion bit that FilamentMonitor::Spin takes from IsFilamentPresent and IsMotionDetected;
    /// for a monitor on an expansion board those come from its FilamentMonitorsStatusV2 report
    /// (FilamentMonitor::UpdateRemoteFilamentStatus). GpInputPort::Configure reports the input as
    /// <c>Pin fmN.switch, active: true|false</c>
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AVirtualInputFollowsItsFilamentMonitor()
    {
        const int switchInput = InputNumber, motionInput = InputNumber + 1;
        await using Bench bench = await Bench.StartAsync(ExtruderConfig);
        Assert.That(await bench.Host.ExecuteCodeAsync(FilamentMonitorConfig), Reply.IsEmpty,
                    "extruder 0 has a filament monitor (M591)");
        Assert.That(await bench.Host.ExecuteCodeAsync($"M950 J{switchInput} C\"fm{MonitoredExtruder}.switch\""), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync($"M950 J{motionInput} C\"fm{MonitoredExtruder}.motion\""), Reply.IsEmpty);

        InjectFilamentStatus(bench, present: true, motion: false);
        await bench.Host.WaitForModelAsync(model => model.Sensors.GpIn.ElementAtOrDefault(switchInput)?.Value, (float?)1,
                                           $"sensors.gpIn[{switchInput}].value");
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[motionInput]!.Value), Is.Zero,
                        "the motion input is inactive while the filament does not move");
            Assert.That(await bench.Host.ExecuteCodeAsync($"M950 J{switchInput}"),
                        Reply.IsSuccess($"Pin fm{MonitoredExtruder}.switch, active: true"));
        });

        InjectFilamentStatus(bench, present: false, motion: true);
        await bench.Host.WaitForModelAsync(model => model.Sensors.GpIn[motionInput]!.Value, 1, $"sensors.gpIn[{motionInput}].value");
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[switchInput]!.Value), Is.Zero,
                        "the switch input goes inactive when the filament runs out");
            Assert.That(await bench.Host.ExecuteCodeAsync($"M950 J{motionInput}"),
                        Reply.IsSuccess($"Pin fm{MonitoredExtruder}.motion, active: true"));
        });
    }

    /// <summary>
    /// A board that refuses to name an input's pin makes its refusal the reply, and the input keeps
    /// the state it had
    /// </summary>
    /// <remarks>
    /// GpInputPort::Configure returns what CanInterface::GetHandlePinName returns when it is not ok,
    /// and GetHandlePinName takes the state only from a reply below error. Duet3Expansion answers a
    /// handle it does not have with <c>Board N does not have input handle hhhh</c> (InputMonitor::Change)
    /// </remarks>
    [Test]
    public async Task ABoardRefusingToNameThePinIsTheReply()
    {
        string refusal = $"Board {Machines.DriverBoard} does not have input handle {GpInHandle(InputNumber).All:x4}";
        await using Bench bench = await Bench.With(InputConfig)
                                             .WithController(c => c.ReportWith<CanMessageCreateInputMonitorV1>(string.Empty, extra: 1))
                                             .StartAsync();
        bench.CanMaster.ReportWith<CanMessageChangeInputMonitorV1>(refusal, CodeResult.Error);

        string reply = await bench.Host.ExecuteCodeAsync($"M950 J{InputNumber}");
        (byte board, CanMessageChangeInputMonitorV1 sent) = bench.CanMaster.LastCanMessage<CanMessageChangeInputMonitorV1>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError(refusal), "the board's refusal is the reply as it is");
            Assert.That(board, Is.EqualTo(Machines.DriverBoard));
            Assert.That(sent.Action, Is.EqualTo(CanMessageChangeInputMonitorV1.ActionReturnPinName));
            Assert.That(sent.Handle.All, Is.EqualTo(GpInHandle(InputNumber).All));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[InputNumber]!.Value), Is.EqualTo(1),
                        "sensors.gpIn[1].value keeps the state the board last gave");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[InputNumber]!.Port), Is.EqualTo(InputPort),
                        "and the input keeps its pin");
        });
    }

    /// <summary>
    /// M950 J moving an input from a pin to a virtual input stops the board watching the pin, and asks
    /// no board to watch anything
    /// </summary>
    /// <remarks>
    /// GpInputPort::Configure deletes the remote handle (CanInterface::DeleteHandle) before it looks at
    /// the new name, and a probe name needs no board
    /// </remarks>
    [Test]
    public async Task M950JMovesAnInputFromAPinToAVirtualInput()
    {
        await using Bench bench = await Bench.StartAsync(InputConfig);

        string reply = await bench.Host.ExecuteCodeAsync($"M950 J{InputNumber} C\"probe0\"");
        var released = bench.CanMaster.CanMessages<CanMessageChangeInputMonitorV1>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(released, Has.Count.EqualTo(1), "the old handle is deleted");
            Assert.That(released[0].Board, Is.EqualTo(Machines.DriverBoard), "on the board that watched the pin");
            Assert.That(released[0].Message.Action, Is.EqualTo(CanMessageChangeInputMonitorV1.ActionDelete));
            Assert.That(released[0].Message.Handle.All, Is.EqualTo(GpInHandle(InputNumber).All));
            Assert.That(bench.CanMaster.CanMessages<CanMessageCreateInputMonitorV1>(), Is.Empty, "and nothing is created");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[InputNumber]!.Port), Is.EqualTo("probe0"),
                        "sensors.gpIn[1] follows the probe");
        });

        bench.CanMaster.ClearCapture();
        Assert.That(await bench.Host.ExecuteCodeAsync($"M950 J{InputNumber} C\"nil\""), Reply.IsEmpty);
        Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "a virtual input has no handle to delete");
    }

    /// <summary>The expansion board an input is moved to</summary>
    private const byte OtherBoard = 2;

    /// <summary>
    /// M950 J moving an input to a pin on another board stops the old board watching its pin and asks
    /// the new board to watch the new one, under the same handle
    /// </summary>
    /// <remarks>
    /// GpInputPort::Configure deletes the handle on boardAddress, then creates it on the board the new
    /// pin names (CanInterface::CreateHandle) and adopts that board's answer as the state
    /// </remarks>
    [Test]
    public async Task M950JMovesAnInputToAnotherBoard()
    {
        await using Bench bench = await Bench.StartAsync(InputConfig);
        bench.CanMaster.ReportWith<CanMessageCreateInputMonitorV1>(string.Empty, extra: 1);

        string newPort = Expansion.GpioIn(OtherBoard, 2);
        string reply = await bench.Host.ExecuteCodeAsync($"M950 J{InputNumber} C\"{newPort}\"");
        var released = bench.CanMaster.CanMessages<CanMessageChangeInputMonitorV1>();
        var created = bench.CanMaster.CanMessages<CanMessageCreateInputMonitorV1>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(released, Has.Count.EqualTo(1), "the old handle is deleted");
            Assert.That(released[0].Board, Is.EqualTo(Machines.DriverBoard), "on the old board");
            Assert.That(released[0].Message.Action, Is.EqualTo(CanMessageChangeInputMonitorV1.ActionDelete));
            Assert.That(released[0].Message.Handle.All, Is.EqualTo(GpInHandle(InputNumber).All));
            Assert.That(created, Has.Count.EqualTo(1), "and the new pin is watched");
            Assert.That(created[0].Board, Is.EqualTo(OtherBoard), "by the new board");
            Assert.That(created[0].Message.Handle.All, Is.EqualTo(GpInHandle(InputNumber).All), "under the same handle");
            Assert.That(created[0].Message.PinNameString, Is.EqualTo("io2.in"));
            Assert.That(created[0].Message.MinInterval, Is.EqualTo(MinimumGpinReportInterval));
            Assert.That(created[0].Message.Threshold, Is.Zero);
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[InputNumber]!.Port), Is.EqualTo(newPort),
                        "sensors.gpIn[1].port names the new board");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.GpIn[InputNumber]!.Value), Is.EqualTo(1),
                        "and sensors.gpIn[1].value is the state the new board answered with");
        });

        bench.CanMaster.InjectInputChange(OtherBoard, GpInHandle(InputNumber), active: false);
        await bench.Host.WaitForModelAsync(model => model.Sensors.GpIn[InputNumber]!.Value, 0,
                                           $"sensors.gpIn[{InputNumber}].value");
    }
}
