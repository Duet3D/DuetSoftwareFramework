using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes.Handlers;
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Motion;
using DuetControlServer.Motion.Native;
using NUnit.Framework;
using static SystemTests.Scenarios.Codes.Probes.ProbeSetup;

namespace SystemTests.Scenarios.Codes.Probes;

/// <summary>M574, configuring an endstop</summary>
[TestFixture]
[GCode("M574")]
public class M574Tests : BenchFixture
{
    /// <summary>Shortest interval between two reports of a switch (in ms), RepRapFirmware's <c>SwitchEndstop::MinimumSwitchReportInterval</c></summary>
    private const ushort MinimumSwitchReportInterval = 30;

    /// <summary>
    /// M574 X1 S1 P creates a low-end switch endstop: sensors.endstops[0] reports type, highEnd,
    /// triggered and the port, and M574 with no axes reports the configuration
    /// </summary>
    /// <remarks>
    /// RepRapFirmware does not report an endstop's port in the object model
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/Endstop.cpp#L24-L32">the endstop's object model</see>).
    /// DSF records it as <c>sensors.endstops[].port</c>, because the object model has to hold enough to recreate the
    /// machine (rrf-differences.md section 3). The type, <c>highEnd</c>, <c>triggered</c> and the report are as in
    /// RepRapFirmware
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/EndstopsManager.cpp#L491-L515">M574 P</see>,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L235-L264">SwitchEndstop::AppendDetails</see>)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M574ConfiguresLowEndSwitchEndstop()
    {
        await using Bench bench = await StartBenchAsync();

        string reply = await bench.Host.ExecuteCodeAsync(XEndstopLine);
        Assert.That(reply, Reply.IsEmpty, "M574 X1 S1 P was accepted");

        (EndstopType Type, bool HighEnd, bool Triggered, string? Port)? endstop = await bench.Host.ReadModelAsync(
            model => model.Sensors.Endstops.Count > 0 && model.Sensors.Endstops[0] is Endstop e
                ? (e.Type, e.HighEnd, e.Triggered, e.Port)
                : ((EndstopType, bool, bool, string?)?)null);
        Assert.That(endstop, Is.Not.Null, "M574 X1 creates sensors.endstops[0] (RRF EndstopsManager::HandleM574)");
        Assert.Multiple(() =>
        {
            Assert.That(endstop!.Value.Type, Is.EqualTo(EndstopType.InputPin),
                        "M574 S1 sets sensors.endstops[0].type to inputPin (RRF Endstop.cpp OM table)");
            Assert.That(endstop!.Value.HighEnd, Is.False,
                        "M574 X1 sets sensors.endstops[0].highEnd false (RRF Endstop.cpp GetAtHighEnd)");
            Assert.That(endstop!.Value.Triggered, Is.False,
                        "a new endstop starts untriggered (RRF Endstop.cpp Stopped)");
            Assert.That(endstop!.Value.Port, Is.EqualTo(Expansion.GpioIn(Machines.DriverBoard, 0)),
                        "M574 P records sensors.endstops[0].port (rrf-differences.md section 3)");
        });

        string report = await bench.Host.ExecuteCodeAsync("M574");
        Assert.That(report, Reply.IsSuccess("Endstop configuration:"),
                    "M574 with no axes reports the configuration (RRF EndstopsManager::HandleM574)");
        Assert.That(report, Reply.IsSuccess($"X: low end switch connected to pin {Expansion.GpioIn(Machines.DriverBoard, 0)}"),
                    "the report names the position and pin (RRF SwitchEndstop::AppendDetails)");
    }

    /// <summary>
    /// M574 S5 asks for a stall detected from the encoder position error rather than from StallGuard
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 (EndstopsManager.cpp) creates a StallDetectionEndstop
    /// with useEncoder for EndStopType::motorStallEncoder, which GetEndstopType reports back as that
    /// type. The mechanism travels to the board in CanMessageEnableStallEndstop's endstopType field
    /// (CANlib), and a board too old to know the field reads those bits as zero, which is the
    /// StallGuard it would have used anyway
    /// </remarks>
    [Test]
    public async Task M574ConfiguresEncoderStallEndstop()
    {
        await using Bench bench = await StartBenchAsync();

        string reply = await bench.Host.ExecuteCodeAsync("M574 X1 S5");
        Assert.That(reply, Reply.IsEmpty, "M574 X1 S5 was accepted");
        Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[0]!.Type),
                    Is.EqualTo(EndstopType.MotorStallEncoder),
                    "M574 S5 sets sensors.endstops[0].type to motorStallEncoder "
                    + "(RRF StallDetectionEndstop::GetEndstopType)");

        Assert.That(await bench.Host.ExecuteCodeAsync("M574 X1 S6"), Reply.IsError(CodeErrors.InvalidEnumValue<MCodeHandler.RrfEndstopType>('S')),
                    "S6 names no mechanism, so it is refused rather than stored");
    }

    /// <summary>
    /// M574 K names the Z probe that stands in for the endstop, and a number out of range is refused
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 reads K with GetLimitedUIValue against MaxZProbes, which
    /// is issue #1275: it used to take any number, and sensors.endstops[].probe would then point at a
    /// probe that does not exist. K is read whether or not S asked for a probe endstop, as RRF does
    /// </remarks>
    [Test]
    public async Task M574RangeChecksTheProbeNumber()
    {
        await using Bench bench = await StartBenchAsync();

        await bench.Host.ExecuteCodeAsync($"M558 P8 C\"{Expansion.GpioIn(Machines.DriverBoard, 3)}\"");
        string reply = await bench.Host.ExecuteCodeAsync("M574 X1 S2 K0");
        Assert.That(reply, Reply.IsEmpty, "M574 S2 K0 was accepted");
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[0]!.Type),
                        Is.EqualTo(EndstopType.ZProbeAsEndstop), "M574 S2 makes the probe stand in for the endstop");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[0]!.Probe), Is.Zero,
                        "M574 K records sensors.endstops[0].probe");
        });

        Assert.That(await bench.Host.ExecuteCodeAsync("M574 X1 S2 K99"),
                    Reply.IsError(),
                    "a K past the last probe is refused (RRF issue #1275, GetLimitedUIValue against MaxZProbes)");
        Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[0]!.Probe), Is.Zero,
                    "and the endstop still names the probe it was given");
    }

    /// <summary>
    /// M574 Y2 makes a high-end endstop and M574 Y0 removes it again, leaving the slot empty
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 (EndstopsManager.cpp): position 2 is
    /// EndStopPosition::highEndStop, position 0 deletes the endstop so the OM array reports null for
    /// that axis (EndstopsManager.cpp object model array 1, FindEndstopWhenLockOwned)
    /// </remarks>
    [Test]
    public async Task M574HighEndAndRemovalUpdateTheModel()
    {
        await using Bench bench = await StartBenchAsync();

        await bench.Host.ExecuteCodeAsync($"M574 Y2 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 2)}\"");
        bool? highEnd = await bench.Host.ReadModelAsync(
            model => model.Sensors.Endstops.Count > 1 ? model.Sensors.Endstops[1]?.HighEnd : null);
        Assert.That(highEnd, Is.True,
                    "M574 Y2 sets sensors.endstops[1].highEnd (RRF EndstopsManager::HandleM574, highEndStop)");

        await bench.Host.ExecuteCodeAsync("M574 Y0");
        bool removed = await bench.Host.ReadModelAsync(
            model => model.Sensors.Endstops.Count > 1 && model.Sensors.Endstops[1] is null);
        Assert.That(removed, Is.True,
                    "M574 Y0 removes the endstop, so sensors.endstops[1] is null (RRF EndstopsManager::HandleM574, noEndStop)");
    }

    #region Switch endstops

    /// <summary>
    /// A switch endstop asks the board carrying its pin to watch it, and the state the board answers
    /// with is the endstop's triggered state from the start
    /// </summary>
    /// <remarks>
    /// RRF truth: SwitchEndstop::Configure calls CanInterface::CreateHandle with
    /// RemoteInputHandle(typeEndstop, axis, 0), threshold 0 and the pin name with the board address
    /// removed, and takes the reply's extra byte as the switch's state. Reference
    /// m574-endstop-switch-low records handle 0x1000, threshold 0, pinName "io1.in" and, with the
    /// floating pin answering extra 1, sensors.endstops[0].triggered true, and minInterval 30
    /// (SwitchEndstop::MinimumSwitchReportInterval)
    /// </remarks>
    [TestCase(false)]
    [TestCase(true)]
    public async Task SwitchEndstopAsksTheBoardCarryingItsPinToWatchIt(bool pinActive)
    {
        await using Bench bench = await Bench.With(Machines.Xyz)
                                             .WithController(canMaster => AnswerCreates(canMaster, _ => (CodeResult.Ok, "", pinActive)))
                                             .StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync($"M574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 1)}\"");
        Assert.That(reply, Reply.IsEmpty, "the board took the pin, so M574 succeeds");

        IReadOnlyList<(byte Board, CanMessageCreateInputMonitorV1 Message)> creates = Creates(bench);
        Assert.That(creates, Has.Count.EqualTo(1), "one monitor for one switch");
        Assert.Multiple(() =>
        {
            Assert.That(creates[0].Board, Is.EqualTo(Machines.DriverBoard), "sent to the board the port names");
            Assert.That(creates[0].Message.Handle.All, Is.EqualTo(RemoteEndstops.HandleFor(0).All),
                        "handle is (typeEndstop, axis 0, switch 0), 0x1000 in the reference");
            Assert.That(creates[0].Message.Handle.Type, Is.EqualTo(RemoteInputHandle.TypeEndstop));
            Assert.That(creates[0].Message.Handle.Major, Is.Zero, "major is the axis");
            Assert.That(creates[0].Message.Handle.Minor, Is.Zero, "minor is the switch within the axis");
            Assert.That(creates[0].Message.Threshold, Is.Zero, "a switch is digital: threshold 0");
            Assert.That(creates[0].Message.MinInterval, Is.EqualTo(MinimumSwitchReportInterval),
                        "RRF's SwitchEndstop::MinimumSwitchReportInterval, 30 ms in the reference");
            Assert.That(creates[0].Message.PinNameString, Is.EqualTo("io1.in"),
                        "the pin travels without its board address");
        });

        Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[0]!.Triggered), Is.EqualTo(pinActive),
                    "the state in the reply's extra byte seeds sensors.endstops[0].triggered (reference: extra 1, triggered true)");
    }

    /// <summary>
    /// A change the board reports while M574 is creating the monitor is not overwritten by the older
    /// state the board answered the create request with
    /// </summary>
    /// <remarks>
    /// The board reads the pin for its answer (InputMonitor::Create) and reports every change after
    /// that, so a report that arrives before the answer has been taken in is the newer of the two
    /// </remarks>
    [Test]
    public async Task AChangeReportedWhileTheEndstopIsCreatedIsKept()
    {
        await using Bench bench = await StartBenchAsync();
        bench.CanMaster.ReportChangeBeforeAnsweringCreate(Machines.DriverBoard, RemoteEndstops.HandleFor(0), active: true);

        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 1)}\""), Reply.IsEmpty);
        await bench.Host.WaitForModelAsync(model => model.Sensors.Endstops[0]!.Triggered, true, "sensors.endstops[0].triggered");
    }

    /// <summary>
    /// A high-end switch on an inverted pin keeps the inversion on the wire and in the model
    /// </summary>
    /// <remarks>
    /// RRF truth: SwitchEndstop::Configure passes the pin name to CreateHandle as given, after
    /// IoPort::RemoveBoardAddress, which keeps a leading '!'. Reference m574-endstop-switch-high
    /// records handle 0x1040 (axis 1) and pinName "!io2.in", and sensors.endstops[1].highEnd true
    /// </remarks>
    [Test]
    public async Task InvertedHighEndSwitchKeepsItsInversion()
    {
        await using Bench bench = await StartBenchAsync();

        string port = "!" + Expansion.GpioIn(Machines.DriverBoard, 2);
        string reply = await bench.Host.ExecuteCodeAsync($"M574 Y2 S1 P\"{port}\"");
        Assert.That(reply, Reply.IsEmpty);

        (byte board, CanMessageCreateInputMonitorV1 create) = bench.CanMaster.LastCanMessage<CanMessageCreateInputMonitorV1>();
        Assert.Multiple(async () =>
        {
            Assert.That(board, Is.EqualTo(Machines.DriverBoard));
            Assert.That(create.Handle.All, Is.EqualTo(RemoteEndstops.HandleFor(1).All), "axis 1: 0x1040 in the reference");
            Assert.That(create.PinNameString, Is.EqualTo("!io2.in"), "the inversion goes to the board, which applies it");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[1]!.HighEnd), Is.True);
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[1]!.Port), Is.EqualTo(port),
                        "the port is recorded as given, inversion included");
        });
    }

    /// <summary>
    /// An axis with a switch per motor, written with '+', gets a monitor per switch, each under the
    /// handle of its position in the list
    /// </summary>
    /// <remarks>
    /// RRF truth: SwitchEndstop::Configure splits P on '+' and creates
    /// RemoteInputHandle(typeEndstop, axis, i) for the i-th pin, in order. Reference
    /// m574-multiple-endstops-per-axis records handles 0x1080 and 0x1081 with pins io3.in and io4.in,
    /// and the report is "switches connected to pins" (SwitchEndstop::AppendDetails)
    /// </remarks>
    [Test]
    public async Task SwitchPerMotorIsWatchedUnderAHandlePerSwitch()
    {
        await using Bench bench = await StartBenchAsync(
            $"M584 Z{Expansion.Driver(Machines.DriverBoard, Machines.ZDriver)}:{Expansion.Driver(Machines.DriverBoard, 4)}");

        string ports = $"{Expansion.GpioIn(Machines.DriverBoard, 3)}+{Expansion.GpioIn(Machines.DriverBoard, 4)}";
        string reply = await bench.Host.ExecuteCodeAsync($"M574 Z1 S1 P\"{ports}\"");
        Assert.That(reply, Reply.IsEmpty);

        IReadOnlyList<(byte Board, CanMessageCreateInputMonitorV1 Message)> creates = Creates(bench);
        Assert.That(creates.Select(c => (c.Board, c.Message.Handle.All, c.Message.PinNameString)),
                    Is.EqualTo(new[]
                    {
                        (Machines.DriverBoard, RemoteEndstops.HandleFor(2, 0).All, "io3.in"),
                        (Machines.DriverBoard, RemoteEndstops.HandleFor(2, 1).All, "io4.in")
                    }),
                    "one monitor per pin, in order, minor numbering the switch");
        Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[2]!.Port), Is.EqualTo(ports));
        Assert.That(await bench.Host.ExecuteCodeAsync("M574"),
                    Reply.IsSuccess($"Z: low end switches connected to pins {Expansion.GpioIn(Machines.DriverBoard, 3)} "
                                 + Expansion.GpioIn(Machines.DriverBoard, 4)));
    }

    /// <summary>
    /// The number of switches is not checked against the number of motors: two switches on a
    /// single-motor axis are both watched
    /// </summary>
    /// <remarks>
    /// RRF truth: SwitchEndstop::Configure takes up to MaxDriversPerAxis pins without consulting the
    /// axis' drivers; SwitchEndstop::PrimeAxis only uses the counts to decide whether to stop motors
    /// individually. The wiki says the same: "If the number of pins matches the number of motors
    /// assigned to that axis, motors will be stopped individually"
    /// </remarks>
    [Test]
    public async Task SwitchCountNeedNotMatchTheMotorCount()
    {
        await using Bench bench = await StartBenchAsync();

        string ports = $"{Expansion.GpioIn(Machines.DriverBoard, 0)}+{Expansion.GpioIn(Machines.DriverBoard, 1)}";
        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 X1 S1 P\"{ports}\""), Reply.IsEmpty,
                    "two switches on X, which has one motor, are accepted");
        Assert.That(Creates(bench).Select(c => c.Message.Handle.All),
                    Is.EqualTo(new[] { RemoteEndstops.HandleFor(0, 0).All, RemoteEndstops.HandleFor(0, 1).All }));
    }

    /// <summary>
    /// More switches than an axis can have motors is refused, and nothing is configured
    /// </summary>
    /// <remarks>
    /// RepRapFirmware takes as many switches as an axis may have drivers and silently ignores the rest of the list
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L66-L115">SwitchEndstop::Configure</see>).
    /// Everywhere else it refuses a list that is too long, as <c>M584</c> does one with more drivers than an axis may
    /// have
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L458-L462">M584</see>),
    /// so DSF refuses this one too (rrf-differences.md section 3.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task MoreSwitchesThanAnAxisCanHaveAreRefused()
    {
        await using Bench bench = await StartBenchAsync();

        string ports = string.Join('+', Enumerable.Range(0, MotionLimits.MaxDriversPerAxis + 1)
                                                  .Select(io => Expansion.GpioIn(Machines.DriverBoard, io)));
        string reply = await bench.Host.ExecuteCodeAsync($"M574 X1 S1 P\"{ports}\"");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(Creates(bench), Is.Empty, "no pin is claimed for a refused endstop");
            Assert.That(await EndstopOf(bench, 0), Is.Null, "and X has no endstop");
        });
    }

    /// <summary>
    /// A port with no expansion board in its name, or naming board 0, is refused before anything is
    /// sent or recorded
    /// </summary>
    /// <remarks>
    /// RepRapFirmware takes a port with no board address, or on board 0, as a pin of its own main board
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L96-L105">SwitchEndstop::Configure</see>).
    /// In DSF, board 0 is DuetCANMaster, which has no pins for endstops, so a port has to name an expansion board
    /// (rrf-differences.md section 1)
    /// </remarks>
    [TestCase("io1.in")]
    [TestCase("0.io1.in")]
    [RrfDifference]
    public async Task PortWithoutAnExpansionBoardIsRefused(string port)
    {
        await using Bench bench = await StartBenchAsync();

        string reply = await bench.Host.ExecuteCodeAsync($"M574 X1 S1 P\"{port}\"");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(Creates(bench), Is.Empty);
            Assert.That(await EndstopOf(bench, 0), Is.Null);
        });
    }

    /// <summary>
    /// A board that refuses the pin fails M574 with the board's reason, and the axis is left with no
    /// endstop
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 deletes the axis' endstop before configuring the new
    /// SwitchEndstop and only stores it if Configure returned ok, so a refusal leaves
    /// sensors.endstops[axis] null. The reply is the board's own text, carried back by
    /// CanInterface::CreateHandle (SendRequestAndGetStandardReply)
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task BoardRefusingThePinLeavesTheAxisWithoutAnEndstop()
    {
        const string refusal = "Pin io1.in is not free";
        await using Bench bench = await Bench.With(Machines.Xyz)
                                             .WithController(canMaster => AnswerCreates(canMaster, _ => (CodeResult.Error, refusal, false)))
                                             .StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync($"M574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 1)}\"");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError(refusal), "the board's reason is the error");
            Assert.That(await EndstopOf(bench, 0), Is.Null,
                        "an endstop whose pin was refused is not recorded (RRF deletes the SwitchEndstop)");
        });
    }

    /// <summary>
    /// Moving an endstop to a pin the board refuses takes the old endstop away too: its pin is given
    /// back and the axis has no endstop
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 deletes axisEndstops[axis] (the destructor releasing the
    /// old handle with CanInterface::DeleteHandle) before the new SwitchEndstop is configured, and the
    /// new one is dropped when Configure fails. So the board holds neither pin and sensors.endstops[0]
    /// is null. Duet3Expansion's InputMonitor::Create deletes any monitor under the handle before
    /// assigning the new pin, so the old pin is free whether or not a delete is sent
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task RefusedReconfigurationRemovesTheOldEndstop()
    {
        string goodPort = Expansion.GpioIn(Machines.DriverBoard, 1), badPort = Expansion.GpioIn(Machines.DriverBoard, 9);
        await using Bench bench = await Bench.With(Machines.Xyz)
                                             .WithController(canMaster => AnswerCreates(canMaster, create =>
                                                 create.PinNameString == "io9.in" ? (CodeResult.Error, "Unknown pin name 'io9.in'", false)
                                                                                  : (CodeResult.Ok, "", false)))
                                             .StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 X1 S1 P\"{goodPort}\""), Reply.IsEmpty);
        bench.CanMaster.ClearCapture();

        string reply = await bench.Host.ExecuteCodeAsync($"M574 X1 S1 P\"{badPort}\"");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await EndstopOf(bench, 0), Is.Null,
                        "the old endstop was deleted before the new one was refused (RRF EndstopsManager::HandleM574)");
        });
    }

    /// <summary>
    /// When the second switch of an axis is refused, the first is given back as well and the axis has
    /// no endstop
    /// </summary>
    /// <remarks>
    /// RRF truth: SwitchEndstop::Configure calls ReleasePorts when any CreateHandle fails, which sends
    /// actionDelete for every handle already created (here switch 0), and HandleM574 then drops the
    /// endstop, so sensors.endstops[axis] is null
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task SecondSwitchRefusedGivesBackTheFirst()
    {
        await using Bench bench = await Bench.With(Machines.Xyz)
                                             .WithController(canMaster => AnswerCreates(canMaster, create =>
                                                 create.Handle.Minor == 1 ? (CodeResult.Error, "Pin io4.in is not free", false)
                                                                          : (CodeResult.Ok, "", false)))
                                             .StartAsync();

        string ports = $"{Expansion.GpioIn(Machines.DriverBoard, 3)}+{Expansion.GpioIn(Machines.DriverBoard, 4)}";
        string reply = await bench.Host.ExecuteCodeAsync($"M574 Z1 S1 P\"{ports}\"");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("io4.in"));
            Assert.That(MonitorTraffic(bench), Is.EqualTo(new[]
            {
                (Machines.DriverBoard, Create, RemoteEndstops.HandleFor(2, 0).All),
                (Machines.DriverBoard, Create, RemoteEndstops.HandleFor(2, 1).All),
                (Machines.DriverBoard, Delete, RemoteEndstops.HandleFor(2, 0).All)
            }), "the switch that was taken is given back (RRF SwitchEndstop::ReleasePorts)");
            Assert.That(await EndstopOf(bench, 2), Is.Null, "and Z has no endstop");
        });
    }

    /// <summary>
    /// Moving a switch to another pin of the same board re-creates the monitor under the same handle,
    /// which the board takes as replacing the old one
    /// </summary>
    /// <remarks>
    /// RepRapFirmware deletes the old endstop first, which tells the board to stop watching the old pin, and then asks
    /// it to watch the new one
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/EndstopsManager.cpp#L491-L515">M574 P</see>,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L35-L56">SwitchEndstop::ReleasePorts</see>).
    /// DSF sends only the request to watch the new pin: Duet3Expansion's <c>InputMonitor::Create</c> drops any monitor
    /// under the same handle before it takes the new pin, so the board ends up the same. DSF tells a board to delete a
    /// monitor only when the new configuration no longer uses its handle (rrf-differences.md section 2.3)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task MovingASwitchToAnotherPinReplacesItsMonitor()
    {
        await using Bench bench = await StartBenchAsync();
        await bench.Host.ExecuteCodeAsync(XEndstopLine);
        bench.CanMaster.ClearCapture();

        string newPort = Expansion.GpioIn(Machines.DriverBoard, 5);
        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 X1 S1 P\"{newPort}\""), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(MonitorTraffic(bench), Is.EqualTo(new[] { (Machines.DriverBoard, Create, RemoteEndstops.HandleFor(0).All) }),
                        "the handle is re-created on the same board, which replaces the old monitor");
            Assert.That(bench.CanMaster.LastCanMessage<CanMessageCreateInputMonitorV1>().Message.PinNameString, Is.EqualTo("io5.in"));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[0]!.Port), Is.EqualTo(newPort));
        });
    }

    /// <summary>
    /// Moving a switch to another board gives the handle back on the old board before claiming the
    /// new pin
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 deletes the old SwitchEndstop, whose ReleasePorts sends
    /// actionDelete (CanInterface::DeleteHandle) to the board it was on, then configures the new one,
    /// which creates the handle on the new board
    /// </remarks>
    [Test]
    public async Task MovingASwitchToAnotherBoardReleasesTheOldBoardsHandle()
    {
        const byte otherBoard = Machines.DriverBoard + 1;
        await using Bench bench = await StartBenchAsync();
        await bench.Host.ExecuteCodeAsync(XEndstopLine);
        bench.CanMaster.ClearCapture();

        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 X1 S1 P\"{Expansion.GpioIn(otherBoard, 0)}\""), Reply.IsEmpty);
        Assert.That(MonitorTraffic(bench), Is.EqualTo(new[]
        {
            (Machines.DriverBoard, Delete, RemoteEndstops.HandleFor(0).All),
            (otherBoard, Create, RemoteEndstops.HandleFor(0).All)
        }), "the old board lets go of the pin before the new board is asked for its own");
    }

    /// <summary>
    /// Giving an axis fewer switches gives back the handles it no longer uses, before the remaining
    /// switches are created
    /// </summary>
    /// <remarks>
    /// RRF truth: the old SwitchEndstop's ReleasePorts deletes every handle it held before the new one
    /// is configured. DSF deletes only the handle that is abandoned (switch 1) and re-creates switch 0,
    /// which the board takes as a replacement (endstops.md section 3); the delete has to come first,
    /// because io4.in moves from the handle of switch 1 to that of switch 0
    /// </remarks>
    [Test]
    public async Task ShrinkingASwitchPerMotorEndstopReleasesTheDroppedSwitch()
    {
        await using Bench bench = await StartBenchAsync();
        string first = Expansion.GpioIn(Machines.DriverBoard, 3), second = Expansion.GpioIn(Machines.DriverBoard, 4);
        await bench.Host.ExecuteCodeAsync($"M574 Z1 S1 P\"{first}+{second}\"");
        bench.CanMaster.ClearCapture();

        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 Z1 S1 P\"{second}\""), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(MonitorTraffic(bench), Is.EqualTo(new[]
            {
                (Machines.DriverBoard, Delete, RemoteEndstops.HandleFor(2, 1).All),
                (Machines.DriverBoard, Create, RemoteEndstops.HandleFor(2, 0).All)
            }), "the abandoned handle is deleted before its pin is asked for under another");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[2]!.Port), Is.EqualTo(second));
        });
    }

    /// <summary>
    /// A switch endstop needs a pin: without P, an axis that has no switch already is refused and
    /// left as it was
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574, inputPin case without P: "Pin name needed for
    /// switch-type endstop on %c axis" when the axis has no SwitchEndstop. S defaults to 1, so the bare
    /// position form is refused the same way
    /// </remarks>
    [TestCase("M574 X1 S1")]
    [TestCase("M574 X2")]
    [Category("KnownGap")]
    public async Task SwitchWithoutAPinNeedsOneAlreadyConfigured(string line)
    {
        await using Bench bench = await StartBenchAsync();

        string reply = await bench.Host.ExecuteCodeAsync(line);
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("X axis"), "the pin name is needed (RRF HandleM574)");
            Assert.That(await EndstopOf(bench, 0), Is.Null, "and X is left without an endstop");
            Assert.That(MonitorTraffic(bench), Is.Empty);
        });
    }

    /// <summary>
    /// Without P, an axis that already has a switch keeps its pins and only moves to the other end
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574, inputPin case without P on an existing SwitchEndstop
    /// calls SetAtHighEnd and nothing else, so the board is not asked anything again
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task PositionWithoutAPinMovesAnExistingSwitch()
    {
        await using Bench bench = await StartBenchAsync();
        await bench.Host.ExecuteCodeAsync(XEndstopLine);
        bench.CanMaster.ClearCapture();

        Assert.That(await bench.Host.ExecuteCodeAsync("M574 X2"), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[0]!.HighEnd), Is.True);
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[0]!.Port),
                        Is.EqualTo(Expansion.GpioIn(Machines.DriverBoard, 0)), "the pin is kept");
            Assert.That(MonitorTraffic(bench), Is.Empty, "only the position changed, so the board is not asked again");
        });
    }

    /// <summary>
    /// P names one switch input, so it is refused with more than one axis or with a type that is not a
    /// switch, and nothing is configured
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 refuses with "Invalid use of P parameter" when
    /// axesSeen &gt; 1 or the input type is not inputPin, before touching any endstop
    /// </remarks>
    [TestCase("X1 Y1 S1")]
    [TestCase("X1 S3")]
    [TestCase("X1 S2")]
    public async Task PortWithSeveralAxesOrANonSwitchTypeIsRefused(string parameters)
    {
        await using Bench bench = await StartBenchAsync();

        string reply = await bench.Host.ExecuteCodeAsync($"M574 {parameters} P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}\"");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("Invalid use of P parameter"));
            Assert.That(await EndstopOf(bench, 0), Is.Null);
            Assert.That(await EndstopOf(bench, 1), Is.Null);
            Assert.That(MonitorTraffic(bench), Is.Empty);
        });
    }

    /// <summary>
    /// An empty P names no pin, so it is refused and the axis gets no endstop
    /// </summary>
    /// <remarks>
    /// RRF truth: SwitchEndstop::Configure reads P with GCodeBuffer::GetReducedString, whose
    /// GetQuotedString refuses an empty string with "expected a non-empty string", so HandleM574 throws
    /// before an endstop is stored
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task EmptyPortIsRefused()
    {
        await using Bench bench = await StartBenchAsync();

        string reply = await bench.Host.ExecuteCodeAsync("M574 X1 S1 P\"\"");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("expected a non-empty string"));
            Assert.That(await EndstopOf(bench, 0), Is.Null, "no endstop with an empty port is recorded");
            Assert.That(MonitorTraffic(bench), Is.Empty);
        });
    }

    /// <summary>
    /// An empty P on an axis that already has a switch is refused and leaves the switch as it was
    /// </summary>
    /// <remarks>
    /// RepRapFirmware deletes the axis' endstop, freeing its pin, before it reads <c>P</c> and refuses the empty
    /// string, so the axis is left with no endstop
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/EndstopsManager.cpp#L491-L500">M574 P</see>,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L59-L64">SwitchEndstop::Configure</see>).
    /// DSF refuses the code before changing anything, as it does every refused code (rrf-differences.md section 6.1)
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    [RrfDifference]
    public async Task EmptyPortLeavesAnExistingSwitchAlone()
    {
        await using Bench bench = await StartBenchAsync();
        await bench.Host.ExecuteCodeAsync(XEndstopLine);
        bench.CanMaster.ClearCapture();

        string reply = await bench.Host.ExecuteCodeAsync("M574 X1 S1 P\"\"");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("expected a non-empty string"));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[0]!.Port),
                        Is.EqualTo(Expansion.GpioIn(Machines.DriverBoard, 0)), "the switch keeps its pin");
            Assert.That(MonitorTraffic(bench), Is.Empty, "and its board is not asked to let go of it");
        });
    }

    /// <summary>"nil" alone and behind the switch's board address</summary>
    /// <summary>The ways of naming no pin: nil alone, on a board, and as one of an axis' switches</summary>
    private static readonly string[] NilPorts =
    [
        IoPorts.NoPortName,
        $"{Machines.DriverBoard}.{IoPorts.NoPortName}",
        $"{Expansion.GpioIn(Machines.DriverBoard, 1)}{IoPorts.PortSeparator}{IoPorts.NoPortName}"
    ];

    /// <summary>
    /// P"nil" names no pin, so a switch endstop is refused it: the axis keeps the endstop it had, an axis without one
    /// is left without one, and no board is asked anything
    /// </summary>
    /// <remarks>
    /// For <c>P"nil"</c> RepRapFirmware creates a switch endstop with no pin, which never triggers, so a homing move
    /// runs its full length
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L96-L105">SwitchEndstop::Configure</see>,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Hardware/IoPorts.cpp#L258">IoPort::Allocate</see>
    /// takes nil as no pin); for <c>P"&lt;board&gt;.nil"</c> the expansion board takes it as no pin too and refuses
    /// with "Failed to activate input monitor on pin 255". This is a RepRapFirmware bug
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1360">RepRapFirmware#1360</see>). DSF refuses nil with RepRapFirmware's own refusal of a switch endstop that has no pin, from
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/EndstopsManager.cpp#L564-L569">EndstopsManager::HandleM574</see>
    /// (decision 6 in DECISIONS.md)
    /// </remarks>
    [TestCaseSource(nameof(NilPorts))]
    [RrfDifference]
    public async Task NilPortIsRefused(string nil)
    {
        await using Bench bench = await StartBenchAsync();
        await bench.Host.ExecuteCodeAsync(XEndstopLine);
        Endstop? before = await EndstopOf(bench, 0);
        bench.CanMaster.ClearCapture();

        string xReply = await bench.Host.ExecuteCodeAsync($"M574 X1 S1 P\"{nil}\"");
        string yReply = await bench.Host.ExecuteCodeAsync($"M574 Y1 S1 P\"{nil}\"");
        Endstop? x = await EndstopOf(bench, 0);
        Endstop? y = await EndstopOf(bench, 1);
        Assert.Multiple(() =>
        {
            Assert.That(xReply, Reply.IsError("Pin name needed for switch-type endstop on X axis"));
            Assert.That(x?.Port, Is.EqualTo(before?.Port).And.Not.Null, "X keeps the switch it had");
            Assert.That(x?.Type, Is.EqualTo(EndstopType.InputPin));
            Assert.That(yReply, Reply.IsError("Pin name needed for switch-type endstop on Y axis"));
            Assert.That(y, Is.Null, "Y, which had none, still has none");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "and no board is asked anything");
        });
    }

    /// <summary>The several-axis lines without P in which Y, having no switch, is refused</summary>
    private static readonly object[] SeveralAxesOneWithoutAPin =
    [
        new object[] { "M574 X2 Y2" },
        new object[] { "M574 X0 Y1" }
    ];

    /// <summary>
    /// Several axes without P, one of which has no switch to keep, are refused as a whole: the axis
    /// that has a switch is not moved or removed, and no board is asked anything
    /// </summary>
    /// <remarks>
    /// RepRapFirmware applies the axes one at a time, so when it refuses Y ("Pin name needed for switch-type endstop on
    /// Y axis") it has already moved X to the high end (<c>M574 X2 Y2</c>) or deleted X's endstop and freed its pin
    /// (<c>M574 X0 Y1</c>)
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/EndstopsManager.cpp#L517-L575">M574</see>).
    /// DSF applies none of the code when any axis is refused (rrf-differences.md section 6.1)
    /// </remarks>
    [TestCaseSource(nameof(SeveralAxesOneWithoutAPin))]
    [Category("KnownGap")]
    [RrfDifference]
    public async Task SeveralAxesWithoutAPinAreRefusedAsAWhole(string line)
    {
        await using Bench bench = await StartBenchAsync();
        await bench.Host.ExecuteCodeAsync(XEndstopLine);
        bench.CanMaster.ClearCapture();

        string reply = await bench.Host.ExecuteCodeAsync(line);
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("Y axis"), "Y has no switch whose pin could be kept");
            Endstop? x = await EndstopOf(bench, 0);
            Assert.That(x, Is.Not.Null, "X keeps its endstop");
            Assert.That(x?.HighEnd, Is.False, "at the low end");
            Assert.That(x?.Port, Is.EqualTo(Expansion.GpioIn(Machines.DriverBoard, 0)), "on its pin");
            Assert.That(await EndstopOf(bench, 1), Is.Null, "Y is left without an endstop");
            Assert.That(MonitorTraffic(bench), Is.Empty, "and no board is asked anything");
        });
    }

    /// <summary>
    /// A board that takes the pin but answers with a warning passes the warning back as the reply, and
    /// the endstop is recorded with the state the board answered with
    /// </summary>
    /// <remarks>
    /// When the board takes the pin but answers with a warning, RepRapFirmware passes the warning on but drops the
    /// endstop, so <c>sensors.endstops[0]</c> is null while the board goes on watching the pin for an endstop
    /// RepRapFirmware no longer has
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L86-L95">SwitchEndstop::Configure</see>).
    /// Elsewhere a board's warning means it did what it was asked, as when <c>M950 H</c> keeps a heater
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heat.cpp#L580-L590">M950 H</see>),
    /// so DSF keeps the endstop the board is watching (rrf-differences.md section 2.3). Duet3Expansion answers only ok
    /// or error, so the bench fakes a board that warns
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task BoardWarningOnCreateIsReportedAndTheEndstopKept()
    {
        const string warning = "Pin io1.in is shared";
        await using Bench bench = await Bench.With(Machines.Xyz)
                                             .WithController(canMaster => AnswerCreates(canMaster, _ => (CodeResult.Warning, warning, true)))
                                             .StartAsync();

        string port = Expansion.GpioIn(Machines.DriverBoard, 1);
        string reply = await bench.Host.ExecuteCodeAsync($"M574 X1 S1 P\"{port}\"");
        Endstop? endstop = await EndstopOf(bench, 0);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsWarning(warning), "the board's warning is the reply");
            Assert.That(endstop, Is.Not.Null, "the endstop the board is watching is kept");
            Assert.That(endstop?.Port, Is.EqualTo(port));
            Assert.That(endstop?.Triggered, Is.True, "the state the board answered with is taken");
            Assert.That(MonitorTraffic(bench), Is.EqualTo(new[] { (Machines.DriverBoard, Create, RemoteEndstops.HandleFor(0).All) }),
                        "and the monitor is not given back");
        });
    }

    #endregion

    #region Other endstop types

    /// <summary>The stall endstop types and the object model type each one is reported as</summary>
    private static readonly object[] StallTypes =
    [
        new object[] { 3, EndstopType.MotorStallAny },
        new object[] { 4, EndstopType.MotorStallIndividual },
        new object[] { 5, EndstopType.MotorStallEncoder }
    ];

    /// <summary>
    /// A stall endstop needs no pin, so nothing is sent at M574 time, and several axes can be given
    /// one in a single command
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 replaces each named axis' endstop with a
    /// StallDetectionEndstop (individualMotors for S4, useEncoder for S5), which sends nothing until a
    /// homing move primes it (StallDetectionEndstop::PrimeAxis). References m574-endstop-stall-detection
    /// and m574-endstop-encoder record no CAN traffic, type motorStallAny / motorStallEncoder, probe
    /// null and triggered false
    /// </remarks>
    [TestCaseSource(nameof(StallTypes))]
    public async Task StallEndstopsNeedNoPinAndSendNothing(int type, EndstopType expected)
    {
        await using Bench bench = await StartBenchAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 X1 Y2 S{type}"), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            foreach (int axis in new[] { 0, 1 })
            {
                Endstop? endstop = await EndstopOf(bench, axis);
                Assert.That(endstop, Is.Not.Null);
                Assert.That(endstop!.Type, Is.EqualTo(expected));
                Assert.That(endstop.HighEnd, Is.EqualTo(axis == 1));
                Assert.That(endstop.Probe, Is.Null);
                Assert.That(endstop.Triggered, Is.False);
                Assert.That(endstop.Port, Is.Null, "a stall has no port");
            }
            Assert.That(MonitorTraffic(bench), Is.Empty, "nothing is asked of a board until a homing move");
        });
    }

    /// <summary>
    /// Changing a switch to a stall endstop gives its pin back
    /// </summary>
    /// <remarks>
    /// RRF truth: ReplaceObject in EndstopsManager::HandleM574 deletes the SwitchEndstop, whose
    /// destructor runs ReleasePorts and sends actionDelete for its handle
    /// </remarks>
    [Test]
    public async Task ChangingASwitchToAStallReleasesItsPin()
    {
        await using Bench bench = await StartBenchAsync();
        await bench.Host.ExecuteCodeAsync(XEndstopLine);
        bench.CanMaster.ClearCapture();

        Assert.That(await bench.Host.ExecuteCodeAsync("M574 X1 S3"), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(MonitorTraffic(bench), Is.EqualTo(new[] { (Machines.DriverBoard, Delete, RemoteEndstops.HandleFor(0).All) }));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[0]!.Type), Is.EqualTo(EndstopType.MotorStallAny));
        });
    }

    /// <summary>
    /// A stall endstop reads untriggered, even when it replaces a switch that was triggered
    /// </summary>
    /// <remarks>
    /// RRF truth: ReplaceObject in EndstopsManager::HandleM574 swaps the SwitchEndstop for a new
    /// StallDetectionEndstop, whose Stopped() (the OM's "triggered", Endstop.cpp) is newStallReported
    /// for drivers on expansion boards. That starts false, is set only by a stall reported during a
    /// homing move that primed it, and is cleared when that move ends, so outside a homing move a stall
    /// endstop is never triggered
    /// </remarks>
    [TestCaseSource(nameof(StallTypes))]
    [Category("KnownGap")]
    public async Task StallEndstopReplacingATriggeredSwitchIsNotTriggered(int type, EndstopType expected)
    {
        await using Bench bench = await Bench.With(Machines.Xyz)
                                             .WithController(canMaster => AnswerCreates(canMaster, _ => (CodeResult.Ok, "", true)))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync(XEndstopLine);
        Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[0]!.Triggered), Is.True,
                    "the switch reads triggered to begin with");

        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 X1 S{type}"), Reply.IsEmpty);
        Endstop? endstop = await EndstopOf(bench, 0);
        Assert.Multiple(() =>
        {
            Assert.That(endstop?.Type, Is.EqualTo(expected));
            Assert.That(endstop?.Triggered, Is.False, "a stall endstop is not triggered outside a homing move");
        });
    }

    /// <summary>
    /// A switch replaced by a stall or Z probe endstop takes its port with it, so the object model does
    /// not name a pin no board is watching
    /// </summary>
    /// <remarks>
    /// RRF truth: ReplaceObject in EndstopsManager::HandleM574 swaps the SwitchEndstop for a new
    /// StallDetectionEndstop or ZProbeEndstop, neither of which has a pin. sensors.endstops[].port is
    /// DSF's record of the switch's pins (rrf-differences.md section 3), so it must go with the switch
    /// </remarks>
    [TestCase(3)]
    [TestCase(2)]
    [Category("KnownGap")]
    public async Task ReplacedSwitchTakesItsPortWithIt(int type)
    {
        await using Bench bench = await StartBenchAsync(ProbeLine);
        await bench.Host.ExecuteCodeAsync(XEndstopLine);

        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 X1 S{type}"), Reply.IsEmpty);
        Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[0]!.Port), Is.Null,
                    "the endstop is no longer a switch, so it has no port");
    }

    /// <summary>
    /// A Z probe endstop is watched under the probe's own monitor, so M574 sends nothing; K is still
    /// range-checked when S is not 2, and is not recorded then
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 creates a ZProbeEndstop, which has no input of its own.
    /// Reference m574-endstop-z-probe records no CAN traffic, type zProbeAsEndstop and probe 0. K is
    /// read with GetLimitedUIValue before P is looked at, so an out-of-range K refuses a switch
    /// endstop too, and the OM's probe is only reported for a Z probe endstop (Endstop.cpp,
    /// OBJECT_MODEL_FUNC_IF IsZProbe)
    /// </remarks>
    [Test]
    public async Task ZProbeEndstopSendsNothingOfItsOwn()
    {
        await using Bench bench = await StartBenchAsync(ProbeLine);

        Assert.That(await bench.Host.ExecuteCodeAsync("M574 X1 S2 K0"), Reply.IsEmpty);
        Assert.That(MonitorTraffic(bench), Is.Empty, "the probe's monitor already exists; the endstop adds none");

        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 Y1 S1 K99 P\"{Expansion.GpioIn(Machines.DriverBoard, 2)}\""),
                    Reply.IsError(), "K is range-checked whatever S is");
        Assert.That(await EndstopOf(bench, 1), Is.Null, "and the refused line configured nothing");

        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 Y1 S1 K1 P\"{Expansion.GpioIn(Machines.DriverBoard, 2)}\""), Reply.IsEmpty);
        Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[1]!.Probe), Is.Null,
                    "a switch endstop names no probe even when K is given");
    }

    /// <summary>
    /// A Z probe endstop reads triggered whenever its probe does
    /// </summary>
    /// <remarks>
    /// RRF truth: ZProbeEndstop::Stopped returns the probe's own Stopped(), and Endstop.cpp's OM entry
    /// "triggered" is Stopped(). Reference m574-endstop-z-probe records sensors.endstops[0].triggered
    /// true, because the probe's floating input reads active
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ZProbeEndstopReadsTriggeredFromItsProbe()
    {
        await using Bench bench = await StartBenchAsync(ProbeLine);
        await bench.Host.ExecuteCodeAsync("M574 X1 S2 K0");

        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteProbes.HandleFor(0), active: true);
        await bench.Host.WaitForModelAsync(model => model.Sensors.Probes[0]!.Value[0], value => value > 0,
                                           "the probe reads triggered");
        Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[0]!.Triggered), Is.True,
                    "the X endstop is the probe, so it is triggered with it (RRF ZProbeEndstop::Stopped)");
    }

    /// <summary>
    /// S0, the retired active-low type, is refused with a pointer to the replacement and configures
    /// nothing
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 refuses EndStopType::unused_wasActiveLow with "endstop
    /// type 0 is no longer supported. Use type 1 and invert the input pin instead."
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task TypeZeroIsRefused()
    {
        await using Bench bench = await StartBenchAsync();

        string reply = await bench.Host.ExecuteCodeAsync("M574 X1 S0");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("no longer supported"));
            Assert.That(await EndstopOf(bench, 0), Is.Null);
        });
    }

    /// <summary>
    /// A position past 2, or an axis letter with no position, is refused and configures nothing
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 refuses a position of numPositions or more with "Invalid
    /// endstop position" before anything is changed; an axis letter with no number throws "expected
    /// number after 'X'" from StringParser::CheckNumberFound
    /// </remarks>
    [TestCase("M574 X3 S1")]
    [TestCase("M574 X S1")]
    public async Task PositionOutOfRangeIsRefused(string line)
    {
        await using Bench bench = await StartBenchAsync();

        string reply = await bench.Host.ExecuteCodeAsync(line);
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await EndstopOf(bench, 0), Is.Null);
            Assert.That(MonitorTraffic(bench), Is.Empty);
        });
    }

    #endregion

    #region Removal

    /// <summary>
    /// Position 0 deletes the endstop and gives its pin back; an axis with nothing to delete sends
    /// nothing
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 DeleteObject, whose SwitchEndstop destructor calls
    /// CanInterface::DeleteHandle: CanMessageChangeInputMonitorV1 with action 2 (actionDelete), param
    /// 0. Reference m574-endstop-none records exactly that for handle 0x1000 and sensors.endstops[0]
    /// going to null
    /// </remarks>
    [Test]
    public async Task RemovingAnEndstopReleasesItsPin()
    {
        await using Bench bench = await StartBenchAsync();
        await bench.Host.ExecuteCodeAsync(XEndstopLine);
        bench.CanMaster.ClearCapture();

        Assert.That(await bench.Host.ExecuteCodeAsync("M574 X0"), Reply.IsEmpty);
        (byte board, CanMessageChangeInputMonitorV1 change) = bench.CanMaster.LastCanMessage<CanMessageChangeInputMonitorV1>();
        Assert.Multiple(async () =>
        {
            Assert.That(board, Is.EqualTo(Machines.DriverBoard));
            Assert.That(change.Handle.All, Is.EqualTo(RemoteEndstops.HandleFor(0).All));
            Assert.That(change.Action, Is.EqualTo(CanMessageChangeInputMonitorV1.ActionDelete));
            Assert.That(change.Param, Is.Zero);
            Assert.That(MonitorTraffic(bench), Has.Count.EqualTo(1), "one delete and nothing else");
            Assert.That(await EndstopOf(bench, 0), Is.Null);
        });

        bench.CanMaster.ClearCapture();
        Assert.That(await bench.Host.ExecuteCodeAsync("M574 X0"), Reply.IsEmpty, "removing nothing is not an error");
        Assert.That(MonitorTraffic(bench), Is.Empty, "and asks nothing of any board");
    }

    /// <summary>
    /// A board that will not release the handle does not fail M574 X0: the endstop is still removed
    /// </summary>
    /// <remarks>
    /// RRF truth: SwitchEndstop::ReleasePorts reports a failed CanInterface::DeleteHandle as a
    /// separate message and carries on, so HandleM574 returns ok and the endstop is gone.
    /// Duet3Expansion's InputMonitor::Change answers a handle it does not have with a warning
    /// </remarks>
    [TestCase(CodeResult.Warning)]
    [TestCase(CodeResult.Error)]
    public async Task RemovalSucceedsWhenTheBoardWillNotRelease(CodeResult result)
    {
        await using Bench bench = await StartBenchAsync();
        await bench.Host.ExecuteCodeAsync(XEndstopLine);
        bench.CanMaster.ReportWith<CanMessageChangeInputMonitorV1>("Board 1 does not have input handle 1000", result);

        string reply = await bench.Host.ExecuteCodeAsync("M574 X0");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsNotError, "the removal itself succeeded");
            Assert.That(await EndstopOf(bench, 0), Is.Null);
        });
    }

    /// <summary>
    /// Position 0 with a P still removes the endstop: the old pin is given back and the new one is not
    /// claimed
    /// </summary>
    /// <remarks>
    /// With <c>P</c>, RepRapFirmware ignores position 0: it creates a switch endstop at no position, reported as a
    /// low-end switch, that claims the new pin
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/EndstopsManager.cpp#L491-L515">M574 P</see>).
    /// Without <c>P</c>, position 0 deletes the endstop and frees its pins
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/EndstopsManager.cpp#L524-L529">M574</see>),
    /// which is what the G-code documentation says position 0 does ("M574 X0 will delete the X endstop and free up any
    /// inputs that it was using"). DSF removes the endstop whether or not <c>P</c> is given
    /// (rrf-differences.md section 2.3)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task PositionZeroWithAPortStillRemovesTheEndstop()
    {
        await using Bench bench = await StartBenchAsync();
        await bench.Host.ExecuteCodeAsync(XEndstopLine);
        bench.CanMaster.ClearCapture();

        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 X0 P\"{Expansion.GpioIn(Machines.DriverBoard, 5)}\""), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(await EndstopOf(bench, 0), Is.Null, "X has no endstop");
            Assert.That(MonitorTraffic(bench), Is.EqualTo(new[] { (Machines.DriverBoard, Delete, RemoteEndstops.HandleFor(0).All) }),
                        "the old pin is given back and the new one is not asked for");
        });

        bench.CanMaster.ClearCapture();
        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 Y0 P\"{Expansion.GpioIn(Machines.DriverBoard, 6)}\""), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(await EndstopOf(bench, 1), Is.Null, "Y, which had none, still has none");
            Assert.That(MonitorTraffic(bench), Is.Empty, "and no pin is claimed for it");
        });
    }

    #endregion

    #region Reports and other axes

    /// <summary>
    /// M574 alone lists every axis, "none" for one without an endstop, from what DSF holds rather than
    /// by asking the boards
    /// </summary>
    /// <remarks>
    /// RepRapFirmware asks each switch's board for the name of its pin, and the board adds its report interval: the
    /// reference <c>m574-report-endstops</c> records "X: low end switch connected to pin 3.io1.in, min interval 30ms"
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L235-L264">SwitchEndstop::AppendDetails</see>).
    /// DSF has each endstop's port in the object model (rrf-differences.md section 3), so it reports the port it was
    /// given and asks the boards nothing (rrf-differences.md section 2.3). The rest of the report is RepRapFirmware's
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/EndstopsManager.cpp#L432-L466">M574</see>)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task ReportListsEveryAxisWithoutAskingTheBoards()
    {
        await using Bench bench = await StartBenchAsync();
        string x = Expansion.GpioIn(Machines.DriverBoard, 1), y = "!" + Expansion.GpioIn(Machines.DriverBoard, 2);
        await bench.Host.ExecuteCodeAsync($"M574 X1 S1 P\"{x}\"");
        await bench.Host.ExecuteCodeAsync($"M574 Y2 S1 P\"{y}\"");
        bench.CanMaster.ClearCapture();

        string report = await bench.Host.ExecuteCodeAsync("M574");
        Assert.Multiple(() =>
        {
            Assert.That(report, Reply.IsSuccess("Endstop configuration:"));
            Assert.That(report, Reply.IsSuccess($"\nX: low end switch connected to pin {x}"));
            Assert.That(report, Reply.IsSuccess($"\nY: high end switch connected to pin {y}"));
            Assert.That(report, Reply.IsSuccess("\nZ: none"));
            Assert.That(MonitorTraffic(bench), Is.Empty,
                        "the pin names come from the object model (rrf-differences.md section 2.3)");
        });
    }

    /// <summary>
    /// The report names a Z probe endstop and the two StallGuard stall endstops
    /// </summary>
    /// <remarks>
    /// RRF truth: ZProbeEndstop::AppendDetails is "Z probe" and StallDetectionEndstop::AppendDetails
    /// "motor stall (any motor)" or "motor stall (individual motors)". DSF says "drivers" for
    /// "motors", which is wording
    /// </remarks>
    [Test]
    public async Task ReportDescribesProbeAndStallEndstops()
    {
        await using Bench bench = await StartBenchAsync(ProbeLine);
        await bench.Host.ExecuteCodeAsync("M574 X1 S2 K0");
        await bench.Host.ExecuteCodeAsync("M574 Y2 S3");
        await bench.Host.ExecuteCodeAsync("M574 Z1 S4");

        string report = await bench.Host.ExecuteCodeAsync("M574");
        Assert.Multiple(() =>
        {
            Assert.That(report, Reply.IsSuccess("\nX: low end Z probe"));
            Assert.That(report, Reply.IsSuccess("\nY: high end motor stall (any"));
            Assert.That(report, Reply.IsSuccess("\nZ: low end motor stall (individual"));
        });
    }

    /// <summary>
    /// The report names an encoder endstop as a stall endstop
    /// </summary>
    /// <remarks>
    /// RRF truth: an S5 endstop is a StallDetectionEndstop, whose AppendDetails reports "motor stall
    /// (any motor)" whether or not it uses the encoder
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ReportDescribesAnEncoderEndstopAsAStall()
    {
        await using Bench bench = await StartBenchAsync();
        await bench.Host.ExecuteCodeAsync("M574 X1 S5");

        Assert.That(await bench.Host.ExecuteCodeAsync("M574"), Reply.IsSuccess("\nX: low end motor stall"));
    }

    /// <summary>
    /// Axes past Z and rotary axes take the handle of their own axis number, and the report lists them
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 walks GetTotalAxes() by letter, so any axis created by
    /// M584 can have an endstop, and SwitchEndstop uses the axis number as the handle's major; whether
    /// the axis is rotary makes no difference to an endstop
    /// </remarks>
    [Test]
    public async Task AxesPastZAndRotaryAxesTakeTheirOwnHandles()
    {
        await using Bench bench = await StartBenchAsync(
            $"M584 U{Expansion.Driver(Machines.DriverBoard, 3)}\nM584 A{Expansion.Driver(Machines.DriverBoard, 4)} R1");
        string u = Expansion.GpioIn(Machines.DriverBoard, 3), a = Expansion.GpioIn(Machines.DriverBoard, 4);

        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 U1 S1 P\"{u}\""), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync($"M574 A2 S1 P\"{a}\""), Reply.IsEmpty);

        string report = await bench.Host.ExecuteCodeAsync("M574");
        Assert.Multiple(async () =>
        {
            Assert.That(Creates(bench).Select(c => c.Message.Handle.All),
                        Is.EqualTo(new[] { RemoteEndstops.HandleFor(3).All, RemoteEndstops.HandleFor(4).All }),
                        "U is axis 3 and A axis 4");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[3]!.Port), Is.EqualTo(u));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Sensors.Endstops[4]!.HighEnd), Is.True);
            Assert.That(report, Reply.IsSuccess($"\nU: low end switch connected to pin {u}"));
            Assert.That(report, Reply.IsSuccess($"\nA: high end switch connected to pin {a}"));
        });
    }

    /// <summary>
    /// An S outside the endstop types is refused even without an axis, so the report and the E form
    /// do not run
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 reads S only after it has seen an axis, so M574 S9 reports
    /// and M574 E0 S9 runs the E form. DSF refuses an enum value outside its set wherever it appears
    /// (AGENTS.md, Implementing features)
    /// </remarks>
    [TestCase("M574 S9")]
    [TestCase("M574 E0 S9")]
    public async Task TypeOutsideTheSetIsRefusedWithoutAnAxis(string line)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze);

        Assert.That(await bench.Host.ExecuteCodeAsync(line),
                    Reply.IsError(CodeErrors.InvalidEnumValue<MCodeHandler.RrfEndstopType>('S')));
        Assert.That(MonitorTraffic(bench), Is.Empty);
    }

    /// <summary>
    /// A K past the last probe is refused even without an axis, so the report and the E form do not run
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 reads K only after it has seen an axis, so M574 K9 reports
    /// and M574 E0 K9 runs the E form. DSF checks K wherever it appears, as it checks S
    /// </remarks>
    [TestCase("M574 K9")]
    [TestCase("M574 E0 K9")]
    public async Task ProbeNumberPastTheLastIsRefusedWithoutAnAxis(string line)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze);

        Assert.That(await bench.Host.ExecuteCodeAsync(line), Reply.IsError());
        Assert.That(MonitorTraffic(bench), Is.Empty);
    }

    /// <summary>
    /// S0 without an axis is not refused: M574 alone reports and the E form reports the extruder
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 refuses type 0 ("no longer supported") only once it has
    /// seen an axis, after the E form and the report have returned
    /// </remarks>
    [TestCase("M574 S0", "Endstop configuration:")]
    [TestCase("M574 E0 S0", "Extruder 0 endstop uses motor stall detection")]
    public async Task TypeZeroWithoutAnAxisIsNotRefused(string line, string report)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze);

        Assert.That(await bench.Host.ExecuteCodeAsync(line), Reply.IsSuccess(report));
    }

    /// <summary>
    /// The reports change nothing, so they answer without waiting for the machine to stop
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 calls LockAllMovementSystemsAndWaitForStandstill only
    /// once it has seen an axis, or E with P; M574 alone and M574 E without P report straight away
    /// </remarks>
    [TestCase("M574")]
    [TestCase("M574 E0")]
    [Category("KnownGap")]
    public async Task ReportsDoNotWaitForStandstill(string code)
        => Assert.That(await AnswersWhileAMoveIsQueuedAsync(code), Is.True, $"{code} answers without waiting for the X move");

    /// <summary>
    /// Configuring an endstop, or an extruder's, waits for the machine to stop first
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 calls LockAllMovementSystemsAndWaitForStandstill before
    /// it changes an axis' endstops or an extruder's input, because a move may be using them
    /// </remarks>
    [TestCase("M574 X1 S3")]
    [TestCase("M574 E0 P-1")]
    public async Task ConfiguringWaitsForStandstill(string code)
        => Assert.That(await AnswersWhileAMoveIsQueuedAsync(code), Is.False, $"{code} waits for the X move, the timeline being frozen");

    #endregion

    #region Extruder endstops

    /// <summary>
    /// M574 E binds a general purpose input to an extruder as its filament endstop, reports it, lists
    /// it in the full report, and P-1 reverts to stall detection
    /// </summary>
    /// <remarks>
    /// RepRapFirmware keeps the input an extruder's endstop uses but does not report it in the object model. DSF
    /// records it as <c>move.extruders[].endstopInput</c>, because the object model has to hold enough to recreate the
    /// machine (rrf-differences.md section 3). The replies are RepRapFirmware's (3.7.0-beta.3 and later,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/EndstopsManager.cpp#L395-L466">M574 E</see>);
    /// the reference <c>m574-filament-endstop-for-extruder</c> records all three and no CAN traffic. The input has to
    /// exist first, so <c>M950 J</c> creates it
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task FilamentEndstopBindsAnInputToAnExtruder()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze);
        Assert.That(await bench.Host.ExecuteCodeAsync($"M950 J0 C\"!{Expansion.GpioIn(Machines.DriverBoard, 2)}\""),
                    Reply.IsSuccess(), "M950 J creates input 0");
        bench.CanMaster.ClearCapture();

        Assert.That(await bench.Host.ExecuteCodeAsync("M574 E0 P0"), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Extruders[0].EndstopInput), Is.EqualTo(0));
            Assert.That(await bench.Host.ExecuteCodeAsync("M574 E0"), Reply.IsSuccess("Extruder 0 endstop uses input pin 0"));
            Assert.That(await bench.Host.ExecuteCodeAsync("M574"), Reply.IsSuccess("\nE0: input pin 0"));
            Assert.That(MonitorTraffic(bench), Is.Empty, "the input is already monitored by M950 J");
        });

        Assert.That(await bench.Host.ExecuteCodeAsync("M574 E0 P-1"), Reply.IsEmpty);
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Extruders[0].EndstopInput), Is.Null);
        Assert.That(await bench.Host.ExecuteCodeAsync("M574 E0"), Reply.IsSuccess("Extruder 0 endstop uses motor stall detection"));
    }

    /// <summary>
    /// An extruder with nothing bound uses stall detection, and the full report has no line for it
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574 replies "Extruder %u endstop uses motor stall detection"
    /// for an extruder at NoGpinPort, and the full report lists only extruders with an input
    /// </remarks>
    [Test]
    public async Task ExtruderEndstopDefaultsToStallDetection()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze);

        Assert.That(await bench.Host.ExecuteCodeAsync("M574 E0"), Reply.IsSuccess("Extruder 0 endstop uses motor stall detection"));
        Assert.That(await bench.Host.ExecuteCodeAsync("M574"), Does.Not.Contain("\nE0:"));
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Extruders[0].EndstopInput), Is.Null);
    }

    /// <summary>
    /// The E form is refused with an axis, for an extruder or input number out of range, and for an
    /// input that is not configured, leaving the binding as it was
    /// </summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HandleM574: "Cannot configure axis and extruder endstops in the same
    /// command"; E read with GetLimitedUIValue against the number of extruders; P with
    /// GetLimitedIValue(-1, MaxGpInPorts - 1); "Input pin %d is not configured" for an unused input
    /// </remarks>
    [TestCase("M574 X1 E0 P-1")]
    [TestCase("M574 E1 P-1")]
    [TestCase("M574 E0 P-2")]
    [TestCase("M574 E0 P0")]
    public async Task ExtruderFormRefusals(string line)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze);

        string reply = await bench.Host.ExecuteCodeAsync(line);
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Extruders[0].EndstopInput), Is.Null);
            Assert.That(await EndstopOf(bench, 0), Is.Null, "nothing was configured for X either");
        });
    }

    /// <summary>
    /// A G1 H1 or H4 move of an extruder with a filament endstop is armed to stop every driver when the
    /// input becomes active
    /// </summary>
    /// <remarks>
    /// RRF truth: GCodes::LoadExtrusionAndFeedrateFromGCode calls EndstopsManager::EnableExtruderEndstops
    /// for a type 1 or 4 move that extrudes, which adds a GpInPortEndstop on the bound input that stops
    /// when the input reads active for a positive extrusion (GpInPortEndstop::AddInput) with
    /// EndstopHitAction::stopAll (GpInPortEndstop::CheckTriggered). The wiki: "a G1 H1 or G1 H4
    /// extruder-only move stops when the input reads active during positive extrusion". The input is
    /// watched under its own gpIn handle (M950 J, GpInputPort::Configure), so that is the handle the
    /// extruder's driver stops on. A negative extrusion stops on the input going inactive, which the
    /// link's move format cannot express yet
    /// </remarks>
    [TestCase(1)]
    [TestCase(4)]
    [Category("KnownGap")]
    public async Task FilamentEndstopStopsAnExtruderHomingMove(int moveType)
    {
        const int input = 0;
        await using Bench bench = await Bench.With(Machines.Xye, Machines.OneTool,
                                                   $"M950 J{input} C\"{Expansion.GpioIn(Machines.DriverBoard, 2)}\"\nM574 E0 P{input}")
                                             .StartRelativeAsync();
        RemoteInputHandle inputHandle = default;
        inputHandle.Type = (byte)RemoteInputHandle.TypeGpIn;
        inputHandle.Major = input;

        Task<string> loading = bench.Host.ExecuteCodeAsync($"G1 H{moveType} E50 F300");
        await bench.CanMaster.WaitUntilAsync(() => loading.IsCompleted || bench.CanMaster.ScheduledMoves().Count > 0, 20_000,
                                             "the extruder move");
        Assert.That(bench.CanMaster.ScheduledMoves(), Is.Not.Empty, $"G1 H{moveType} E schedules a move; it replied {await loading}");
        ScheduledMove move = bench.CanMaster.ScheduledMoves()[0];
        ScheduleMoveDriver? extruder = move.DriverFor(Machines.DriverBoard, Machines.EDriver);
        bool armed = move.Has(ScheduleMoveFlags.CheckEndstops);
        if (armed)
        {
            bench.StopMove(move);
        }
        await loading;

        Assert.Multiple(() =>
        {
            Assert.That(armed, Is.True, "the move watches an input");
            Assert.That(extruder, Is.Not.Null, "the move turns the extruder");
            Assert.That(extruder?.StopOnBoard, Is.EqualTo(Machines.DriverBoard), "the board carrying the input");
            Assert.That(extruder?.StopOnHandle, Is.EqualTo(inputHandle.All), "the input's own gpIn handle");
            Assert.That((StopAction?)extruder?.StopAction, Is.EqualTo(StopAction.All), "a trigger stops everything (stopAll)");
        });
    }

    #endregion

    #region Helpers

    /// <summary>What a board was asked to do with an input monitor</summary>
    private const string Create = "create", Delete = "delete";

    /// <summary>Answer every input monitor creation with the given result, reply text and pin state</summary>
    private static void AnswerCreates(ScriptedCanMaster canMaster,
                                      Func<CanMessageCreateInputMonitorV1, (CodeResult Result, string Text, bool Active)> answer)
        => canMaster.OnCanMessage((ushort)CanMessageCreateInputMonitorV1.MessageType, (fake, header, payload) =>
        {
            (CodeResult result, string text, bool active) = answer(CanMessageSerializer.Deserialize<CanMessageCreateInputMonitorV1>(payload));
            fake.InjectStandardReply(header, result, text, (byte)(active ? 1 : 0));
        });

    /// <summary>Every input monitor creation sent, in order</summary>
    private static IReadOnlyList<(byte Board, CanMessageCreateInputMonitorV1 Message)> Creates(Bench bench)
        => bench.CanMaster.CanMessages<CanMessageCreateInputMonitorV1>();

    /// <summary>Every input monitor creation and change sent, in order: the board, what it was asked and the handle</summary>
    private static IReadOnlyList<(byte Board, string What, ushort Handle)> MonitorTraffic(Bench bench)
    {
        List<(byte, string, ushort)> traffic = [];
        foreach (SentCanMessage message in bench.CanMaster.CanMessages())
        {
            if (message.Type == CanMessageCreateInputMonitorV1.MessageType)
            {
                traffic.Add((message.Board, Create,
                             CanMessageSerializer.Deserialize<CanMessageCreateInputMonitorV1>(message.Payload).Handle.All));
            }
            else if (message.Type == CanMessageChangeInputMonitorV1.MessageType)
            {
                CanMessageChangeInputMonitorV1 change = CanMessageSerializer.Deserialize<CanMessageChangeInputMonitorV1>(message.Payload);
                traffic.Add((message.Board,
                             change.Action == CanMessageChangeInputMonitorV1.ActionDelete ? Delete : $"action {change.Action}",
                             change.Handle.All));
            }
        }
        return traffic;
    }

    /// <summary>Whether a code finishes while an X move is held queued by a frozen timeline</summary>
    private static async Task<bool> AnswersWhileAMoveIsQueuedAsync(string code)
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xye).SteppedBy(timeline).StartAsync();
        return (await bench.RunWhileAMoveIsQueuedAsync(timeline, code)).AnsweredWhileMoving;
    }

    /// <summary>An axis' endstop, or null if it has none</summary>
    private static Task<Endstop?> EndstopOf(Bench bench, int axis)
        => bench.Host.ReadModelAsync(model => axis < model.Sensors.Endstops.Count ? model.Sensors.Endstops[axis] : null);

    #endregion
}
