using System;
using DuetControlServer;
using DuetControlServer.Link.Expansion;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using System.Linq;
using UnitTests.Utility;

namespace UnitTests.Link;

/// <summary>
/// Tests for the receiver that turns expansion board status reports into object model state
/// </summary>
/// <remarks>
/// These cover the triage the link dispatch thread performs. Applying a report needs the object model
/// and its write lock, which the unit test project has no host for, so the decode-and-apply half is
/// left to integration testing against real boards
/// </remarks>
[TestFixture]
public class ExpansionBoardManagerTests
{
    private static ExpansionBoardManager NewManager() => NewManager(out _);

    private static ExpansionBoardManager NewManager(out DuetControlServer.Events.EventQueue events)
    {
        DuetControlServer.Model.ObjectModel model = new(new StoppedLifetime(),
                                                        NullLogger<DuetControlServer.Model.ObjectModel>.Instance,
                                                        Options.Create(new Settings()), TimeProvider.System);
        events = new DuetControlServer.Events.EventQueue(NullLogger<DuetControlServer.Events.EventQueue>.Instance);
        DuetControlServer.Link.Expansion.ClosedLoopDataCollector closedLoop =
            new(null!, model, TimeProvider.System, NullLogger<DuetControlServer.Link.Expansion.ClosedLoopDataCollector>.Instance);
        return new ExpansionBoardManager(model, events, closedLoop, new DuetControlServer.Heat.SensorManager(model, null!, TimeProvider.System),
                                         Options.Create(new Settings()), TimeProvider.System, NullLogger<ExpansionBoardManager>.Instance);
    }

    /// <summary>
    /// Every report an expansion board broadcasts on its own initiative
    /// </summary>
    private static readonly CanMessageType[] BroadcastReports =
    [
        CanMessageType.AnnounceV0,
        CanMessageType.AnnounceV1,
        CanMessageType.BoardStatusReportV0,
        CanMessageType.BoardStatusReportV1,
        CanMessageType.DriversStatusReport,
        CanMessageType.SensorTemperaturesReport,
        CanMessageType.HeatersStatusReport,
        CanMessageType.FansReport,
        CanMessageType.InputStateChangedV1,
        CanMessageType.InputStateChangedV2,
        CanMessageType.FilamentMonitorsStatusReportV2,
        CanMessageType.Event,
        CanMessageType.DebugText
    ];

    [Test]
    public void EveryBroadcastReportIsClaimed()
    {
        ExpansionBoardManager manager = NewManager();
        Assert.Multiple(() =>
        {
            foreach (CanMessageType type in BroadcastReports)
            {
                Assert.That(manager.TryEnqueue(type, 1, new byte[64]), Is.True, $"{type} should be consumed");
            }
        });
    }

    [Test]
    public void MessagesThatAreNotStatusReportsAreLeftAlone()
    {
        // Returning false is what lets the dispatcher fall through to its own handling; claiming a
        // request/response message here would swallow it
        ExpansionBoardManager manager = NewManager();
        Assert.Multiple(() =>
        {
            Assert.That(manager.TryEnqueue(CanMessageType.FirmwareBlockRequest, 1, new byte[64]), Is.False);
            Assert.That(manager.TryEnqueue(CanMessageType.StandardReply, 1, new byte[64]), Is.False);
            Assert.That(manager.TryEnqueue(CanMessageType.TimeSync, 1, new byte[64]), Is.False);
        });
    }

    [Test]
    public async System.Threading.Tasks.Task ABoardEventReachesTheEventQueue()
    {
        ExpansionBoardManager manager = NewManager(out DuetControlServer.Events.EventQueue events);
        await manager.StartAsync(System.Threading.CancellationToken.None);
        try
        {
            // The message carries the event type in its first byte, then the device number and the
            // parameter; the manager decodes it and the queue is where it ends up
            byte[] payload = new byte[64];
            payload[0] = (byte)EventType.DriverStall;
            payload[1] = 7;
            Assert.That(manager.TryEnqueue(CanMessageType.Event, 3, payload), Is.True);

            using System.Threading.CancellationTokenSource cts = new(System.TimeSpan.FromSeconds(5));
            while (events.Count == 0 && !cts.IsCancellationRequested)
            {
                await System.Threading.Tasks.Task.Delay(10, cts.Token);
            }

            Assert.That(events.TryStartProcessing(out DuetControlServer.Events.MachineEvent raised), Is.True,
                        "a board event used to be logged and dropped; it is queued now");
            Assert.That(raised!.Type, Is.EqualTo(EventType.DriverStall));
            Assert.That(raised.BoardAddress, Is.EqualTo(3), "the board it came from, which the message does not carry");
        }
        finally
        {
            await manager.StopAsync(System.Threading.CancellationToken.None);
        }
    }

    [Test]
    public void AFloodOfReportsDoesNotBlockTheCaller()
    {
        // The queue is bounded and drops the oldest, because this runs on the link dispatch thread:
        // blocking it to keep a superseded status report would stall move completions and messages
        ExpansionBoardManager manager = NewManager();
        Assert.That(Enumerable.Range(0, 5000)
                              .All(_ => manager.TryEnqueue(CanMessageType.BoardStatusReportV1, 1, new byte[64])),
                    Is.True);
    }

    /// <summary>Report that a board's input changed, as an expansion board does</summary>
    private static void ReportInput(ExpansionBoardManager manager, byte board, RemoteInputHandle handle, bool active)
    {
        CanMessageInputChangedV2 changed = default;
        changed.AddEntry(handle.All, 0, 0, active);
        byte[] payload = new byte[System.Runtime.InteropServices.Marshal.SizeOf<CanMessageInputChangedV2>()];
        CanMessageSerializer.Serialize(in changed, payload);
        Assert.That(manager.TryEnqueue(CanMessageType.InputStateChangedV2, board, payload), Is.True);
    }

    /// <summary>A general-purpose input's handle, which needs nothing in the object model to be reported</summary>
    private static RemoteInputHandle InputHandle(int inputNumber)
    {
        RemoteInputHandle handle = default;
        handle.Type = (byte)RemoteInputHandle.TypeGpIn;
        handle.Major = (byte)inputNumber;
        return handle;
    }

    /// <summary>Wait until a monitor being created has taken in a report</summary>
    private static async System.Threading.Tasks.Task WaitForReportAsync(ExpansionBoardManager.MonitorCreation creation, bool reported)
    {
        using System.Threading.CancellationTokenSource cts = new(System.TimeSpan.FromSeconds(5));
        while (creation.CurrentState(!reported) != reported)
        {
            await System.Threading.Tasks.Task.Delay(10, cts.Token);
        }
    }

    [Test]
    public async System.Threading.Tasks.Task AMonitorBeingCreatedKeepsTheChangeItsBoardReportsOverTheAnswer()
    {
        ExpansionBoardManager manager = NewManager();
        await manager.StartAsync(System.Threading.CancellationToken.None);
        try
        {
            using ExpansionBoardManager.MonitorCreation creation = manager.BeginMonitorCreation(1, InputHandle(2));
            Assert.That(creation.CurrentState(true), Is.True, "with no report, the answer is the state");

            ReportInput(manager, 1, InputHandle(2), active: false);
            await WaitForReportAsync(creation, reported: false);
            Assert.That(creation.CurrentState(true), Is.False, "the report is newer than the answer");
        }
        finally
        {
            await manager.StopAsync(System.Threading.CancellationToken.None);
        }
    }

    [Test]
    public async System.Threading.Tasks.Task AMonitorBeingCreatedIgnoresOtherBoardsAndHandles()
    {
        ExpansionBoardManager manager = NewManager();
        await manager.StartAsync(System.Threading.CancellationToken.None);
        try
        {
            using ExpansionBoardManager.MonitorCreation creation = manager.BeginMonitorCreation(1, InputHandle(2));
            using ExpansionBoardManager.MonitorCreation marker = manager.BeginMonitorCreation(1, InputHandle(3));

            ReportInput(manager, 2, InputHandle(2), active: true);
            ReportInput(manager, 1, InputHandle(3), active: true);
            await WaitForReportAsync(marker, reported: true);
            Assert.That(creation.CurrentState(false), Is.False, "the same handle on another board is another input");
        }
        finally
        {
            await manager.StopAsync(System.Threading.CancellationToken.None);
        }
    }

    [Test]
    public async System.Threading.Tasks.Task AFinishedMonitorCreationNoLongerCollectsReports()
    {
        ExpansionBoardManager manager = NewManager();
        await manager.StartAsync(System.Threading.CancellationToken.None);
        try
        {
            ExpansionBoardManager.MonitorCreation finished = manager.BeginMonitorCreation(1, InputHandle(2));
            finished.Dispose();
            using ExpansionBoardManager.MonitorCreation marker = manager.BeginMonitorCreation(1, InputHandle(3));

            ReportInput(manager, 1, InputHandle(2), active: true);
            ReportInput(manager, 1, InputHandle(3), active: true);
            await WaitForReportAsync(marker, reported: true);

            using ExpansionBoardManager.MonitorCreation again = manager.BeginMonitorCreation(1, InputHandle(2));
            Assert.That(again.CurrentState(false), Is.False, "a report from before it was begun does not count");
        }
        finally
        {
            await manager.StopAsync(System.Threading.CancellationToken.None);
        }
    }
}
