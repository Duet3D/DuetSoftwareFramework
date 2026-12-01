using DuetAPI.ObjectModel;
using DuetControlServer.Events;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetSharedLibrary;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using DuetControlServer.Model;

namespace DuetControlServer.Link.Expansion;

/// <summary>
/// Turns the status reports the boards send into object model state
/// </summary>
/// <remarks>
/// <para>
/// The boards report on their own initiative: an announcement when one starts or regains time sync,
/// then a periodic board status report and whichever of the driver, sensor, heater, fan, input and
/// filament monitor reports apply to what it is carrying. Nothing here asks for any of it, so this is
/// a receiver rather than a poller, and the object model is the only place the information goes.
/// </para>
/// <para>
/// The controller is <c>boards[0]</c> and reports the same two things about itself over the SPI link,
/// because it is not on the CAN bus and has nothing to broadcast to. They are applied here rather
/// than beside the link so that every entry in <c>boards[]</c> is written from one task under one
/// lock, whichever wire it arrived on.
/// </para>
/// <para>
/// Reports arrive on the link dispatch thread, which also carries move completions and message
/// output, so nothing is decoded there. Messages are queued as raw payloads and applied on this
/// service's own task, which is also what keeps the object model write lock off the dispatch thread.
/// The queue is bounded and drops the oldest report when it fills: status reports are periodic, so a
/// stale one is worth less than the newest, and blocking the dispatch thread to keep it would stall
/// the link.
/// </para>
/// </remarks>
/// <param name="model">Object model</param>
/// <param name="sensorManager">Takes the sensor readings the boards report</param>
/// <param name="timeProvider">Clock the boards' silence is measured on</param>
/// <param name="logger">Logger</param>
internal sealed class ExpansionBoardManager(Model.ObjectModel model, Events.EventQueue events,
                                           ClosedLoopDataCollector closedLoopDataCollector, Heat.SensorManager sensorManager,
                                           IOptions<Settings> settings, TimeProvider timeProvider, ILogger<ExpansionBoardManager> logger) : BackgroundService
{
    /// <summary>
    /// When each board was last heard from, for the watchdog below
    /// </summary>
    private readonly long?[] _lastSeen = new long?[CanId.MaxCanAddress + 1];

    /// <summary>
    /// How many reports may be waiting before the oldest is dropped
    /// </summary>
    private const int QueueSize = 256;

    /// <summary>
    /// Where a queued report came from, which is what says how to decode it
    /// </summary>
    private enum ReportKind : byte
    {
        /// <summary>A message an expansion board broadcast on the CAN bus</summary>
        CanMessage,

        /// <summary>The controller saying what board it is, as a <see cref="Native.BoardInfoEvent"/></summary>
        ControllerInfo,

        /// <summary>The controller's own health, as a <see cref="Native.BoardStatusEvent"/></summary>
        ControllerStatus
    }

    /// <summary>
    /// A report as it came off the wire, decoded later on this service's own task
    /// </summary>
    /// <param name="Kind">Which wire it came off, and so how to read it</param>
    /// <param name="Type">CAN message type, for <see cref="ReportKind.CanMessage"/></param>
    /// <param name="Source">CAN address that sent it</param>
    /// <param name="Payload">Raw message payload, or the raw native event record</param>
    private readonly record struct Report(ReportKind Kind, CanMessageType Type, byte Source, byte[] Payload);

    private readonly Channel<Report> _reports = Channel.CreateBounded<Report>(new BoundedChannelOptions(QueueSize)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = true
    });

    /// <summary>
    /// Take a report broadcast by an expansion board
    /// </summary>
    /// <param name="type">CAN message type</param>
    /// <param name="source">CAN address that sent it</param>
    /// <param name="payload">Raw message payload</param>
    /// <returns>True if this manager consumes the message type</returns>
    /// <remarks>
    /// Called from the link dispatch thread, so this does no more than recognise the type and queue
    /// the bytes
    /// </remarks>
    public bool TryEnqueue(CanMessageType type, byte source, byte[] payload)
    {
        switch (type)
        {
            case CanMessageType.AnnounceV0:
            case CanMessageType.AnnounceV1:
            case CanMessageType.BoardStatusReportV0:
            case CanMessageType.BoardStatusReportV1:
            case CanMessageType.DriversStatusReport:
            case CanMessageType.SensorTemperaturesReport:
            case CanMessageType.HeatersStatusReport:
            case CanMessageType.FansReport:
            case CanMessageType.InputStateChangedV1:
            case CanMessageType.InputStateChangedV2:
            case CanMessageType.ClosedLoopData:
            case CanMessageType.FilamentMonitorsStatusReportV2:
            case CanMessageType.Event:
            case CanMessageType.DebugText:
                break;

            default:
                return false;
        }

        if (!_reports.Writer.TryWrite(new Report(ReportKind.CanMessage, type, source, payload)))
        {
            logger.LogWarning("Dropped a {Type} report from board {Source}", type, source);
        }
        return true;
    }

    /// <summary>
    /// Take the controller's account of what board it is
    /// </summary>
    /// <param name="record">Raw <see cref="Native.BoardInfoEvent"/> record, strings and all</param>
    /// <remarks>
    /// The controller is <c>boards[0]</c> and is not on the CAN bus, so it cannot announce itself the
    /// way an expansion board does and says this over the link instead. It arrives on the link
    /// dispatch thread like everything else, so it is queued rather than applied here
    /// </remarks>
    public void EnqueueControllerInfo(ReadOnlySpan<byte> record)
    {
        if (!_reports.Writer.TryWrite(new Report(ReportKind.ControllerInfo, default, CanId.MasterAddress, record.ToArray())))
        {
            logger.LogWarning("Dropped the controller's board info");
        }
    }

    /// <summary>
    /// Take the controller's own health report
    /// </summary>
    /// <param name="record">Raw <see cref="Native.BoardStatusEvent"/> record</param>
    /// <remarks>
    /// The counterpart of the board status report every expansion board broadcasts, for the one
    /// board that has no bus to broadcast it on
    /// </remarks>
    public void EnqueueControllerStatus(ReadOnlySpan<byte> record)
    {
        if (!_reports.Writer.TryWrite(new Report(ReportKind.ControllerStatus, default, CanId.MasterAddress, record.ToArray())))
        {
            logger.LogWarning("Dropped the controller's board status report");
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _ = WatchForSilentBoardsAsync(stoppingToken);

        await foreach (Report report in _reports.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await ApplyAsync(report, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                // One malformed report must not take the receiver down; the next one supersedes it
                logger.LogError(e, "Failed to apply a {Type} report from board {Source}",
                                report.Kind == ReportKind.CanMessage ? report.Type.ToString() : report.Kind.ToString(),
                                report.Source);
            }
        }
    }

    /// <summary>
    /// Apply one report to the object model
    /// </summary>
    /// <param name="report">The report</param>
    /// <param name="cancellationToken">Cancellation token</param>
    private async ValueTask ApplyAsync(Report report, CancellationToken cancellationToken)
    {
        switch (report.Kind)
        {
            case ReportKind.ControllerInfo:
                await ApplyControllerInfoAsync(report.Payload, cancellationToken);
                return;

            case ReportKind.ControllerStatus:
                await ApplyControllerStatusAsync(report.Payload, cancellationToken);
                return;
        }

        // Only the boards on the bus are watched for silence. The controller is the link itself, and
        // an outage there is already reported as a ControllerDisconnect; timing it out as well would
        // put boards[0] into a state meant for a board that stopped answering
        if (report.Source <= CanId.MaxCanAddress)
        {
            _lastSeen[report.Source] = timeProvider.GetTimestamp();
        }

        switch (report.Type)
        {
            case CanMessageType.AnnounceV0:
                // The older announcement says nothing about the binary the board takes, and every
                // board old enough to send one takes a .bin, which is what RepRapFirmware assumes too
                await ApplyAnnouncementAsync(report.Source,
                    CanMessageSerializer.Deserialize<CanMessageAnnounceV0>(report.Payload).BoardTypeAndFirmwareVersionString,
                    numDrivers: null, uniqueId: null, usesUf2Binary: false, cancellationToken);
                break;

            case CanMessageType.AnnounceV1:
                {
                    CanMessageAnnounceV1 announce = CanMessageSerializer.Deserialize<CanMessageAnnounceV1>(report.Payload);
                    await ApplyAnnouncementAsync(report.Source, announce.BoardTypeAndFirmwareVersionString,
                                                 announce.NumDrivers, FormatUniqueId(announce.UniqueId),
                                                 announce.UsesUf2Binary, cancellationToken);
                }
                break;

            case CanMessageType.BoardStatusReportV0:
                await ApplyBoardStatusAsync(report.Source, CanMessageSerializer.Deserialize<CanMessageBoardStatusV0>(report.Payload), cancellationToken);
                break;

            case CanMessageType.BoardStatusReportV1:
                await ApplyBoardStatusAsync(report.Source, CanMessageSerializer.Deserialize<CanMessageBoardStatusV1>(report.Payload),
                                            report.Payload, cancellationToken);
                break;

            case CanMessageType.DriversStatusReport:
                await ApplyDriversStatusAsync(report.Source, CanMessageSerializer.Deserialize<CanMessageDriversStatus>(report.Payload), cancellationToken);
                break;

            case CanMessageType.SensorTemperaturesReport:
                await ApplySensorTemperaturesAsync(report.Source, CanMessageSerializer.Deserialize<CanMessageSensorTemperatures>(report.Payload), cancellationToken);
                break;

            case CanMessageType.HeatersStatusReport:
                await ApplyHeatersStatusAsync(CanMessageSerializer.Deserialize<CanMessageHeatersStatus>(report.Payload), cancellationToken);
                break;

            case CanMessageType.FansReport:
                await ApplyFansReportAsync(CanMessageSerializer.Deserialize<CanMessageFansReport>(report.Payload), cancellationToken);
                break;

            case CanMessageType.InputStateChangedV1:
                {
                    // V1 and V2 differ in the size of their per-handle entries, so each has to be
                    // read as itself; reading one as the other silently shifts every handle
                    CanMessageInputChangedV1 changed = CanMessageSerializer.Deserialize<CanMessageInputChangedV1>(report.Payload);
                    await ApplyInputChangedAsync(report.Source, changed.States, changed.NumHandles, changed.GetEntryHandle, cancellationToken);
                }
                break;

            case CanMessageType.InputStateChangedV2:
                {
                    CanMessageInputChangedV2 changed = CanMessageSerializer.Deserialize<CanMessageInputChangedV2>(report.Payload);
                    await ApplyInputChangedAsync(report.Source, changed.States, changed.NumHandles, changed.GetEntryHandle, cancellationToken);
                }
                break;

            case CanMessageType.ClosedLoopData:
                await closedLoopDataCollector.ProcessDataAsync(report.Source,
                                                               CanMessageSerializer.Deserialize<CanMessageClosedLoopData>(report.Payload),
                                                               report.Payload, cancellationToken);
                break;

            case CanMessageType.FilamentMonitorsStatusReportV2:
                logger.LogDebug("Filament monitor status from board {Source} is not applied yet: sensors.filamentMonitors[] is keyed by extruder, which needs the filament monitor configuration M591 does not write yet",
                                report.Source);
                break;

            case CanMessageType.Event:
                {
                    CanMessageEvent canEvent = CanMessageSerializer.Deserialize<CanMessageEvent>(report.Payload);
                    events.Raise(new MachineEvent(canEvent.EventType, canEvent.EventParam, report.Source,
                                                  canEvent.DeviceNumber, canEvent.TextString));
                }
                break;

            case CanMessageType.DebugText:
                logger.LogDebug("Board {Source}: {Text}", report.Source,
                                CanMessageSerializer.Deserialize<CanMessageDebugText>(report.Payload).TextString);
                break;
        }
    }

    /// <summary>
    /// Record a board that has just announced itself
    /// </summary>
    /// <param name="source">CAN address of the board</param>
    /// <param name="description">Board type, firmware version and firmware date, separated by pipes</param>
    /// <param name="numDrivers">How many drivers it carries, if it said</param>
    /// <param name="uniqueId">Its unique id, if it said</param>
    /// <param name="usesUf2Binary">Whether its firmware binary is a .uf2 rather than a .bin</param>
    /// <param name="cancellationToken">Cancellation token</param>
    private async ValueTask ApplyAnnouncementAsync(byte source, string description, byte? numDrivers, string? uniqueId,
                                                   bool usesUf2Binary, CancellationToken cancellationToken)
    {
        // Duet3Expansion sends "<board type>|<firmware version>|<firmware date>"
        string[] parts = description.Split('|');

        bool wasRunning;
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Board board = GetOrCreateBoard(source);
            wasRunning = board.State == BoardState.Running;
            board.ShortName = parts.Length > 0 ? parts[0] : string.Empty;
            board.Name = ExpansionBoardName(board.ShortName);
            board.FirmwareFileName = ExpansionFirmwareFileName(board.ShortName, usesUf2Binary);
            board.FirmwareVersion = parts.Length > 1 ? parts[1] : string.Empty;
            board.FirmwareDate = parts.Length > 2 ? parts[2] : string.Empty;
            board.State = BoardState.Running;

            if (uniqueId is not null)
            {
                board.UniqueId = uniqueId;
            }

            if (numDrivers is not null)
            {
                board.MaxMotors = numDrivers.Value;
                board.Drivers ??= [];
                while (board.Drivers.Count > numDrivers.Value)
                {
                    board.Drivers.RemoveAt(board.Drivers.Count - 1);
                }
                while (board.Drivers.Count < numDrivers.Value)
                {
                    board.Drivers.Add(new Driver());
                    // TODO RRF 3.7.0-rc.1 applies a default driver mode but for boards that don't have smart drivers
                    // this is misleading. Currently there is no way for a board to inform RRF/DSF that it has non smart
                    // drivers
                }
            }
        }

        logger.LogInformation("Expansion board {Source} announced itself as {Description}", source, description);
        _lastSeen[source] = timeProvider.GetTimestamp();

        // A board announces itself when it starts and when it regains time sync. The second is a board
        // the machine thought it still had, which is a different thing worth telling a macro about
        if (wasRunning)
        {
            events.Raise(new MachineEvent(EventType.ExpansionReconnect, 0, source, 0, string.Empty));
        }
    }

    /// <summary>
    /// Apply a board status report
    /// </summary>
    /// <param name="source">CAN address of the board</param>
    /// <param name="status">The report</param>
    /// <param name="payload">The raw report, which is where the analog handle readings are</param>
    /// <param name="cancellationToken">Cancellation token</param>
    private async ValueTask ApplyBoardStatusAsync(byte source, CanMessageBoardStatusV1 status,
                                                  byte[] payload, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Board board = GetOrCreateBoard(source);
            NoteBoardIsReporting(board);

            // A report carrying a movement delay is reporting that instead of its free memory
            if (!status.HasMovementDelay)
            {
                board.FreeRam = status.NeverUsedRam;
            }

            // The readings are packed in a fixed order and only the present ones take a slot, so they
            // have to be walked in that order rather than indexed by what they are
            int index = 0;
            board.VIn = status.HasVin ? ToMinMaxCurrent(status.ShortValues[index++]) : null;
            board.V12 = status.HasV12 ? ToMinMaxCurrent(status.ShortValues[index++]) : null;
            board.McuTemp = status.HasMcuTemp ? ToMinMaxCurrent(status.ShortValues[index]) : null;

            ApplyBoardFeatures(board, status.HasAccelerometer, status.HasClosedLoop, status.HasInductiveSensor);
            ApplyAnalogHandles(status, payload);
        }
    }

    /// <summary>
    /// Record that a board sent a status report, which puts it back to running
    /// </summary>
    /// <param name="board">The board</param>
    /// <remarks>
    /// Other than one that is flashing, as in ExpansionManager::ProcessBoardStatusReport: a board goes
    /// on reporting for a moment after it agrees to update, and that is not it having finished.
    /// The caller must hold the object model write lock
    /// </remarks>
    private static void NoteBoardIsReporting(Board board)
    {
        if (board.State != BoardState.Flashing)
        {
            board.State = BoardState.Running;
        }
    }

    /// <summary>
    /// Apply the analog readings a board appends to its status report
    /// </summary>
    /// <param name="status">The report</param>
    /// <param name="payload">The raw report, which is where the readings are</param>
    /// <remarks>
    /// <para>
    /// A board status report is variable length: the packed min/current/max values are followed by
    /// one <see cref="AnalogHandleDataV1"/> per analog input the board is watching. They are not part
    /// of the fixed struct, because where they start depends on how many of Vin, V12 and MCU
    /// temperature that board has - which is why they are read from the payload rather than from a
    /// field.
    /// </para>
    /// <para>
    /// Only Z probes use analog handles, as in RepRapFirmware. This is where an analog or scanning
    /// probe's reading comes from; a digital probe reports a level through
    /// <c>InputStateChanged</c> instead
    /// </para>
    /// </remarks>
    /// <remarks>The caller must hold the object model write lock</remarks>
    private void ApplyAnalogHandles(CanMessageBoardStatusV1 status, byte[] payload)
    {
        int offset = (int)status.GetAnalogHandlesOffset();
        int entrySize = Marshal.SizeOf<AnalogHandleDataV1>();

        for (int i = 0; i < status.NumAnalogHandles && offset + entrySize <= payload.Length; i++)
        {
            AnalogHandleDataV1 data = MemoryMarshal.Read<AnalogHandleDataV1>(payload.AsSpan(offset));
            offset += entrySize;

            if (data.Handle.Type != RemoteInputHandle.TypeZprobe)
            {
                continue;
            }

            Probe? probe = data.Handle.Major < model.Sensors.Probes.Count
                ? model.Sensors.Probes[data.Handle.Major]
                : null;
            if (probe is not null)
            {
                SetProbeReading(data.Handle.Major, probe, data.Reading);
            }
        }
    }

    /// <summary>
    /// Record a probe's reading, and bring the general-purpose inputs that follow the probe into step with it
    /// </summary>
    /// <param name="probeNumber">The probe</param>
    /// <param name="probe">Its object model entry</param>
    /// <param name="reading">The reading</param>
    /// <remarks>The caller must hold the object model write lock</remarks>
    private void SetProbeReading(int probeNumber, Probe probe, int reading)
    {
        while (probe.Value.Count < 1)
        {
            probe.Value.Add(0);
        }
        probe.Value[0] = reading;
        Ports.GpInputManager.FollowProbe(model, probeNumber);
    }

    /// <summary>
    /// Apply a board status report in the older format
    /// </summary>
    /// <param name="source">CAN address of the board</param>
    /// <param name="status">The report</param>
    /// <param name="cancellationToken">Cancellation token</param>
    private async ValueTask ApplyBoardStatusAsync(byte source, CanMessageBoardStatusV0 status, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Board board = GetOrCreateBoard(source);
            NoteBoardIsReporting(board);

            int index = 0;
            board.VIn = status.HasVin ? ToMinMaxCurrent(status.Values[index++]) : null;
            board.V12 = status.HasV12 ? ToMinMaxCurrent(status.Values[index++]) : null;
            board.McuTemp = status.HasMcuTemp ? ToMinMaxCurrent(status.Values[index]) : null;

            ApplyBoardFeatures(board, status.HasAccelerometer, status.HasClosedLoop, status.HasInductiveSensor);
        }
    }

    /// <summary>
    /// Record what the controller said it is, which is what fills <c>boards[0]</c>
    /// </summary>
    /// <param name="record">Raw <see cref="Native.BoardInfoEvent"/> record, strings and all</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <remarks>
    /// Its counterpart for every other board is <see cref="ApplyAnnouncementAsync"/>. This one says
    /// more, because a board that announces itself over CAN has room for a type and a version and
    /// nothing else, while the controller is not squeezing itself into a CAN frame
    /// </remarks>
    private async ValueTask ApplyControllerInfoAsync(byte[] record, CancellationToken cancellationToken)
    {
        int headerSize = Marshal.SizeOf<Native.BoardInfoEvent>();
        if (record.Length < headerSize)
        {
            logger.LogError("Discarding a truncated controller board info record ({Length} bytes)", record.Length);
            return;
        }

        Native.BoardInfoEvent info = MemoryMarshal.Read<Native.BoardInfoEvent>(record);
        string[] strings = new string[Native.BoardInfoLengths.Length];
        int offset = headerSize;
        for (int i = 0; i < strings.Length; i++)
        {
            int length = info.TextLengths[i];
            if (offset + length > record.Length)
            {
                logger.LogError("Discarding a controller board info record that does not carry the text it claims");
                return;
            }
            strings[i] = Encoding.UTF8.GetString(record, offset, length);
            offset += length;
        }

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            // The state is the link's to say, not this report's: a report is applied on this task
            // rather than as it arrives, so one enqueued just before an outage is applied just after
            // it and would put the board back to running while the link is down
            Board board = GetOrCreateBoard(CanId.MasterAddress);
            board.Name = strings[(int)Native.BoardInfoString.Name];
            board.ShortName = strings[(int)Native.BoardInfoString.ShortName];
            board.FirmwareName = strings[(int)Native.BoardInfoString.FirmwareName];
            board.FirmwareVersion = strings[(int)Native.BoardInfoString.FirmwareVersion];
            board.FirmwareDate = strings[(int)Native.BoardInfoString.FirmwareDate];
            board.FirmwareFileName = strings[(int)Native.BoardInfoString.FirmwareFileName];

            // Null rather than empty where the controller has no such file: the object model reads
            // these as "this board cannot be updated that way", which an empty file name does not say
            board.IapFileNameSBC = NullIfEmpty(strings[(int)Native.BoardInfoString.IapFileNameSbc]);
            board.IapFileNameSD = NullIfEmpty(strings[(int)Native.BoardInfoString.IapFileNameSd]);

            // DuetCANMaster doesn't support local hardware control
            board.MaxMotors = 0;
            board.MaxHeaters = 0;
            board.SupportsDirectDisplay = false;

            board.UniqueId = info.HasUniqueId != 0 ? FormatUniqueId(info.UniqueId) : null;
        }

        logger.LogInformation("Controller is {Name} running {FirmwareName} {FirmwareVersion}",
                              strings[(int)Native.BoardInfoString.Name],
                              strings[(int)Native.BoardInfoString.FirmwareName],
                              strings[(int)Native.BoardInfoString.FirmwareVersion]);
    }

    /// <summary>
    /// Record the controller's own health, which is what keeps <c>boards[0]</c> live
    /// </summary>
    /// <param name="record">Raw <see cref="Native.BoardStatusEvent"/> record</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <remarks>
    /// The same three readings and the same free memory figure an expansion board broadcasts in
    /// <c>CanMessageBoardStatusV1</c>, for the one board that has no bus to broadcast them on
    /// </remarks>
    private async ValueTask ApplyControllerStatusAsync(byte[] record, CancellationToken cancellationToken)
    {
        if (record.Length < Marshal.SizeOf<Native.BoardStatusEvent>())
        {
            logger.LogError("Discarding a truncated controller board status record ({Length} bytes)", record.Length);
            return;
        }

        Native.BoardStatusEvent status = MemoryMarshal.Read<Native.BoardStatusEvent>(record);
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Board board = GetOrCreateBoard(CanId.MasterAddress);
            board.FreeRam = status.NeverUsedRam;
            board.McuTemp = status.HasMcuTemp != 0 ? ToMinMaxCurrent(status.McuTemp) : null;
            board.VIn = status.HasVin != 0 ? ToMinMaxCurrent(status.VIn) : null;
            board.V12 = status.HasV12 != 0 ? ToMinMaxCurrent(status.V12) : null;
            if (board.McuTemp is MinMaxCurrent mcuTemp)
            {
                sensorManager.ApplyMcuTemperature(mcuTemp.Current);
            }
        }
    }

    /// <summary>
    /// The string, or null where there is none
    /// </summary>
    /// <param name="value">The string</param>
    /// <returns>The string, or null if it is empty</returns>
    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>
    /// Record which of the optional features a board says it has
    /// </summary>
    /// <param name="board">The board</param>
    /// <param name="hasAccelerometer">Whether it has an accelerometer</param>
    /// <param name="hasClosedLoop">Whether it supports closed loop control</param>
    /// <param name="hasInductiveSensor">Whether it has an inductive sensor</param>
    /// <remarks>
    /// <para>
    /// A board repeats these in every status report, and RepRapFirmware assigns all three every time
    /// (<c>ExpansionManager::ProcessBoardStatusReport</c>): the presence of the object model entry is
    /// what tells a client the feature is there, so a board that stops claiming one has to lose it.
    /// </para>
    /// <para>
    /// An entry that is already there is left alone rather than replaced, because what it holds is
    /// the record of the runs that have been done - <c>accelerometer.runs</c>, <c>closedLoop.points</c>
    /// - and a report arriving between two runs must not reset it
    /// </para>
    /// </remarks>
    /// <remarks>The caller must hold the object model write lock</remarks>
    private static void ApplyBoardFeatures(Board board, bool hasAccelerometer, bool hasClosedLoop, bool hasInductiveSensor)
    {
        board.Accelerometer = hasAccelerometer ? board.Accelerometer ?? new Accelerometer() : null;
        board.ClosedLoop = hasClosedLoop ? board.ClosedLoop ?? new BoardClosedLoop() : null;
        board.InductiveSensor = hasInductiveSensor ? board.InductiveSensor ?? new InductiveSensor() : null;
    }

    /// <summary>
    /// Apply a driver status report
    /// </summary>
    /// <param name="source">CAN address of the board</param>
    /// <param name="status">The report</param>
    /// <param name="cancellationToken">Cancellation token</param>
    private async ValueTask ApplyDriversStatusAsync(byte source, CanMessageDriversStatus status, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Board board = GetOrCreateBoard(source);
            board.Drivers ??= [];

            int reported = Math.Min((int)status.NumDriversReported, OpenLoopStatusArray15.Length);
            while (board.Drivers.Count < reported)
            {
                board.Drivers.Add(new Driver());
            }

            for (int driver = 0; driver < reported; driver++)
            {
                // The closed-loop form carries the same status word plus the tracking data, which has
                // nowhere to go until the closed-loop configuration is ported
                board.Drivers[driver].Status = status.HasClosedLoopData
                    ? status.ClosedLoopData[driver].Status
                    : status.OpenLoopData[driver].Status;
            }
        }
    }

    /// <summary>
    /// Apply a sensor temperature report
    /// </summary>
    /// <param name="source">CAN address of the board that sent it</param>
    /// <param name="report">The report</param>
    /// <param name="cancellationToken">Cancellation token</param>
    private async ValueTask ApplySensorTemperaturesAsync(byte source, CanMessageSensorTemperatures report, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            int slot = 0;
            foreach (int sensor in SetBits(report.WhichSensors, CanSensorReportArray11.Length))
            {
                CanSensorReport sensorReport = report.TemperatureReports[slot++];
                sensorManager.ApplyRemoteReading(source, sensor, sensorReport.GetTemperature(), sensorReport.ErrorCode);
            }
        }
    }

    /// <summary>
    /// Apply a heater status report
    /// </summary>
    /// <param name="report">The report</param>
    /// <param name="cancellationToken">Cancellation token</param>
    private async ValueTask ApplyHeatersStatusAsync(CanMessageHeatersStatus report, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            int slot = 0;
            foreach (int heaterNumber in SetBits(report.WhichHeaters, CanHeaterReportArray9.Length))
            {
                CanHeaterReport heaterReport = report.Reports[slot++];
                if (Find(model.Heat.Heaters, heaterNumber) is Heater heater)
                {
                    heater.Current = heaterReport.GetTemperature();

                    // The wire value is a PWM duty cycle in 0..255 and the object model carries a fraction
                    heater.AvgPwm = heaterReport.AveragePwm / 255.0f;

                    // The board reports a HeaterMode, which is not a HeaterState: the PID modes
                    // (cooling, stable, heating) all mean "running", and whether running means
                    // active or standby is what this side commanded, not something the board knows.
                    // This is RepRapFirmware's Heater::GetStatus mapping, with the commanded
                    // active/standby flag read from the state the M-code handlers set
                    // TODO assess whether new HeaterStates are needed
                    heater.State = heaterReport.Mode switch
                    {
                        HeaterMode.Fault => HeaterState.Fault,
                        HeaterMode.Offline => HeaterState.Offline,
                        HeaterMode.Off => HeaterState.Off,
                        >= HeaterMode.Tuning0Settling => HeaterState.Tuning,
                        _ => heater.State == HeaterState.Standby ? HeaterState.Standby : HeaterState.Active
                    };
                }
            }
        }
    }

    /// <summary>
    /// Apply a fan report
    /// </summary>
    /// <param name="report">The report</param>
    /// <param name="cancellationToken">Cancellation token</param>
    private async ValueTask ApplyFansReportAsync(CanMessageFansReport report, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            int slot = 0;
            foreach (int fanNumber in SetBits(report.WhichFans, FanReportArray14.Length))
            {
                FanReport fanReport = report.FanReports[slot++];
                if (Find(model.Fans, fanNumber) is Fan fan)
                {
                    fan.ActualValue = fanReport.ActualPwm / 65535.0f;

                    // A negative RPM means the board has no tacho for that fan
                    fan.Rpm = fanReport.Rpm;
                }
            }
        }
    }

    /// <summary>
    /// Which switches of each endstop are currently closed, one bit per switch
    /// </summary>
    /// <remarks>
    /// An axis with a switch per driver has several switches under one endstop, and each reports
    /// separately. The object model has one flag for the endstop, so the switches are tracked here
    /// and the flag is whether any of them is closed - which is what
    /// <c>SwitchEndstop::Stopped</c> answers in RepRapFirmware
    /// </remarks>
    private readonly Dictionary<int, uint> _endstopSwitches = [];

    /// <summary>
    /// Which switches of one endstop are currently closed, one bit per switch
    /// </summary>
    /// <param name="axis">Axis the endstop belongs to</param>
    /// <returns>The switches, as a bitmap</returns>
    /// <remarks>
    /// <c>sensors.endstops[].triggered</c> answers whether <em>any</em> switch is closed, which is
    /// the question a single-switch axis has. An axis with a switch per driver has a different one:
    /// which motors are already down, because those are the ones that must not be moved while the
    /// others run on to their own switches. Only the arming path asks this
    /// </remarks>
    public uint GetClosedEndstopSwitches(int axis)
    {
        _endstopSwitches.TryGetValue(axis, out uint switches);
        return switches;
    }

    /// <summary>
    /// Record the state of one switch of an endstop
    /// </summary>
    /// <param name="axis">Axis the endstop belongs to</param>
    /// <param name="switchIndex">Which switch of that endstop</param>
    /// <param name="closed">Whether it is now closed</param>
    /// <returns>Whether any switch of the endstop is closed</returns>
    private bool NoteEndstopSwitch(int axis, int switchIndex, bool closed)
    {
        _endstopSwitches.TryGetValue(axis, out uint switches);
        uint bit = 1u << (switchIndex & 31);
        switches = closed ? switches | bit : switches & ~bit;
        _endstopSwitches[axis] = switches;
        return switches != 0;
    }

    /// <summary>
    /// Apply an input change notification
    /// </summary>
    /// <param name="source">CAN address of the board that sent it</param>
    /// <param name="states">Digital level of each reported handle, one per bit</param>
    /// <param name="numHandles">How many handles the message carries</param>
    /// <param name="getHandle">Reads the n'th handle</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <remarks>
    /// General-purpose inputs and endstops are applied. A Z probe handle is not: M558 has not been
    /// ported, so nothing has created the probe it would refer to.
    /// <para>
    /// This only records the state. Stopping a move on an endstop is decided by the controller.
    /// </para>
    /// </remarks>
    private async ValueTask ApplyInputChangedAsync(byte source, ushort states, byte numHandles, Func<uint, RemoteInputHandle> getHandle,
                                                   CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            // One bit of States per handle, so a message can carry no more handles than that
            int handles = Math.Min((int)numHandles, 16);
            for (int i = 0; i < handles; i++)
            {
                // Bit i of States is the digital level of the i'th handle in this message
                RemoteInputHandle handle = getHandle((uint)i);
                bool active = (states & (1 << i)) != 0;
                lock (_monitorsBeingCreated)
                {
                    if (_monitorsBeingCreated.ContainsKey((source, handle.All)))
                    {
                        _monitorsBeingCreated[(source, handle.All)] = active;
                    }
                }
                ApplyInputState(handle, active);
            }
        }
    }

    /// <summary>
    /// The input monitors boards are being asked to create, by board and handle, with the state each
    /// board has reported its input in since it was asked, or null if it has reported none
    /// </summary>
    private readonly Dictionary<(byte Board, ushort Handle), bool?> _monitorsBeingCreated = [];

    /// <summary>
    /// An input monitor a board is being asked to create
    /// </summary>
    /// <remarks>
    /// A board reads the input for its answer to the create request and reports every change after
    /// that, so a change it reports before the answer has been taken in is newer than the answer.
    /// Dispose it once the answer has been taken in or the request has failed
    /// </remarks>
    public sealed class MonitorCreation : IDisposable
    {
        private readonly ExpansionBoardManager _manager;
        private readonly (byte Board, ushort Handle) _key;

        /// <summary>
        /// Handle the monitor is created under
        /// </summary>
        public RemoteInputHandle Handle { get; }

        internal MonitorCreation(ExpansionBoardManager manager, byte board, RemoteInputHandle handle)
        {
            _manager = manager;
            _key = (board, handle.All);
            Handle = handle;
            lock (manager._monitorsBeingCreated)
            {
                manager._monitorsBeingCreated[_key] = null;
            }
        }

        /// <summary>
        /// The state the input is in now
        /// </summary>
        /// <param name="answered">The state the board answered the create request with</param>
        /// <returns>The state the board last reported, or the answer if it has reported none</returns>
        /// <remarks>The caller must hold the object model write lock, so that no report is applied in between</remarks>
        public bool CurrentState(bool answered)
        {
            lock (_manager._monitorsBeingCreated)
            {
                return _manager._monitorsBeingCreated.GetValueOrDefault(_key) ?? answered;
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            lock (_manager._monitorsBeingCreated)
            {
                _manager._monitorsBeingCreated.Remove(_key);
            }
        }
    }

    /// <summary>
    /// Start collecting the changes a board reports for an input monitor it is about to be asked to create
    /// </summary>
    /// <param name="board">CAN address of the board</param>
    /// <param name="handle">Handle the monitor is created under</param>
    /// <returns>The creation, to be disposed once the answer has been taken in or the request has failed</returns>
    public MonitorCreation BeginMonitorCreation(byte board, RemoteInputHandle handle) => new(this, board, handle);

    /// <summary>
    /// Adopt the state a board reported when an input monitor was created
    /// </summary>
    /// <param name="creation">The monitor, begun by <see cref="BeginMonitorCreation"/> before the board was asked</param>
    /// <param name="active">The state the board answered with</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>An awaitable task</returns>
    /// <remarks>
    /// <para>
    /// A board reports an input when it <em>changes</em>, so a switch that was already closed when
    /// the monitor was created never reports anything and would read as open here for as long as
    /// nobody touched it. That is the state a machine powered up resting on its endstop is in, and
    /// the consequence is a homing move that drives into a switch it is already sitting on - the
    /// axis is not held, because nothing knows it needs holding.
    /// </para>
    /// <para>
    /// The board answers the create request with the current state for exactly this reason
    /// (<c>InputMonitor::Create</c> sets <c>extra</c>), so the only thing needed is to believe it.
    /// This goes through the same bookkeeping a change does, rather than writing the object model
    /// directly, so that the seeded state and the reported state cannot disagree about an axis with
    /// more than one switch. A change the board reported before its answer was taken in is newer
    /// than the answer, and is kept
    /// </para>
    /// </remarks>
    public async ValueTask NoteMonitorCreatedAsync(MonitorCreation creation, bool active,
                                                   CancellationToken cancellationToken = default)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            ApplyInputState(creation.Handle, creation.CurrentState(active));
        }
    }

    /// <summary>
    /// Record the state of one monitored input
    /// </summary>
    /// <param name="handle">The handle it is monitored under</param>
    /// <param name="active">Its digital level</param>
    /// <remarks>The caller must hold the object model write lock</remarks>
    private void ApplyInputState(RemoteInputHandle handle, bool active)
    {
        if (handle.Type == RemoteInputHandle.TypeGpIn)
        {
            // Major is the input number, which is how M950 J registered it. A report for an input that
            // does not exist is ignored, so that a deleted input cannot come back
            if (Find(model.Sensors.GpIn, handle.Major) is GpInputPort port)
            {
                port.Value = active ? 1.0f : 0.0f;
            }
        }
        else if (handle.Type == RemoteInputHandle.TypeEndstop)
        {
            // Major is the axis the endstop belongs to, which is how M574 registered it. An axis with
            // a switch per driver reports each switch under its own minor, and any of them being
            // closed is the axis being stopped, which is how RepRapFirmware's SwitchEndstop::Stopped
            // reads it too
            Endstop? endstop = handle.Major < model.Sensors.Endstops.Count
                ? model.Sensors.Endstops[handle.Major]
                : null;
            if (endstop is not null)
            {
                endstop.Triggered = NoteEndstopSwitch(handle.Major, handle.Minor, active);
            }
        }
        else if (handle.Type == RemoteInputHandle.TypeZprobe)
        {
            // Major is the probe number, which is how M558 registered it. The board sends the level
            // of a digital probe and the reading of an analog one; both arrive here as one bit, so a
            // digital probe reads as the extremes of the analog range
            Probe? probe = handle.Major < model.Sensors.Probes.Count
                ? model.Sensors.Probes[handle.Major]
                : null;
            if (probe is not null)
            {
                SetProbeReading(handle.Major, probe, active ? Motion.RemoteProbes.MaxReading : 0);
            }
        }
    }

    /// <summary>
    /// Notice a board that has stopped reporting
    /// </summary>
    /// <param name="stoppingToken">Cancellation token</param>
    /// <returns>Asynchronous task</returns>
    /// <remarks>
    /// <para>
    /// The controller used to do this and no longer does: nothing there acted on the result, the event
    /// it raised had no consumer, and the object model this belongs in is here.
    /// </para>
    /// <para>
    /// The one thing the controller's timer had that this does not is independence from the SPI link.
    /// Reports only arrive while the link is up, so what a board was last heard from is meaningless
    /// across an outage - which is why an invalidation forgets the timestamps rather than letting the
    /// first sweep after a reconnect time out every board at once
    /// </para>
    /// </remarks>
    private async Task WatchForSilentBoardsAsync(CancellationToken stoppingToken)
    {
        TimeSpan timeout = TimeSpan.FromMilliseconds(settings.Value.ExpansionBoardTimeout);
        PeriodicTimer timer = new(TimeSpan.FromMilliseconds(settings.Value.ExpansionBoardTimeout / 4), timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                for (byte address = 0; address <= CanId.MaxCanAddress; address++)
                {
                    if (_lastSeen[address] is not long lastSeen || timeProvider.GetElapsedTime(lastSeen) < timeout)
                    {
                        continue;
                    }

                    bool wasRunning = false;
                    using (await model.AccessReadWriteAsync(stoppingToken))
                    {
                        if (FindBoard(address) is Board board && board.State == BoardState.Running)
                        {
                            board.State = BoardState.TimedOut;
                            wasRunning = true;
                        }
                    }

                    // Only once per silence: the timestamp stays until the board is heard from again,
                    // so without this every sweep would raise the same event afresh
                    _lastSeen[address] = null;
                    if (wasRunning)
                    {
                        events.Raise(new MachineEvent(EventType.ExpansionTimeout, 0, address, 0, string.Empty));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down
        }
        finally
        {
            timer.Dispose();
        }
    }

    /// <summary>
    /// Forget when each board was last heard from
    /// </summary>
    /// <remarks>
    /// Called when the link goes down, because a timestamp taken before an outage says nothing about a
    /// board that has had no way to report since
    /// </remarks>
    public void Invalidate() => Array.Clear(_lastSeen);

    /// <inheritdoc cref="Model.ObjectModel.FindBoard" />
    public Board? FindBoard(byte address) => model.FindBoard(address);

    /// <summary>
    /// Record how a board's firmware update is going
    /// </summary>
    /// <param name="address">CAN address of the board</param>
    /// <param name="state">The state the update has put it in</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Asynchronous task</returns>
    /// <remarks>
    /// The board need not be known here. One with no valid firmware fetches it from its bootloader
    /// without announcing itself first, and it has an entry from then on as in RepRapFirmware, where
    /// any state other than unknown is what makes a board an entry
    /// </remarks>
    public async ValueTask SetUpdateStateAsync(byte address, BoardState state, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            GetOrCreateBoard(address).State = state;
        }
    }

    /// <inheritdoc cref="Model.ObjectModel.GetOrCreateBoard" />
    /// <remarks>
    /// The object model owns where the entry goes, which is in CAN address order; this adds only the
    /// log line, because a board turning up is worth recording once and the object model is asked for
    /// entries by codes that are not discovering anything. The caller must hold the object model
    /// write lock
    /// </remarks>
    public Board GetOrCreateBoard(byte address)
    {
        bool isNew = FindBoard(address) is null;
        Board board = model.GetOrCreateBoard(address);
        if (isNew)
        {
            logger.LogInformation("Discovered expansion board at CAN address {Address}", address);
        }
        return board;
    }

    /// <summary>
    /// The object model entry a report is about, or null if the machine has no such device
    /// </summary>
    /// <typeparam name="T">Kind of device</typeparam>
    /// <param name="collection">Where that kind lives in the object model</param>
    /// <param name="index">Number the board reported</param>
    /// <returns>The entry, or null</returns>
    /// <remarks>
    /// A report says what a board is doing, not what the machine has: the M-code that created the
    /// device is what says that. RepRapFirmware reads its reports the same way and skips what it
    /// cannot find - <c>FansManager::ProcessRemoteFanRpms</c>, <c>Heat::ProcessRemoteHeatersReport</c>
    /// and <c>Heat::ProcessRemoteSensorsReport</c> all look the number up and do nothing when it is
    /// not there. Creating an entry instead resurrects a device that was just deleted, because a
    /// board goes on reporting one for as long as it still holds it: <c>M950 F0 C"nil"</c> put
    /// <c>fans[0]</c> back within one report interval, as a fan with no port that nothing could drive
    /// </remarks>
    private static T? Find<T>(StaticModelCollection<T?> collection, int index)
        where T : ModelObject, IStaticModelObject, new()
        => index >= 0 && index < collection.Count ? collection[index] : null;

    /// <summary>
    /// The set bit positions of a bitmap, lowest first
    /// </summary>
    /// <param name="bitmap">The bitmap</param>
    /// <param name="maxResults">How many values the message actually carries</param>
    /// <returns>The bit positions</returns>
    /// <remarks>
    /// The n'th value in one of these reports belongs to the n'th set bit, so the order matters and
    /// the count is capped by the size of the value array rather than by the bitmap
    /// </remarks>
    private static System.Collections.Generic.IEnumerable<int> SetBits(ulong bitmap, int maxResults)
    {
        int found = 0;
        for (int bit = 0; bit < 64 && found < maxResults; bit++)
        {
            if ((bitmap & (1UL << bit)) != 0)
            {
                found++;
                yield return bit;
            }
        }
    }

    /// <summary>
    /// Turn a reported minimum/current/maximum triple into its object model form
    /// </summary>
    /// <param name="value">The reported triple</param>
    /// <returns>The object model value</returns>
    private static MinMaxCurrent ToMinMaxCurrent(ShortMinCurMax value) => new()
    {
        Current = (float)value.Current,
        Min = (float)value.Minimum,
        Max = (float)value.Maximum
    };

    /// <summary>
    /// Turn the controller's own minimum/current/maximum triple into its object model form
    /// </summary>
    /// <param name="value">The reported triple, minimum first</param>
    /// <returns>The object model value</returns>
    private static MinMaxCurrent ToMinMaxCurrent(Native.MinCurMaxFloats value) => new()
    {
        Min = value[0],
        Current = value[1],
        Max = value[2]
    };

    /// <summary>
    /// Turn a reported minimum/current/maximum triple in the older format into its object model form
    /// </summary>
    /// <param name="value">The reported triple</param>
    /// <returns>The object model value</returns>
    private static MinMaxCurrent ToMinMaxCurrent(MinCurMax value) => new()
    {
        Current = value.Current,
        Min = value.Minimum,
        Max = value.Maximum
    };

    /// <summary>
    /// Prefix RepRapFirmware puts in front of an expansion board's short name to make its full name
    /// </summary>
    /// <remarks><c>ExpressionValue::ExtractRequestedPart</c>, <c>ExpansionDetail::longName</c></remarks>
    private const string ExpansionBoardNamePrefix = "Duet 3 Expansion ";

    /// <summary>
    /// Extensions of the firmware binary a Duet 3 board takes
    /// </summary>
    /// <remarks>
    /// <c>ExpressionValue::ExtractRequestedPart</c>, <c>ExpansionDetail::firmwareFileNameBin</c>. This
    /// is derived rather than reported: an expansion board names its type and nothing else, and what
    /// it is flashed with follows from that type by convention. The prefix is a setting, see
    /// <see cref="GetFirmwareFileName"/>
    /// </remarks>
    private const string BinFirmwareExtension = ".bin";
    private const string Uf2FirmwareExtension = ".uf2";

    /// <summary>
    /// The full name of an expansion board, from the short name it announced
    /// </summary>
    /// <param name="shortName">Short name the board announced</param>
    /// <returns>Its full name, or an empty string if it named no type</returns>
    private static string ExpansionBoardName(string shortName)
        => string.IsNullOrEmpty(shortName) ? string.Empty : ExpansionBoardNamePrefix + shortName;

    /// <summary>
    /// The firmware binary an expansion board takes, from the short name it announced
    /// </summary>
    /// <param name="shortName">Short name the board announced</param>
    /// <param name="usesUf2Binary">Whether the board said its binary is a .uf2</param>
    /// <returns>The file name, or an empty string if it named no type</returns>
    /// <remarks>
    /// Empty rather than a name built from nothing, because this is what the firmware updater looks
    /// a board up by: a board with no type has no binary to check, and <c>Duet3Firmware_.bin</c> is
    /// a file that does not exist rather than a board that is up to date
    /// </remarks>
    private string ExpansionFirmwareFileName(string shortName, bool usesUf2Binary)
        => string.IsNullOrEmpty(shortName)
            ? string.Empty
            : GetFirmwareFileName(FirmwareModule.Main, shortName, TakesUf2Binary(shortName, usesUf2Binary));

    /// <summary>
    /// Whether a board's main firmware is a .uf2
    /// </summary>
    /// <param name="shortName">Board type</param>
    /// <param name="usesUf2Binary">Whether the board said its binary is a .uf2</param>
    /// <returns>True if it is, false if it is a .bin</returns>
    public static bool TakesUf2Binary(string shortName, bool usesUf2Binary)
        => usesUf2Binary || (shortName == "Mini5plus");

    /// <summary>
    /// The file a firmware module of an expansion board comes from, in the firmware directory
    /// </summary>
    /// <param name="module">The main firmware or the bootloader</param>
    /// <param name="type">Board type for the main firmware, bootloader class for the bootloader</param>
    /// <param name="uf2">Whether the file is a .uf2 rather than a .bin</param>
    /// <returns>The file name</returns>
    public string GetFirmwareFileName(FirmwareModule module, string type, bool uf2)
        => (module == FirmwareModule.Bootloader ? settings.Value.BootloaderFilePrefix : settings.Value.FirmwareFilePrefix)
           + type + (uf2 ? Uf2FirmwareExtension : BinFirmwareExtension);

    /// <summary>
    /// Format a board's unique id the way it is shown everywhere else
    /// </summary>
    /// <param name="uniqueId">The raw id</param>
    /// <returns>The formatted id</returns>
    private static string FormatUniqueId(ReadOnlySpan<byte> uniqueId) => Convert.ToHexStringLower(uniqueId);
}
