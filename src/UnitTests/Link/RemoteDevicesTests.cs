using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer;
using DuetControlServer.Link;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using DcsModel = DuetControlServer.Model.ObjectModel;

namespace UnitTests.Link;

/// <summary>
/// The create, replace, delete, change and report flow every device with a port on an expansion board follows
/// </summary>
[TestFixture]
public class RemoteDevicesTests
{
    private sealed class TestLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    /// <summary>A device whose port is given and recorded as text</summary>
    private sealed class Device(string port)
    {
        public string Port { get; set; } = port;
        public int Setting { get; set; }
    }

    /// <summary>A kind of device that records what it is asked to send and answers as it is told to</summary>
    private sealed class Devices(PortRelease release, int portsPerDevice = 1) : IRemoteDeviceSet<Device>
    {
        public readonly Dictionary<int, Device> Held = [];
        public readonly List<string> Sent = [];
        public Func<PortClaim, Message> ReleaseReply = _ => new Message();

        public PortRelease Release => release;
        public Device? Find(int number) => Held.GetValueOrDefault(number);
        public string? PortOf(Device device) => device.Port;
        public void Remove(int number) => Held.Remove(number);

        public IReadOnlyList<PortClaim> ClaimsFor(int number, byte board, string localPort)
            => [.. localPort.Split('+').Take(portsPerDevice).Select((port, index) => new PortClaim(board, (number * 10) + index, port))];

        public ValueTask<Message> SendReleaseAsync(PortClaim claim, CancellationToken cancellationToken)
        {
            // As a CAN request does, a cancelled one is never sent
            cancellationToken.ThrowIfCancellationRequested();
            Sent.Add($"{claim.Board}:{claim.Number} release");
            return ValueTask.FromResult(ReleaseReply(claim));
        }

        /// <summary>A claim answered by <paramref name="reply"/>, recorded as it is sent</summary>
        public RemoteDevices.PortRequest Claim(Func<PortClaim, Message> reply)
            => (claim, _) =>
            {
                Sent.Add($"{claim.Board}:{claim.Number} {claim.Port}");
                return ValueTask.FromResult(reply(claim));
            };
    }

    private static RemoteDevices NewFlow() => NewFlow(out _);

    private static RemoteDevices NewFlow(out DcsModel model)
    {
        IOptions<Settings> settings = Options.Create(new Settings());
        model = new(new TestLifetime(), NullLogger<DcsModel>.Instance, settings, TimeProvider.System);
        return new RemoteDevices(model, NullLogger<RemoteDevices>.Instance);
    }

    /// <summary>
    /// Cancel a token while the object model is read locked for a moment, so that whatever next waits
    /// for the write lock has to wait, as it does while the rest of the machine is reading the model
    /// </summary>
    private static async Task CancelWhileTheModelIsBusyAsync(DcsModel model, CancellationTokenSource cts)
    {
        IDisposable reading = await model.AccessReadOnlyAsync(CancellationToken.None);
        cts.Cancel();
        _ = Task.Run(async () =>
        {
            await Task.Delay(50);
            reading.Dispose();
        });
    }

    private static Message Accept(PortClaim _) => new();

    [Test]
    public async Task DeletingTakesTheDeviceOutAndReleasesItsPortOnItsBoard()
    {
        Devices devices = new(PortRelease.WithTheDevice);
        devices.Held[2] = new Device("3.out4");

        Message reply = await NewFlow().DeleteAsync(devices, 2, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reply.Type, Is.EqualTo(MessageType.Success));
            Assert.That(devices.Held, Does.Not.ContainKey(2));
            Assert.That(devices.Sent, Is.EqualTo(new[] { "3:20 release" }));
        });
    }

    [Test]
    public async Task DeletingANumberThatHoldsNothingSendsNothing()
    {
        Devices devices = new(PortRelease.WithTheDevice);

        Message reply = await NewFlow().DeleteAsync(devices, 2, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reply.Type, Is.EqualTo(MessageType.Success));
            Assert.That(devices.Sent, Is.Empty);
        });
    }

    [TestCase(PortRelease.WithTheDevice, MessageType.Success, TestName = "AReleaseADestructorSendsIsNotRead")]
    [TestCase(PortRelease.BeforeReassigning, MessageType.Warning, TestName = "AReleaseBeforeReassigningIsAWarningWhenRefused")]
    public async Task ARefusedReleaseStillDeletesTheDevice(PortRelease release, MessageType expected)
    {
        Devices devices = new(release) { ReleaseReply = _ => new Message(MessageType.Error, "Port 0 not found") };
        devices.Held[0] = new Device("3.out4");

        Message reply = await NewFlow().DeleteAsync(devices, 0, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reply.Type, Is.EqualTo(expected));
            Assert.That(devices.Held, Is.Empty, "a board cannot keep a device alive");
        });
    }

    [Test]
    public async Task AReleaseThatThrowsIsARefusal()
    {
        Devices devices = new(PortRelease.BeforeReassigning)
        {
            ReleaseReply = _ => throw new InvalidOperationException("no CAN buffer")
        };
        devices.Held[0] = new Device("3.out4");

        Message reply = await NewFlow().DeleteAsync(devices, 0, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reply.Type, Is.EqualTo(MessageType.Warning));
            Assert.That(reply.Content, Does.Contain("no CAN buffer"));
            Assert.That(devices.Held, Is.Empty);
        });
    }

    [Test]
    public async Task AssigningReleasesTheOldPortBeforeClaimingTheNewOne()
    {
        Devices devices = new(PortRelease.WithTheDevice);
        devices.Held[1] = new Device("3.out4");

        Message reply = await NewFlow().AssignAsync(devices, 1, "5.out6", "Fan port", devices.Claim(Accept),
                                                    () => devices.Held[1] = new Device("5.out6"), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reply.Type, Is.EqualTo(MessageType.Success));
            Assert.That(devices.Sent, Is.EqualTo(new[] { "3:10 release", "5:10 out6" }),
                        "released on the old board, claimed on the new one, under the name the board knows");
            Assert.That(devices.Held[1].Port, Is.EqualTo("5.out6"));
        });
    }

    [TestCase("nil")]
    [TestCase("NIL")]
    [TestCase("3.nil")]
    public async Task AssigningNoPortOnlyDeletes(string port)
    {
        Devices devices = new(PortRelease.WithTheDevice);
        devices.Held[1] = new Device("3.out4");
        bool recorded = false;

        Message reply = await NewFlow().AssignAsync(devices, 1, port, "Fan port", devices.Claim(Accept),
                                                    () => recorded = true, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reply.Type, Is.EqualTo(MessageType.Success));
            Assert.That(devices.Sent, Is.EqualTo(new[] { "3:10 release" }));
            Assert.That(devices.Held, Is.Empty);
            Assert.That(recorded, Is.False);
        });
    }

    [Test]
    public async Task APortWithNoBoardIsRefusedOnceTheOldDeviceIsGone()
    {
        // RepRapFirmware deletes the device before it looks at the new port, and so does this
        Devices devices = new(PortRelease.WithTheDevice);
        devices.Held[1] = new Device("3.out4");
        bool recorded = false;

        Message reply = await NewFlow().AssignAsync(devices, 1, "out6", "Fan port", devices.Claim(Accept),
                                                    () => recorded = true, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reply.Type, Is.EqualTo(MessageType.Error));
            Assert.That(reply.Content, Does.Contain("Fan port"));
            Assert.That(devices.Sent, Is.EqualTo(new[] { "3:10 release" }), "nothing is claimed");
            Assert.That(devices.Held, Is.Empty);
            Assert.That(recorded, Is.False);
        });
    }

    [Test]
    public async Task AWarningFromTheBoardStillRecordsTheDevice()
    {
        Devices devices = new(PortRelease.WithTheDevice);
        bool recorded = false;

        Message reply = await NewFlow().AssignAsync(devices, 1, "3.out4", "Fan port",
                                                    devices.Claim(_ => new Message(MessageType.Warning, "careful")),
                                                    () => recorded = true, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reply.Type, Is.EqualTo(MessageType.Warning));
            Assert.That(reply.Content, Is.EqualTo("careful"));
            Assert.That(recorded, Is.True);
        });
    }

    [TestCase(PortRelease.WithTheDevice, new[] { "3:10 out4", "3:11 out5", "3:10 release", "3:11 release" },
              TestName = "ADestroyedDeviceReleasesTheRefusedPortToo")]
    [TestCase(PortRelease.BeforeReassigning, new[] { "3:10 out4", "3:11 out5", "3:10 release" },
              TestName = "APortTableReleasesOnlyThePortsTheBoardAccepted")]
    public async Task ARefusedPortRecordsNothingAndStopsTheRest(PortRelease release, string[] expected)
    {
        Devices devices = new(release, portsPerDevice: 3);
        bool recorded = false;

        Message reply = await NewFlow().AssignAsync(devices, 1, "3.out4+out5+out6", "Spindle port",
            devices.Claim(claim => claim.Port == "out5" ? new Message(MessageType.Error, "Pin out5 is not free") : new Message()),
            () => recorded = true, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reply.Type, Is.EqualTo(MessageType.Error));
            Assert.That(reply.Content, Is.EqualTo("Pin out5 is not free"));
            Assert.That(devices.Sent, Is.EqualTo(expected), "out6 is never claimed");
            Assert.That(recorded, Is.False);
        });
    }

    [Test]
    public void AClaimThatThrowsReleasesWhatTheDeviceHeldAndPassesTheExceptionOn()
    {
        // Heat::ConfigureSensor deletes the new sensor when its Configure throws, and ~RemoteSensor releases it
        Devices devices = new(PortRelease.WithTheDevice);
        bool recorded = false;

        Assert.ThrowsAsync<DuetAPI.GCodeException>(async () => await NewFlow().AssignAsync(devices, 1, "3.temp0", "Sensor port",
            (_, _) => throw new DuetAPI.GCodeException("parameter 'L' too high"), () => recorded = true, CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(devices.Sent, Is.EqualTo(new[] { "3:10 release" }));
            Assert.That(recorded, Is.False);
        });
    }

    [Test]
    public async Task AWarningFromTheOldBoardComesBackWithTheNewDevice()
    {
        Devices devices = new(PortRelease.BeforeReassigning)
        {
            ReleaseReply = _ => new Message(MessageType.Error, "Port 0 not found")
        };
        devices.Held[0] = new Device("3.out4");
        bool recorded = false;

        Message reply = await NewFlow().AssignAsync(devices, 0, "3.out5", "Output port", devices.Claim(Accept),
                                                    () => recorded = true, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reply.Type, Is.EqualTo(MessageType.Warning));
            Assert.That(reply.Content, Is.EqualTo("Port 0 not found"));
            Assert.That(recorded, Is.True);
        });
    }

    [Test]
    public async Task AChangeIsRecordedOnlyWhenTheBoardAcceptsIt()
    {
        Devices devices = new(PortRelease.WithTheDevice);
        devices.Held[0] = new Device("3.out4") { Setting = 1 };
        RemoteDevices flow = NewFlow();
        Message missing = new(MessageType.Error, "Device 0 not found");

        Message refused = await flow.RequestAsync(devices, 0, missing, devices.Claim(_ => new Message(MessageType.Error, "no")),
                                                  device => device.Setting = 2, CancellationToken.None);
        Assert.That(refused.Type, Is.EqualTo(MessageType.Error));
        Assert.That(devices.Held[0].Setting, Is.EqualTo(1), "the model keeps what the board still has");

        Message accepted = await flow.RequestAsync(devices, 0, missing, devices.Claim(_ => new Message(MessageType.Warning, "ok")),
                                                   device => device.Setting = 3, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(accepted.Type, Is.EqualTo(MessageType.Warning));
            Assert.That(devices.Held[0].Setting, Is.EqualTo(3));
            Assert.That(devices.Sent, Is.EqualTo(new[] { "3:0 out4", "3:0 out4" }), "both went to the device's board");
        });
    }

    [Test]
    public async Task ARequestForANumberThatHoldsNothingIsAnsweredWithoutABoard()
    {
        Devices devices = new(PortRelease.WithTheDevice);
        Message missing = new(MessageType.Error, "Device 0 not found");

        Message reply = await NewFlow().RequestAsync(devices, 0, missing, devices.Claim(Accept), apply: null, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Is.SameAs(missing));
            Assert.That(devices.Sent, Is.Empty);
        });
    }

    [Test]
    public void ACancelledClaimReleasesThePortsTheBoardsMayHold()
    {
        // Cancelled while out5's board is being asked: out4 is held, and out5 may be
        Devices devices = new(PortRelease.BeforeReassigning, portsPerDevice: 2);
        using CancellationTokenSource cts = new();
        bool recorded = false;

        Assert.ThrowsAsync<OperationCanceledException>(async () => await NewFlow().AssignAsync(devices, 1, "3.out4+out5", "Spindle port",
            (claim, token) =>
            {
                if (claim.Port == "out5")
                {
                    cts.Cancel();
                    token.ThrowIfCancellationRequested();
                }
                return devices.Claim(Accept)(claim, token);
            },
            () => recorded = true, cts.Token));
        Assert.Multiple(() =>
        {
            Assert.That(devices.Sent, Is.EqualTo(new[] { "3:10 out4", "3:10 release", "3:11 release" }));
            Assert.That(recorded, Is.False);
        });
    }

    [Test]
    public async Task ADeviceEveryBoardAcceptedIsRecordedEvenIfTheCodeIsCancelled()
    {
        Devices devices = new(PortRelease.WithTheDevice);
        using CancellationTokenSource cts = new();
        bool recorded = false;

        RemoteDevices flow = NewFlow(out DcsModel model);

        Message reply = await flow.AssignAsync(devices, 1, "3.out4", "Fan port",
            async (claim, token) =>
            {
                Message accepted = await devices.Claim(Accept)(claim, token);
                await CancelWhileTheModelIsBusyAsync(model, cts);
                return accepted;
            },
            () => recorded = true, cts.Token);
        Assert.Multiple(() =>
        {
            Assert.That(reply.Type, Is.EqualTo(MessageType.Success));
            Assert.That(recorded, Is.True, "the board holds the port, so the object model must say so");
            Assert.That(devices.Sent, Is.EqualTo(new[] { "3:10 out4" }));
        });
    }

    [Test]
    public async Task ADeleteReleasesEveryPortEvenIfTheCodeIsCancelled()
    {
        using CancellationTokenSource cts = new();
        Devices devices = new(PortRelease.WithTheDevice, portsPerDevice: 2)
        {
            ReleaseReply = _ =>
            {
                cts.Cancel();
                return new Message();
            }
        };
        devices.Held[1] = new Device("3.out4+out5");

        await NewFlow().DeleteAsync(devices, 1, cts.Token);
        Assert.Multiple(() =>
        {
            Assert.That(devices.Held, Is.Empty);
            Assert.That(devices.Sent, Is.EqualTo(new[] { "3:10 release", "3:11 release" }),
                        "the device has left the object model, so nothing else would release out5");
        });
    }

    [Test]
    public async Task AChangeTheBoardAcceptedIsRecordedEvenIfTheCodeIsCancelled()
    {
        Devices devices = new(PortRelease.WithTheDevice);
        devices.Held[0] = new Device("3.out4") { Setting = 1 };
        using CancellationTokenSource cts = new();

        RemoteDevices flow = NewFlow(out DcsModel model);

        Message reply = await flow.RequestAsync(devices, 0, new Message(MessageType.Error, "Device 0 not found"),
            async (claim, token) =>
            {
                Message accepted = await devices.Claim(Accept)(claim, token);
                await CancelWhileTheModelIsBusyAsync(model, cts);
                return accepted;
            },
            device => device.Setting = 2, cts.Token);
        Assert.Multiple(() =>
        {
            Assert.That(reply.Type, Is.EqualTo(MessageType.Success));
            Assert.That(devices.Held[0].Setting, Is.EqualTo(2), "the board has the change, so the object model must too");
        });
    }
}
