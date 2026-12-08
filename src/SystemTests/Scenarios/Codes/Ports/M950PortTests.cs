using System;
using System.Linq;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Fans;
using DuetControlServer.Ports;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using NUnit.Framework;
using static SystemTests.Scenarios.Codes.Fans.FanSetup;

namespace SystemTests.Scenarios.Codes.Ports;

/// <summary>
/// M950 P and S, creating general purpose outputs and servos, and the device letter every M950 needs exactly
/// one of
/// </summary>
[TestFixture]
[GCode("M950")]
public class M950PortTests : BenchFixture
{
    /// <summary>
    /// M950 says which device it creates by the letter it carries, so a code with none of them and a
    /// code with two are both refused, and neither creates anything or reaches a board
    /// </summary>
    /// <remarks>
    /// Platform::ConfigurePort (Platform.cpp) counts the device letters and takes anything but
    /// exactly one as a malformed line. The regression case is
    /// <c>testcases/fans/error-missing-parameters-fans.yaml</c>, whose reference records both
    /// rejections with an empty object-model delta and no CAN traffic: a guard that stopped firing
    /// would mean a malformed config.g line being acted on rather than refused
    /// </remarks>
    [Test]
    public async Task M950WithoutExactlyOneDeviceLetterIsRefused()
    {
        await using Bench bench = await Bench.StartAsync();

        string none = await bench.Host.ExecuteCodeAsync("M950");
        string two = await bench.Host.ExecuteCodeAsync("M950 F0 P0");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(none, Reply.IsError(),
                        "M950 naming no device is an error (Platform.cpp ConfigurePort)");
            Assert.That(two, Reply.IsError(),
                        "M950 naming two devices is the same rejection as naming none (Platform.cpp ConfigurePort)");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Fans.Count), Is.Zero,
                        "neither code added anything to fans[]");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut.Count), Is.Zero,
                        "nor to state.gpOut[]");
        });

        Assert.Multiple(() =>
        {
            Assert.That(bench.CanMaster.CanMessages<CanMessageM950Fan>(), Is.Empty,
                        "and no board was told to claim a fan port");
            Assert.That(bench.CanMaster.CanMessages<CanMessageM950Gpio>(), Is.Empty,
                        "nor an output port");
        });
    }

    /// <summary>
    /// M950 P creates a general-purpose output at the default M42 frequency, off, with its port
    /// recorded
    /// </summary>
    /// <remarks>
    /// RepRapFirmware reports only an output's frequency and PWM in the object model, not its port
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GPIO/GpOutPort.cpp#L31-L38">the output's object model</see>).
    /// DSF records it as <c>state.gpOut[].port</c>, because the object model has to hold enough to recreate the machine
    /// (rrf-differences.md section 3). The rest is as in RepRapFirmware
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GPIO/GpOutPort.cpp#L91-L108">GpOutputPort::Configure</see>):
    /// without <c>Q</c> an output runs at 500 Hz, which is sent to the board with the pin
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M950CreatesGpOutPortWithDefaultFrequency()
    {
        await using Bench bench = await Bench.With($"M950 P0 C\"{Expansion.Out(Machines.DriverBoard, 4)}\"")
                                             .KeepingConfigTraffic()
                                             .StartAsync();

        GpOutputPort? gpOutPort = await bench.Host.ReadModelAsync(model => model.State.GpOut[0]);
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(gpOutPort!.Freq, Is.EqualTo(500),
                        "M950 P0 without Q defaults state.gpOut[0].freq to DefaultPinWritePwmFreq 500 (GpOutPort.cpp Configure)");
            Assert.That(gpOutPort!.Pwm, Is.Zero,
                        "a new output starts with state.gpOut[0].pwm 0");
            Assert.That(gpOutPort!.Port, Is.EqualTo($"{Expansion.Out(Machines.DriverBoard, 4)}"),
                        "M950 P0 C records state.gpOut[0].port (DSF addition, rrf-differences.md section 3)");
        });

        (byte board, CanMessageM950Gpio sent) = bench.CanMaster.LastCanMessage<CanMessageM950Gpio>();
        Assert.Multiple(() =>
        {
            Assert.That(board, Is.EqualTo(Machines.DriverBoard));
            Assert.That(sent.P, Is.EqualTo(0), "P is the port number the board will know it by");
            Assert.That(sent.C, Is.EqualTo("out4"), "C is the pin as the board knows it, address taken off");
            Assert.That(sent.Q, Is.EqualTo(500),
                        "Q states DefaultPinWritePwmFreq rather than leaving the board to default it "
                        + "(GpOutPort.cpp Configure resolves the frequency before it sends anything)");
            Assert.That(sent.S, Is.Zero, "S is the servo flag, and this is a plain output");
        });
    }

    /// <summary>M950 P with Q and no C changes only the frequency of an existing output</summary>
    /// <remarks>GpOutputPort::Configure (GpOutPort.cpp), the frequency-only form</remarks>
    [Test]
    public async Task M950SetsGpOutFrequencyWithoutPort()
    {
        await using Bench bench = await Bench.StartAsync($"M950 P0 C\"{Expansion.Out(Machines.DriverBoard, 4)}\"");

        await bench.Host.ExecuteCodeAsync("M950 P0 Q100");
        Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut[0]!.Freq), Is.EqualTo(100),
                    "M950 P0 Q100 with no C changes state.gpOut[0].freq (GpOutPort.cpp Configure, frequency-only form)");

        (byte board, CanMessageM950Gpio sent) = bench.CanMaster.LastCanMessage<CanMessageM950Gpio>();
        Assert.Multiple(() =>
        {
            Assert.That(board, Is.EqualTo(Machines.DriverBoard));
            Assert.That(sent.P, Is.EqualTo(0), "P names the port being changed");
            Assert.That(sent.Q, Is.EqualTo(100), "Q is the new frequency");
            Assert.That(sent.C, Is.Null,
                        "and no C or S: the frequency-only branch sends those two alone, so the board's port "
                        + "assignment survives (GpOutPort.cpp Configure)");
            Assert.That(sent.S, Is.Null);
        });
    }

    /// <summary>M950 S creates a servo at the 50 Hz refresh frequency</summary>
    /// <remarks>
    /// GpOutputPort::Configure (GpOutPort.cpp): the servo form without Q uses
    /// DefaultServoRefreshFrequency = 50 Hz (RRF3Common.h)
    /// </remarks>
    [Test]
    public async Task M950CreatesServoAtRefreshFrequency()
    {
        await using Bench bench = await Bench.With($"M950 S0 C\"{Expansion.Out(Machines.DriverBoard, 5)}\"")
                                             .KeepingConfigTraffic()
                                             .StartAsync();

        Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut[0]!.Freq), Is.EqualTo(50),
                    "M950 S0 without Q defaults state.gpOut[0].freq to DefaultServoRefreshFrequency 50 (GpOutPort.cpp Configure)");

        (byte board, CanMessageM950Gpio sent) = bench.CanMaster.LastCanMessage<CanMessageM950Gpio>();
        Assert.Multiple(() =>
        {
            Assert.That(board, Is.EqualTo(Machines.DriverBoard));
            Assert.That(sent.S, Is.EqualTo(1),
                        "S reaches the board as the servo flag, which is the whole difference between the two "
                        + "forms of M950 (Platform.cpp ConfigurePort routes both to gpoutPorts[])");
            Assert.That(sent.P, Is.EqualTo(0),
                        "and the servo number travels as P: the board reads P as the port number, so the number "
                        + "in an M950 S cannot be passed through as written");
            Assert.That(sent.Q, Is.EqualTo(50), "Q states DefaultServoRefreshFrequency");
            Assert.That(sent.C, Is.EqualTo("out5"), "with the address taken off, as every port name on the bus is");
        });
    }

    /// <summary>
    /// M950 D configures the MB6HC's second SD slot, which RepRapFirmware refuses on an SBC
    /// </summary>
    /// <remarks>
    /// RepRapFirmware refuses <c>M950 D</c> with "SD card attached to Duet is not supported in SBC mode" when it runs
    /// with an SBC
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Platform/Platform.cpp#L4156-L4166">Platform::ConfigurePort</see>),
    /// and DSF always does (rrf-differences.md section 1). The regression reference <c>m950-sd-slot</c> was recorded on
    /// a standalone board, where the slot is created
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M950DIsRefusedOnAnSbc()
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync($"M950 D1 C\"{Expansion.SpiCs(Machines.DriverBoard, 0)}\"");
        Assert.That(reply, Reply.IsError("not supported in SBC mode"));
    }

    /// <summary>
    /// M950 P C"nil" releases the output's pin on its board and empties state.gpOut[]
    /// </summary>
    /// <remarks>
    /// GpOutputPort::Configure sends P and C"nil" to the board that held the port. The regression
    /// reference m950-gpio-output records <c>{C: "nil", P: 0}</c> answered with success and nothing else
    /// </remarks>
    [Test]
    public async Task M950DeletesAnOutputWithCNil()
    {
        await using Bench bench = await Bench.StartAsync($"M950 P0 C\"{Expansion.Out(Machines.DriverBoard, 4)}\" Q500");

        string reply = await bench.Host.ExecuteCodeAsync("M950 P0 C\"nil\"");
        var sent = bench.CanMaster.CanMessages<CanMessageM950Gpio>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsEmpty, "the delete succeeds");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut.ElementAtOrDefault(0)), Is.Null,
                        "state.gpOut[0] is empty");
            Assert.That(sent, Has.Count.EqualTo(1), "one message, the release");
            Assert.That(sent[0].Board, Is.EqualTo(Machines.DriverBoard), "to the board that held the pin");
            Assert.That(sent[0].Message.P, Is.EqualTo(0));
            Assert.That(sent[0].Message.C, Is.EqualTo("nil"));
            Assert.That(sent[0].Message.Q, Is.Null, "and nothing else");
            Assert.That(sent[0].Message.S, Is.Null);
        });
    }

    /// <summary>
    /// M950 P with a new port releases the old pin before it claims the new one
    /// </summary>
    /// <remarks>GpOutputPort::Configure, "Remove any existing assignment"</remarks>
    [Test]
    public async Task M950MovesAnOutputReleasingTheOldPinFirst()
    {
        await using Bench bench = await Bench.StartAsync($"M950 P0 C\"{Expansion.Out(Machines.DriverBoard, 4)}\"");

        await bench.Host.ExecuteCodeAsync($"M950 P0 C\"{Expansion.Out(Machines.DriverBoard, 5)}\"");
        var sent = bench.CanMaster.CanMessages<CanMessageM950Gpio>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(sent.Select(m => m.Message.C), Is.EqualTo(new[] { "nil", "out5" }),
                        "the old pin is released before the new one is claimed");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut[0]!.Port),
                        Is.EqualTo(Expansion.Out(Machines.DriverBoard, 5)), "state.gpOut[0].port is the new port");
        });
    }

    /// <summary>
    /// A pin that is already in use is refused by its board, and the refused output is not left in
    /// state.gpOut[]
    /// </summary>
    /// <remarks>
    /// The regression reference <c>m950-error-port-in-use</c> records the board's <c>Pin 3.out6 is not free</c> as the
    /// code's error. RepRapFirmware then still reports <c>state.gpOut[5]</c>, with freq 500 and pwm 0, because it
    /// records the output's board before the board answers and does not undo that on a refusal
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GPIO/GpOutPort.cpp#L100-L123">GpOutputPort::Configure</see>).
    /// A heater whose board refuses it is not kept
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heat.cpp#L580-L590">M950 H</see>),
    /// so DSF does not record the refused output either (rrf-differences.md section 6.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task APortThatIsInUseIsRefusedAndNotRecorded()
    {
        await using Bench bench = await Bench.StartAsync($"M950 P4 C\"{Expansion.Out(Machines.DriverBoard, 6)}\"");
        bench.CanMaster.AnswerWith<CanMessageM950Gpio>(message => message.P == 5 && message.C == "out6"
            ? (CodeResult.Error, "Pin 1.out6 is not free")
            : (CodeResult.Ok, string.Empty));

        string reply = await bench.Host.ExecuteCodeAsync($"M950 P5 C\"{Expansion.Out(Machines.DriverBoard, 6)}\"");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError("Pin 1.out6 is not free"),
                        "the board's refusal is the result");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut.ElementAtOrDefault(5)), Is.Null,
                        "and state.gpOut[5] is empty");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut[4]?.Port),
                        Is.EqualTo(Expansion.Out(Machines.DriverBoard, 6)), "while output 4 keeps the pin");
            Assert.That(bench.CanMaster.CanMessages<CanMessageM950Gpio>().Select(m => m.Message.C), Is.EqualTo(new[] { "out6" }),
                        "and nothing is released: output 5 had no pin before, and the board never gave it this one");
        });
    }

    /// <summary>
    /// A board that will not release the old pin is a warning, and the new port is still claimed
    /// </summary>
    /// <remarks>GpOutputPort::Configure reports the failed release as a warning message and carries on</remarks>
    [Test]
    public async Task AFailedReleaseIsAWarning()
    {
        await using Bench bench = await Bench.StartAsync($"M950 P0 C\"{Expansion.Out(Machines.DriverBoard, 4)}\"");
        bench.CanMaster.AnswerWith<CanMessageM950Gpio>(message => message.C == "nil"
            ? (CodeResult.Error, "Port 0 not found")
            : (CodeResult.Ok, string.Empty));

        string reply = await bench.Host.ExecuteCodeAsync($"M950 P0 C\"{Expansion.Out(Machines.DriverBoard, 5)}\"");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsWarning("Port 0 not found"));
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut[0]!.Port),
                        Is.EqualTo(Expansion.Out(Machines.DriverBoard, 5)), "and the new port is still claimed");
        });
    }

    /// <summary>
    /// M950 P with no C or Q asks the output's board to report it and answers with what it says
    /// </summary>
    /// <remarks>
    /// GpOutputPort::Configure sends P alone. The regression reference m950-report-port records the
    /// board's <c>GPIO/servo port 3 pin 3.out5 frequency 500Hz</c> as the reply
    /// </remarks>
    [Test]
    public async Task M950AsksTheBoardToReportAnOutput()
    {
        const string report = "GPIO/servo port 3 pin 1.out5 frequency 500Hz";
        await using Bench bench = await Bench.StartAsync($"M950 P3 C\"{Expansion.Out(Machines.DriverBoard, 5)}\" Q500");
        bench.CanMaster.ReportWith<CanMessageM950Gpio>(report);

        string reply = await bench.Host.ExecuteCodeAsync("M950 P3");
        (byte board, CanMessageM950Gpio query) = bench.CanMaster.LastCanMessage<CanMessageM950Gpio>();
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsSuccess(report), "the board's report is the reply");
            Assert.That(board, Is.EqualTo(Machines.DriverBoard));
            Assert.That(query.P, Is.EqualTo(3), "the query names the port");
            Assert.That(query.C, Is.Null, "and nothing else");
            Assert.That(query.Q, Is.Null);
            Assert.That(query.S, Is.Null);
        });
    }

    /// <summary>
    /// An output with no pin is reported as having none, without asking any board
    /// </summary>
    /// <remarks>GpOutputPort::Configure, the local branch: <c>GPIO/servo port 7</c> and IoPort's <c>has no pin</c></remarks>
    [Test]
    public async Task AnOutputWithNoPinIsReportedAsSuch()
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync("M950 P7");
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsSuccess("GPIO/servo port 7 has no pin"));
            Assert.That(bench.CanMaster.CanMessages<CanMessageM950Gpio>(), Is.Empty);
        });
    }

    /// <summary>
    /// M950 P Q for an output with no pin is accepted and changes nothing
    /// </summary>
    /// <remarks>GpOutputPort::Configure, the frequency-only form on a local port, which answers ok</remarks>
    [Test]
    public async Task M950QForAnOutputWithNoPinChangesNothing()
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync("M950 P7 Q100");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut.Count), Is.Zero);
            Assert.That(bench.CanMaster.CanMessages<CanMessageM950Gpio>(), Is.Empty);
        });
    }

    /// <summary>
    /// A frequency change the board refuses is not recorded
    /// </summary>
    /// <remarks>GpOutputPort::Configure sets the frequency only when the board's reply Succeeded</remarks>
    [Test]
    public async Task ARefusedOutputFrequencyChangeIsNotRecorded()
    {
        await using Bench bench = await Bench.StartAsync($"M950 P0 C\"{Expansion.Out(Machines.DriverBoard, 4)}\"");
        bench.CanMaster.ReportWith<CanMessageM950Gpio>("Frequency out of range", CodeResult.Error);

        string reply = await bench.Host.ExecuteCodeAsync("M950 P0 Q100");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut[0]!.Freq), Is.EqualTo(500),
                        "state.gpOut[0].freq keeps what the board still has");
        });
    }

    /// <summary>
    /// An output or servo number past MaxGpOutPorts is refused before the port is looked at
    /// </summary>
    /// <remarks>Platform::ConfigurePort: <c>GetLimitedUIValue('P', MaxGpOutPorts)</c>, and the same for S</remarks>
    [TestCase('P')]
    [TestCase('S')]
    public async Task M950RefusesAnOutputNumberPastTheLimit(char letter)
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync(
            $"M950 {letter}{GpioManager.MaxGpOutPorts} C\"{Expansion.Out(Machines.DriverBoard, 4)}\"");
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(bench.CanMaster.CanMessages<CanMessageM950Gpio>(), Is.Empty);
        });
    }

    /// <summary>
    /// M950 P or S with C and Q creates the output at the frequency Q gives, on its board and in
    /// state.gpOut[].freq
    /// </summary>
    /// <remarks>
    /// GpOutputPort::Configure (GpOutPort.cpp): a seen Q replaces the default for either form, and the
    /// board is sent P, Q, S and C
    /// </remarks>
    [TestCase('P', false)]
    [TestCase('S', true)]
    public async Task M950CreatesAnOutputAtTheFrequencyQGives(char letter, bool isServo)
    {
        const int frequency = 250;
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync(
            $"M950 {letter}2 C\"{Expansion.Out(Machines.DriverBoard, 4)}\" Q{frequency}");
        (byte board, CanMessageM950Gpio sent) = bench.CanMaster.LastCanMessage<CanMessageM950Gpio>();
        GpOutputPort? output = await bench.Host.ReadModelAsync(model => model.State.GpOut[2]);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(board, Is.EqualTo(Machines.DriverBoard));
            Assert.That(sent.P, Is.EqualTo(2));
            Assert.That(sent.C, Is.EqualTo("out4"));
            Assert.That(sent.Q, Is.EqualTo(frequency), "Q replaces the default frequency of either form");
            Assert.That(sent.S, Is.EqualTo(isServo ? 1 : 0));
            Assert.That(output?.Freq, Is.EqualTo(frequency), "state.gpOut[2].freq is the frequency Q gave");
            Assert.That(output?.Servo, Is.EqualTo(isServo));
        });
    }

    /// <summary>
    /// A Q outside the range of a PWM frequency is clamped to it rather than refused, when an output is
    /// created and when its frequency is changed
    /// </summary>
    /// <remarks>
    /// GCodeBuffer::GetPwmFrequency constrains Q to 1..65535, and GpOutputPort::Configure reads Q with
    /// it in both forms
    /// </remarks>
    [TestCase(0u, 1)]
    [TestCase(70000u, 65535)]
    public async Task M950ClampsQToTheRangeOfAPwmFrequency(uint q, int clamped)
    {
        await using Bench bench = await Bench.StartAsync();

        string created = await bench.Host.ExecuteCodeAsync($"M950 P0 C\"{Expansion.Out(Machines.DriverBoard, 4)}\" Q{q}");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(created, Reply.IsEmpty, "a Q out of range is not refused");
            Assert.That(bench.CanMaster.LastCanMessage<CanMessageM950Gpio>().Message.Q, Is.EqualTo(clamped),
                        "the board is sent the clamped frequency");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut[0]!.Freq), Is.EqualTo(clamped),
                        "and state.gpOut[0].freq records it");
        });

        Assert.That(await bench.Host.ExecuteCodeAsync("M950 P0 Q100"), Reply.IsEmpty);
        string changed = await bench.Host.ExecuteCodeAsync($"M950 P0 Q{q}");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(changed, Reply.IsEmpty);
            Assert.That(bench.CanMaster.LastCanMessage<CanMessageM950Gpio>().Message.Q, Is.EqualTo(clamped),
                        "a frequency change is clamped the same way");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut[0]!.Freq), Is.EqualTo(clamped));
        });
    }

    /// <summary>
    /// A board that takes a new output but warns about it has its warning reported, and the output is
    /// created
    /// </summary>
    /// <remarks>
    /// GpOutputPort::Configure records the frequency when the board's reply Succeeded, which a warning
    /// does, and returns the board's result and text
    /// </remarks>
    [Test]
    public async Task ABoardWarningAboutANewOutputIsReportedAndTheOutputCreated()
    {
        const string warning = "out4 is shared with a fan";
        await using Bench bench = await Bench.StartAsync();
        bench.CanMaster.ReportWith<CanMessageM950Gpio>(warning, CodeResult.Warning);

        string reply = await bench.Host.ExecuteCodeAsync($"M950 P0 C\"{Expansion.Out(Machines.DriverBoard, 4)}\"");
        GpOutputPort? output = await bench.Host.ReadModelAsync(model => model.State.GpOut[0]);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsWarning(warning), "the board's warning is the code's result");
            Assert.That(output?.Port, Is.EqualTo(Expansion.Out(Machines.DriverBoard, 4)),
                        "and state.gpOut[0] is created, since a warning is not a refusal");
            Assert.That(output?.Freq, Is.EqualTo(GpOutputPort.DefaultFrequency));
        });
    }

    /// <summary>
    /// A board that refuses to report an output has its error passed on as the reply, and nothing changes
    /// </summary>
    /// <remarks>GpOutputPort::Configure returns the result of the report request as it is</remarks>
    [Test]
    public async Task ABoardErrorToAReportIsTheReply()
    {
        string error = $"Board {Machines.DriverBoard} does not have GPIO/servo port 3";
        await using Bench bench = await Bench.StartAsync($"M950 P3 C\"{Expansion.Out(Machines.DriverBoard, 5)}\"");
        bench.CanMaster.ReportWith<CanMessageM950Gpio>(error, CodeResult.Error);

        string reply = await bench.Host.ExecuteCodeAsync("M950 P3");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsError(error), "the board's error is the reply");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut[3]?.Port),
                        Is.EqualTo(Expansion.Out(Machines.DriverBoard, 5)), "state.gpOut[3] is kept");
        });
    }

    /// <summary>
    /// M950 P with a port on another board releases the pin on the old board and claims the new one on
    /// the new board
    /// </summary>
    /// <remarks>
    /// GpOutputPort::Configure sends P and C"nil" to the board that held the port, then P, Q, S and C to
    /// the board the new port names, at the default frequency when there is no Q
    /// </remarks>
    [Test]
    public async Task M950MovesAnOutputToAnotherBoard()
    {
        await using Bench bench = await Bench.StartAsync($"M950 P0 C\"{Expansion.Out(Machines.DriverBoard, 4)}\" Q200");

        string reply = await bench.Host.ExecuteCodeAsync($"M950 P0 C\"{Expansion.Out(DriversRig.ClosedLoopBoard, 5)}\"");
        var sent = bench.CanMaster.CanMessages<CanMessageM950Gpio>();
        GpOutputPort? output = await bench.Host.ReadModelAsync(model => model.State.GpOut[0]);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(sent, Has.Count.EqualTo(2), "a release and a claim");
            Assert.That(sent[0].Board, Is.EqualTo(Machines.DriverBoard), "the old board releases the pin");
            Assert.That(sent[0].Message.P, Is.EqualTo(0));
            Assert.That(sent[0].Message.C, Is.EqualTo("nil"));
            Assert.That(sent[1].Board, Is.EqualTo(DriversRig.ClosedLoopBoard), "and the new board claims the new one");
            Assert.That(sent[1].Message.P, Is.EqualTo(0));
            Assert.That(sent[1].Message.C, Is.EqualTo("out5"));
            Assert.That(sent[1].Message.Q, Is.EqualTo(GpOutputPort.DefaultFrequency),
                        "at the default frequency, since C without Q resets it");
            Assert.That(sent[1].Message.S, Is.Zero);
            Assert.That(output?.Port, Is.EqualTo(Expansion.Out(DriversRig.ClosedLoopBoard, 5)),
                        "state.gpOut[0].port names the new board");
            Assert.That(output?.Freq, Is.EqualTo(GpOutputPort.DefaultFrequency));
        });
    }

    /// <summary>
    /// An output given the number of a spindle's port does not take the port from the spindle: the
    /// spindle's pin is not released, the board knows the two by different numbers, and M3 drives the
    /// spindle's pin and not the output's
    /// </summary>
    /// <remarks>
    /// RepRapFirmware keeps a spindle's ports in its Spindle (Spindle.cpp) and the outputs in
    /// gpoutPorts[] (Platform.cpp), so M950 P cannot reach a spindle's ports. DSF creates a spindle's
    /// ports as outputs numbered down from the top of state.gpOut[] (rrf-differences.md section 1),
    /// which must not let an M950 P of the same number take them
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnOutputDoesNotTakeASpindlesPort()
    {
        string spindlePort = Expansion.Out(Machines.DriverBoard, 4);
        string outputPort = Expansion.Out(Machines.DriverBoard, 5);
        const int outputNumber = GpioManager.MaxGpOutPorts - 1;
        await using Bench bench = await Bench.StartAsync("M453");

        Assert.That(await bench.Host.ExecuteCodeAsync($"M950 R0 C\"{spindlePort}\""), Reply.IsEmpty);
        int? spindlePwm = bench.CanMaster.LastCanMessage<CanMessageM950Gpio>().Message.P;
        bench.CanMaster.ClearCapture();

        string reply = await bench.Host.ExecuteCodeAsync($"M950 P{outputNumber} C\"{outputPort}\"");
        var sent = bench.CanMaster.CanMessages<CanMessageM950Gpio>();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(sent.Select(m => m.Message.C), Is.EqualTo(new[] { "out5" }),
                        "the output's pin is claimed and nothing of spindle 0's is released");
            Assert.That(sent.Select(m => (int?)m.Message.P), Has.None.EqualTo(spindlePwm),
                        "under a number the board does not already know spindle 0's pin by");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut[outputNumber]?.Port), Is.EqualTo(outputPort),
                        "state.gpOut[] has the output");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Spindles[0]!.Port), Is.EqualTo(spindlePort),
                        "and spindles[0].port is kept");
        });

        int? outputOnBoard = sent.Select(m => (int?)m.Message.P).FirstOrDefault();
        bench.CanMaster.ClearCapture();
        Assert.That(await bench.Host.ExecuteCodeAsync("M3 P0 S5000"), Reply.IsEmpty);
        var writes = bench.CanMaster.CanMessages<CanMessageWriteGpio>();
        Assert.Multiple(() =>
        {
            Assert.That(writes.Select(w => (int?)w.Message.PortNumber), Has.Some.EqualTo(spindlePwm),
                        "M3 drives spindle 0's pin");
            Assert.That(writes.Select(w => (int?)w.Message.PortNumber), Has.None.EqualTo(outputOnBoard),
                        "and not the output's");
        });
    }

    /// <summary>
    /// state.gpOut[].servo says whether the port was created by M950 S or by M950 P, which the board
    /// drives differently and which is needed to create it again
    /// </summary>
    /// <remarks>
    /// RepRapFirmware tells the board whether an output is a servo when <c>M950</c> creates it, but does not keep that
    /// or report it in the object model
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GPIO/GpOutPort.cpp#L31-L38">the output's object model</see>,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GPIO/GpOutPort.cpp#L100-L108">GpOutputPort::Configure</see>).
    /// DSF records it as <c>state.gpOut[].servo</c>, because it is needed to create the output again on a board that
    /// restarts (rrf-differences.md section 3)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task TheObjectModelRecordsWhetherAnOutputIsAServo()
    {
        await using Bench bench = await Bench.StartAsync(
            $"M950 P0 C\"{Expansion.Out(Machines.DriverBoard, 4)}\"\nM950 S1 C\"{Expansion.GpioOut(Machines.DriverBoard, 4)}\"");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut[0]!.Servo), Is.False);
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.GpOut[1]!.Servo), Is.True);
        });
    }
}
