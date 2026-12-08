using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Drivers;

/// <summary>
/// M569.7, the motor brake: the port the board switches with the driver's enable, the delay before the driver
/// is turned off, and the PWM voltage limit
/// </summary>
/// <remarks>
/// RRF CanInterface::ConfigureRemoteDriver case 7 checks the port is on the driver's board and repackages the
/// code; Duet3Expansion's Move::ProcessM569Point7 applies it. What the board took is recorded under
/// <c>boards[].drivers[].config.brake</c> (rrf-differences.md section 3)
/// </remarks>
[TestFixture]
[GCode("M569.7")]
public class M569Point7Tests : BenchFixture
{
    /// <summary>
    /// The port, delay and voltage reach the board and are recorded, and a bare M569.7 P answers with the board's report
    /// </summary>
    /// <remarks>
    /// The messages sent are RepRapFirmware's (<c>m569-7-motor-brake-port.yaml</c>): the port name reaches the
    /// board without its board address, because the port must be on the driver's board. The difference is what
    /// is recorded: RepRapFirmware keeps none of M569.7, and of a remote driver's configuration reports only the
    /// direction and mode
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/StepperDrivers/DriverData.cpp#L35-L37">DriverData</see>).
    /// DSF records the port, delay and voltage under
    /// <c>boards[].drivers[].config.brake</c>, so that a board that reconnects can be given them again
    /// (rrf-differences.md section 3)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M569Point7BindsTheBrakePort()
    {
        const byte board = DriversRig.ClosedLoopBoard;
        string port = Expansion.Out(board, 0);
        string report = $"Driver {DriversRig.ClosedLoopDriver(0)} uses brake port {port} with voltage limited to 12.0 by PWM, brake delay 20ms";
        await using Bench bench = await Bench.With(DriversRig.Config)
                                             .WithController(canMaster => canMaster.ReportWith<CanMessageM569Point7>(
                message => message.C is null && message.V is null && message.S is null ? report : string.Empty)).StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync($"M569.7 P{Expansion.Driver(board, 0)} C\"{port}\" S20"), Reply.IsEmpty,
                    "the board took the binding");

        (byte sentTo, CanMessageM569Point7 sent) = bench.CanMaster.LastCanMessage<CanMessageM569Point7>();
        Assert.Multiple(() =>
        {
            Assert.That(sentTo, Is.EqualTo(board), "the port's board is where the message goes");
            Assert.That(sent.P, Is.EqualTo(0));
            Assert.That(sent.C, Is.EqualTo("out0"), "and the name it carries is local to that board");
            Assert.That(sent.S, Is.EqualTo(20), "S is the brake delay in milliseconds");
            Assert.That(sent.V, Is.Null);
        });

        await bench.Host.ExecuteCodeAsync($"M569.7 P{Expansion.Driver(board, 0)} V12");
        (_, CanMessageM569Point7 limited) = bench.CanMaster.LastCanMessage<CanMessageM569Point7>();
        Assert.That(limited.V, Is.EqualTo(12.0f).Within(1e-3), "V limits the brake voltage by PWM");

        DriverBrake brake = await bench.Host.ReadModelAsync(model => model.FindBoard(board)!.Drivers![0].Config.Brake);
        Assert.Multiple(() =>
        {
            Assert.That(brake.Port, Is.EqualTo(port), "the port is recorded as it was given");
            Assert.That(brake.Delay, Is.EqualTo(20));
            Assert.That(brake.Voltage, Is.EqualTo(12.0f));
        });

        Assert.That(await bench.Host.ExecuteCodeAsync($"M569.7 P{Expansion.Driver(board, 0)}"), Reply.IsSuccess(report),
                    "and a bare M569.7 P answers with the board's report");
        (_, CanMessageM569Point7 query) = bench.CanMaster.LastCanMessage<CanMessageM569Point7>();
        Assert.That(query.Generic.ParamMap, Is.EqualTo(1u), "which carries the driver alone");
    }

    /// <summary>
    /// A port given without S puts the delay back to the board's default
    /// </summary>
    /// <remarks>Duet3Expansion Move::ProcessM569Point7 sets the delay to DefaultDelayAfterBrakeOn whenever C is given</remarks>
    [Test]
    public async Task M569Point7PortWithoutDelayRestoresTheDefaultDelay()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;

        await bench.Host.ExecuteCodeAsync($"M569.7 P{Expansion.Driver(board, 0)} C\"{Expansion.Out(board, 0)}\" S20");
        await bench.Host.ExecuteCodeAsync($"M569.7 P{Expansion.Driver(board, 0)} C\"{Expansion.Out(board, 1)}\"");

        DriverBrake brake = await bench.Host.ReadModelAsync(model => model.FindBoard(board)!.Drivers![0].Config.Brake);
        Assert.Multiple(() =>
        {
            Assert.That(brake.Port, Is.EqualTo(Expansion.Out(board, 1)));
            Assert.That(brake.Delay, Is.Null, "the delay is the board's default again");
        });
    }

    /// <summary>
    /// C"nil" releases the port, which reaches the board as the literal name and leaves the driver without a brake
    /// </summary>
    /// <remarks>
    /// <c>m569-7-motor-brake-port.yaml</c> teardown: a port left bound to a brake is switched by every enable and
    /// disable after it, so releasing it has to work
    /// </remarks>
    [Test]
    public async Task M569Point7NilReleasesTheBrakePort()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;

        await bench.Host.ExecuteCodeAsync($"M569.7 P{Expansion.Driver(board, 0)} C\"{Expansion.Out(board, 0)}\" V12");
        await bench.Host.ExecuteCodeAsync($"M569.7 P{Expansion.Driver(board, 0)} C\"nil\"");

        (_, CanMessageM569Point7 sent) = bench.CanMaster.LastCanMessage<CanMessageM569Point7>();
        Assert.That(sent.C, Is.EqualTo("nil"), "\"nil\" is a name the board reads, not an empty port");

        DriverBrake brake = await bench.Host.ReadModelAsync(model => model.FindBoard(board)!.Drivers![0].Config.Brake);
        Assert.Multiple(() =>
        {
            Assert.That(brake.Port, Is.Null, "the driver has no brake");
            Assert.That(brake.Voltage, Is.EqualTo(12.0f), "while the voltage limit stays, as it does on the board");
        });
    }

    /// <summary>
    /// A port on another board is refused before anything is sent, because the driver's board is what switches it
    /// </summary>
    /// <remarks>RRF CanInterface.cpp ConfigureRemoteDriver case 7</remarks>
    [Test]
    public async Task M569Point7PortOnAnotherBoardIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);

        string reply = await bench.Host.ExecuteCodeAsync(
            $"M569.7 P{DriversRig.ClosedLoopDriver(0)} C\"{Expansion.Out(DriversRig.MainDriverBoard, 0)}\" S20");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("Brake port must be on same board as driver"));
            Assert.That(bench.CanMaster.CanMessages<CanMessageM569Point7>(), Is.Empty);
            Assert.That(await bench.Host.ReadModelAsync(model => model.FindBoard(DriversRig.ClosedLoopBoard)!.Drivers![0].Config.Brake.Port),
                        Is.Null);
        });
    }

    /// <summary>M569.7 does not wait for the machine to stop</summary>
    /// <remarks>RRF CanInterface::ConfigureRemoteDriver case 7 sends the code at once</remarks>
    [Test]
    public async Task M569Point7DoesNotWaitForStandstill()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(DriversRig.Config).SteppedBy(timeline).StartAsync();

        (bool answered, string reply) = await bench.RunWhileAMoveIsQueuedAsync(
            timeline, $"M569.7 P{DriversRig.ClosedLoopDriver(0)} C\"{Expansion.Out(DriversRig.ClosedLoopBoard, 0)}\" S20");
        Assert.That(answered, Is.True, "M569.7 answers without waiting for the X move");
        Assert.That(reply, Reply.IsEmpty);
    }

    /// <summary>Ports that start with an inversion or pull-up modifier and name another board, and the name the driver's board is sent</summary>
    private static readonly object[] ModifiedPortsOnAnotherBoard =
    [
        new object[] { $"!{Expansion.Out(DriversRig.MainDriverBoard, 3)}", "!out3" },
        new object[] { $"^{Expansion.Out(DriversRig.MainDriverBoard, 3)}", "^out3" },
    ];

    /// <summary>
    /// A port whose board address follows a modifier is not checked against the driver's board, and reaches that board
    /// with the address taken off and the modifier kept
    /// </summary>
    /// <remarks>
    /// RRF CanInterface::ConfigureRemoteDriver case 7 checks the board only when the port starts with a digit, and
    /// CanMessageGenericConstructor::PopulateFromCommand takes the address off a reduced string with IoPort::RemoveBoardAddress
    /// </remarks>
    [TestCaseSource(nameof(ModifiedPortsOnAnotherBoard))]
    public async Task M569Point7PassesAModifiedPortOnAnotherBoard(string port, string sentName)
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);

        string reply = await bench.Host.ExecuteCodeAsync($"M569.7 P{DriversRig.ClosedLoopDriver(0)} C\"{port}\"");

        (byte sentTo, CanMessageM569Point7 sent) = bench.CanMaster.LastCanMessage<CanMessageM569Point7>();
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty, "the board took it");
            Assert.That(sentTo, Is.EqualTo(DriversRig.ClosedLoopBoard), "the driver's board is sent it");
            Assert.That(sent.C, Is.EqualTo(sentName));
            Assert.That(await bench.Host.ReadModelAsync(model => model.FindBoard(DriversRig.ClosedLoopBoard)!.Drivers![0].Config.Brake.Port),
                        Is.EqualTo(port), "and the port is recorded as it was given");
        });
    }

    /// <summary>
    /// A delay longer than the message can carry is sent as the longest it can, and that is what the board takes
    /// </summary>
    /// <remarks>
    /// CANlib M569Point7Params carries S as UINT16_PARAM, which RRF CanMessageGenericConstructor::PopulateFromCommand
    /// limits to 65535 rather than refusing
    /// </remarks>
    [Test]
    public async Task M569Point7LimitsALongDelayToWhatTheMessageCarries()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;

        string reply = await bench.Host.ExecuteCodeAsync($"M569.7 P{Expansion.Driver(board, 0)} C\"{Expansion.Out(board, 0)}\" S70000");

        Assert.That(reply, Reply.IsEmpty, "the board took it");
        (_, CanMessageM569Point7 sent) = bench.CanMaster.LastCanMessage<CanMessageM569Point7>();
        Assert.Multiple(async () =>
        {
            Assert.That(sent.S, Is.EqualTo(ushort.MaxValue));
            Assert.That(await bench.Host.ReadModelAsync(model => model.FindBoard(board)!.Drivers![0].Config.Brake.Delay),
                        Is.EqualTo(ushort.MaxValue), "and the delay the board took is recorded");
        });
    }

    /// <summary>S without C changes the delay alone, and the port stays bound</summary>
    /// <remarks>Duet3Expansion Move::ProcessM569Point7 sets the delay from S whether or not C is given</remarks>
    [Test]
    public async Task M569Point7DelayWithoutPortKeepsThePort()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;
        string port = Expansion.Out(board, 0);

        await bench.Host.ExecuteCodeAsync($"M569.7 P{Expansion.Driver(board, 0)} C\"{port}\" S20");
        Assert.That(await bench.Host.ExecuteCodeAsync($"M569.7 P{Expansion.Driver(board, 0)} S50"), Reply.IsEmpty);

        (_, CanMessageM569Point7 sent) = bench.CanMaster.LastCanMessage<CanMessageM569Point7>();
        DriverBrake brake = await bench.Host.ReadModelAsync(model => model.FindBoard(board)!.Drivers![0].Config.Brake);
        Assert.Multiple(() =>
        {
            Assert.That(sent.C, Is.Null, "no port is sent");
            Assert.That(sent.S, Is.EqualTo(50));
            Assert.That(brake.Port, Is.EqualTo(port), "the port stays bound");
            Assert.That(brake.Delay, Is.EqualTo(50));
        });
    }

    /// <summary>
    /// What the board refuses comes back as an error, and nothing of the refused code is recorded
    /// </summary>
    /// <remarks>Duet3Expansion Move::ProcessM569Point7: a port it cannot take, and a voltage on a board without brake PWM</remarks>
    [TestCase("C\"out9\"", "Port out9 does not exist")]
    [TestCase("V12", "Brake PWM not supported by this board")]
    public async Task M569Point7ReportsTheBoardsRefusal(string parameters, string refusal)
    {
        await using Bench bench = await Bench.With(DriversRig.Config)
                                             .WithController(canMaster => canMaster.ReportWith<CanMessageM569Point7>(refusal, CodeResult.Error))
                                             .StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync($"M569.7 P{DriversRig.MainDriver(2)} {parameters}");

        DriverBrake brake = await bench.Host.ReadModelAsync(model => model.FindBoard(DriversRig.MainDriverBoard)!.Drivers![2].Config.Brake);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(refusal));
            Assert.That(brake.Port, Is.Null);
            Assert.That(brake.Voltage, Is.Null);
        });
    }

    /// <summary>
    /// M569.7 without P is refused before anything reaches the bus
    /// </summary>
    /// <remarks>RRF GCodes3.cpp ConfigureDriver <c>gb.MustSee('P')</c></remarks>
    [Test]
    public async Task M569Point7WithoutPIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);

        Assert.That(await bench.Host.ExecuteCodeAsync("M569.7 S20"), Reply.IsError(CodeErrors.MissingParameter('P')));
        Assert.That(bench.CanMaster.CanMessages<CanMessageM569Point7>(), Is.Empty);
    }
}
