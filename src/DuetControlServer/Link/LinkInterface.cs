using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetControlServer.Files;
using DuetControlServer.Link.Adapter;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Utility;
using DuetSharedLibrary;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Code = DuetControlServer.Commands.Code;

namespace DuetControlServer.Link;

/// <summary>
/// Main firmware interface
/// </summary>
/// <param name="channels">Channel manager</param>
/// <param name="linkAdapter">Firmware link adapter</param>
/// <param name="logger">Logger instance</param>
/// <param name="settings">Settings</param>
[DiagnosticsPriority(-5)]
public sealed partial class LinkInterface(
    Channel.Manager channels,
    ILinkAdapter linkAdapter,
    ILogger<LinkInterface> logger,
    IOptions<Settings> settings) : IDiagnostics
{
    // Information about the code channels
    internal int BytesReserved, BufferSpace;
    internal int MaxReportedBufferSpace;

    /// <summary>
    /// Get the maximum number of bytes that may be buffered per channel. Shares the reported firmware code buffer among
    /// the active job streams, keeping spare room for time-critical codes on other channels
    /// </summary>
    /// <param name="numJobStreams">Number of active job file streams</param>
    /// <returns>Maximum number of bytes to buffer per channel</returns>
    internal int GetMaxBufferSpacePerChannel(int numJobStreams) => (MaxReportedBufferSpace > 0) ? (MaxReportedBufferSpace - 2 * settings.Value.MaxCodeBufferSize) / numJobStreams : FallbackBufferSpacePerChannel;

    /// <summary>
    /// Fallback buffer space per channel until the firmware has reported its code buffer size
    /// </summary>
    private const int FallbackBufferSpacePerChannel = 1536;

    internal readonly Queue<ModelQueryRequest> ModelQueryRequests = new();
    internal readonly List<string> UpdatedObjectModelKeys = [];

    // Expression evaluation and variable requests
    internal readonly List<SetLastCodeResultRequest> SetLastCodeResultRequests = [];
    internal readonly List<EvaluateExpressionRequest> EvaluateExpressionRequests = [];
    internal readonly List<VariableRequest> VariableRequests = [];

    // Firmware updates
    internal readonly AsyncLock FirmwareUpdateLock = new();
    internal Stream? IapStream, FirmwareStream;
    internal TaskCompletionSource? FirmwareUpdateRequest;

    // Firmware halt/restart requests
    internal readonly AsyncLock FirmwareActionLock = new();
    internal TaskCompletionSource? FirmwareHaltRequest;
    internal TaskCompletionSource? FirmwareResetRequest;

    // Print handling
    internal readonly AsyncLock PrintStateLock = new();
    internal TaskCompletionSource? SetPrintInfoRequest;
    internal GCodeFileInfo? SetPrintInfoFile;
    internal PrintStoppedReason StopPrintReason;
    internal TaskCompletionSource? StopPrintRequest;

    // Miscellaneous requests
    internal readonly Queue<Tuple<MessageTypeFlags, string>> MessagesToSend = new();

    /// <summary>
    /// Print diagnostics of this class
    /// </summary>
    /// <param name="builder">String builder</param>
    /// <returns>Asynchronous task</returns>
    public void PrintDiagnostics(StringBuilder builder)
    {
        builder.AppendLine($"Code buffer space: {BufferSpace}");
    }

    /// <summary>
    /// Request a specific update of the object model
    /// </summary>
    /// <param name="key">Key to request</param>
    /// <param name="flags">Object model flags</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Deserialized JSON document</returns>
    public Task<byte[]> RequestObjectModel(string key, string flags, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<byte[]>(cancellationToken);
        }

        ModelQueryRequest request = new(key, flags);
        lock (ModelQueryRequests)
        {
            ModelQueryRequests.Enqueue(request);
        }
        return request.Tcs.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Evaluate an arbitrary expression
    /// </summary>
    /// <param name="channel">Where to evaluate the expression</param>
    /// <param name="expression">Expression to evaluate</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Result of the evaluated expression</returns>
    /// <exception cref="CodeParserException">Failed to evaluate expression</exception>
    /// <exception cref="InvalidOperationException">Not connected over SPI</exception>
    /// <exception cref="NotSupportedException">Incompatible firmware version</exception>
    /// <exception cref="ArgumentException">Invalid parameter</exception>
    public Task<object?> EvaluateExpressionAsync(CodeChannel channel, string expression, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<object?>(cancellationToken);
        }
        if (linkAdapter.ProtocolVersion == 1)
        {
            throw new NotSupportedException("Incompatible firmware version");
        }
        if (Encoding.UTF8.GetByteCount(expression) >= Consts.MaxExpressionLength)
        {
            throw new ArgumentException($"Expression too long (max {Consts.MaxExpressionLength} chars)", nameof(expression));
        }

        lock (EvaluateExpressionRequests)
        {
            foreach (EvaluateExpressionRequest item in EvaluateExpressionRequests)
            {
                if (item.Channel == channel && item.Expression == expression)
                {
                    // There is no reason to evaluate the same expression twice...
                    return item.Task.WaitAsync(cancellationToken);
                }
            }

            EvaluateExpressionRequest request = new(channel, expression);
            EvaluateExpressionRequests.Add(request);
            logger.LogDebug("Evaluating {Expression} on channel {Channel}", expression, channel);
            return request.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Set or delete a global or local variable
    /// </summary>
    /// <param name="channel">Where to evaluate the expression</param>
    /// <param name="createVariable">Whether the variable shall be created</param>
    /// <param name="varName">Name of the variable</param>
    /// <param name="expression">Expression to evaluate</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Result of the evaluated expression</returns>
    /// <exception cref="CodeParserException">Failed to assign or delete variable</exception>
    /// <exception cref="InvalidOperationException">Not connected over SPI</exception>
    /// <exception cref="NotSupportedException">Incompatible firmware version</exception>
    /// <exception cref="ArgumentException">Invalid parameter</exception>
    public Task<object?> SetVariableAsync(CodeChannel channel, bool createVariable, string varName, string? expression, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<object?>(cancellationToken);
        }
        if (linkAdapter.ProtocolVersion < 5)
        {
            throw new NotSupportedException("Incompatible firmware version");
        }
        if (Encoding.UTF8.GetByteCount(varName) >= Consts.MaxVariableLength)
        {
            throw new ArgumentException($"Variable too long (max {Consts.MaxVariableLength} chars)");
        }
        if (expression is not null && Encoding.UTF8.GetByteCount(expression) >= Consts.MaxExpressionLength)
        {
            throw new ArgumentException($"Expression too long (max {Consts.MaxExpressionLength} chars)");
        }

        VariableRequest request;
        lock (VariableRequests)
        {
            request = new(channel, createVariable, varName, expression);
            VariableRequests.Add(request);
            if (expression is not null)
            {
                logger.LogDebug("Setting variable {Variable} to {Expression} on channel {Channel}", varName, expression, channel);
            }
            else
            {
                logger.LogDebug("Deleting local variable {Variable} on channel {Channel}", varName, channel);
            }
        }
        return request.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Set the last code result for a specific code channel
    /// </summary>
    /// <param name="code">Code holding the result</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Asynchronous task</returns>
    public Task SetLastCodeResultAsync(Code code, CancellationToken cancellationToken = default)
    {
        if (code.Result == null)
        {
            // No result to update the code from. Most likely the code was cancelled
            return Task.CompletedTask;
        }

        CodeResult result = code.Result.Type switch
        {
            MessageType.Success => CodeResult.Ok,
            MessageType.Warning => CodeResult.Warning,
            MessageType.Error => CodeResult.Error,
            _ => throw new ArgumentOutOfRangeException(nameof(code.Result), "Unknown message type"),
        };

        SetLastCodeResultRequest request;
        lock (SetLastCodeResultRequests)
        {
            request = new(code.Channel, result);
            SetLastCodeResultRequests.Add(request);
            logger.LogDebug("Setting last code result to {Result} on channel {Channel}", result, code.Channel);
        }
        return request.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Notify that an object model key has changed
    /// </summary>
    /// <param name="key">Changed key</param>
    public void ObjectModelKeyChanged(string key)
    {
        lock (UpdatedObjectModelKeys)
        {
            if (!UpdatedObjectModelKeys.Contains(key))
            {
                UpdatedObjectModelKeys.Add(key);
            }
        }
    }

    /// <summary>
    /// Wait for all pending codes of the first or last stack item to finish
    /// </summary>
    /// <param name="channel">Code channel to wait for</param>
    /// <param name="flushAll">Flush everything</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Whether the codes have been flushed successfully</returns>
    public async ValueTask<bool> FlushAsync(CodeChannel channel, bool flushAll, CancellationToken cancellationToken = default)
    {
        ValueTask<bool> flushTask;
        using (await channels[channel].LockAsync(cancellationToken))
        {
            flushTask = flushAll ? channels[channel].FlushAllAsync(cancellationToken) : channels[channel].FlushAsync(cancellationToken);
        }
        return await flushTask;
    }

    /// <summary>
    /// Wait for all pending codes to finish
    /// </summary>
    /// <param name="file">Code file</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Whether the codes have been flushed successfully</returns>
    public async ValueTask<bool> FlushAsync(CodeFile file, CancellationToken cancellationToken = default)
    {
        ValueTask<bool> flushTask;
        using (await channels[file.Channel].LockAsync(cancellationToken))
        {
            flushTask = channels[file.Channel].FlushAsync(file, cancellationToken);
        }
        return await flushTask;
    }

    /// <summary>
    /// Wait for all pending codes on the same stack level as the given code to finish.
    /// By default this replaces all expressions as well for convenient parsing by the code processors.
    /// </summary>
    /// <param name="code">Code waiting for the flush</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Whether the codes have been flushed successfully</returns>
    public async ValueTask<bool> FlushAsync(Code code, CancellationToken cancellationToken = default)
    {
        ValueTask<bool> flushTask;
        using (await channels[code.Channel].LockAsync(cancellationToken))
        {
            flushTask = (code.File == null) ? channels[code.Channel].FlushAsync(cancellationToken) : channels[code.Channel].FlushAsync(code.File, cancellationToken);
        }
        return await flushTask;
    }

    /// <summary>
    /// Copy the state from one channel processor to another
    /// </summary>
    /// <param name="from">Source channel</param>
    /// <param name="to">Target channel</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Asynchronous task</returns>
    public async Task CopyStateAsync(CodeChannel from, CodeChannel to, CancellationToken cancellationToken = default)
    {
        using (await channels[to].LockAsync(cancellationToken))
        {
            using (await channels[from].LockAsync(cancellationToken))
            {
                channels[to].CopyState(channels[from]);
            }
        }
    }

    /// <summary>
    /// Request an immediate emergency stop
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Asynchronous task</returns>
    public async Task EmergencyStopAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Task onFirmwareHalted;
        using (await FirmwareActionLock.LockAsync(cancellationToken))
        {
            FirmwareHaltRequest ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            onFirmwareHalted = FirmwareHaltRequest.Task;
        }
        await onFirmwareHalted.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Perform a firmware reset and wait for it to finish
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Asynchronous task</returns>
    public async Task ResetFirmwareAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Task onFirmwareReset;
        using (await FirmwareActionLock.LockAsync(cancellationToken))
        {
            FirmwareResetRequest ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            onFirmwareReset = FirmwareResetRequest.Task;
        }
        await onFirmwareReset.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Attempt to flag the currently executing macro file as (not) pausable
    /// </summary>
    /// <param name="channel">Code channel where the macro is being executed</param>
    /// <param name="isPausable">Whether or not the macro file is pausable</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Asynchronous task</returns>
    public async Task SetMacroPausableAsync(CodeChannel channel, bool isPausable, CancellationToken cancellationToken = default)
    {
        using (await channels[channel].LockAsync(cancellationToken))
        {
            await channels[channel].SetMacroPausable(isPausable).WaitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Update the print file info in the firmware
    /// </summary>
    /// <param name="info">Information about the selected file</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Task that completes when the print file info has been sent</returns>
    /// <exception cref="InvalidOperationException">Not connected over SPI</exception>
    /// <remarks>
    /// The returned task must not be awaited while the job processor is locked, because the link task
    /// needs that lock to abort or pause a job before it gets to send the print file info.
    /// The info is passed on rather than read from the object model, because an RRF update can reset the model's job file at any time
    /// </remarks>
    public async Task<Task> SetPrintFileInfo(GCodeFileInfo info, CancellationToken cancellationToken = default)
    {
        using (await PrintStateLock.LockAsync(cancellationToken))
        {
            SetPrintInfoFile = info;
            SetPrintInfoRequest ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return SetPrintInfoRequest.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Notify the firmware that the file print has been stopped
    /// </summary>
    /// <param name="reason">Reason why the print has stopped</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Asynchronous task</returns>
    /// <exception cref="InvalidOperationException">Not connected over SPI</exception>
    /// <exception cref="OperationCanceledException">Connection lost while trying to notify RRF</exception>
    public async Task StopPrintAsync(PrintStoppedReason reason, CancellationToken cancellationToken = default)
    {
        Task onPrintStopped;
        using (await PrintStateLock.LockAsync(cancellationToken))
        {
            StopPrintReason = reason;
            StopPrintRequest ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            onPrintStopped = StopPrintRequest.Task;
        }
        await onPrintStopped.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Class representing an acquired movement lock
    /// </summary>
    /// <param name="channel">Locked code channel</param>
    /// <param name="linkInterface">Link interface</param>
    private class MovementLock(CodeChannel channel, LinkInterface linkInterface) : IAsyncDisposable
    {
        /// <summary>
        /// Called when this instance is being disposed
        /// </summary>
        /// <returns>Asynchronous task</returns>
        public async ValueTask DisposeAsync()
        {
            GC.SuppressFinalize(this);
            await linkInterface.UnlockAll(channel);
        }
    }

    /// <summary>
    /// Lock all movement systems and wait for standstill
    /// </summary>
    /// <param name="channel">Code channel acquiring the lock</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Disposable lock object that releases the lock when disposed</returns>
    /// <exception cref="InvalidOperationException">Not connected over SPI</exception>
    /// <exception cref="OperationCanceledException">Failed to get movement lock</exception>
    public async Task<IAsyncDisposable> LockAllMovementSystemsAndWaitForStandstill(CodeChannel channel, CancellationToken cancellationToken = default)
    {
        Task<bool> lockTask;
        using (await channels[channel].LockAsync(cancellationToken))
        {
            lockTask = channels[channel].LockAllMovementSystemsAndWaitForStandstill();
        }

        if (await lockTask.WaitAsync(cancellationToken))
        {
            return new MovementLock(channel, this);
        }
        throw new OperationCanceledException();
    }

    /// <summary>
    /// Unlock all resources occupied by the given channel
    /// </summary>
    /// <param name="channel">Channel holding the resources</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Asynchronous task</returns>
    /// <exception cref="InvalidOperationException">Not connected over SPI</exception>
    internal async Task UnlockAll(CodeChannel channel, CancellationToken cancellationToken = default)
    {
        Task unlockTask;
        using (await channels[channel].LockAsync(cancellationToken))
        {
            unlockTask = channels[channel].UnlockAll();
        }
        await unlockTask.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Wait for potential firmware update to finish
    /// </summary>
    public void WaitForUpdate()
    {
        using (FirmwareUpdateLock.Lock())
        {
            // This lock is acquired as long as a firmware update is in progress; no need to do anything else
        }
    }

    /// <summary>
    /// Wait for potential firmware update to finish
    /// </summary>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Asynchronous task</returns>
    public async Task WaitForUpdateAsync(CancellationToken cancellationToken = default)
    {
        using (await FirmwareUpdateLock.LockAsync(cancellationToken))
        {
            // This lock is acquired as long as a firmware update is in progress; no need to do anything else
        }
    }

    /// <summary>
    /// Perform an update of the main firmware via IAP
    /// </summary>
    /// <param name="iapStream">IAP binary</param>
    /// <param name="firmwareStream">Firmware binary</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <exception cref="InvalidOperationException">Firmware is already being updated or not connected over SPI</exception>
    /// <returns>Asynchronous task</returns>
    public async Task UpdateFirmware(Stream iapStream, Stream firmwareStream, CancellationToken cancellationToken = default)
    {
        TaskCompletionSource tcs;
        using (await FirmwareUpdateLock.LockAsync(cancellationToken))
        {
            if (FirmwareUpdateRequest is not null)
            {
                throw new InvalidOperationException("Firmware is already being updated");
            }

            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            IapStream = iapStream;
            FirmwareStream = firmwareStream;
            FirmwareUpdateRequest = tcs;
        }
        await tcs.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Send a message to the firmware
    /// </summary>
    /// <param name="flags">Message flags</param>
    /// <param name="message">Message content</param>
    /// <exception cref="InvalidOperationException">Incompatible firmware or not connected over SPI</exception>
    /// <exception cref="NotSupportedException">Incompatible firmware version</exception>
    /// <exception cref="ArgumentException">Invalid parameter</exception>
    public void SendMessage(MessageTypeFlags flags, string message)
    {
        if (linkAdapter.ProtocolVersion == 1)
        {
            throw new NotSupportedException("Incompatible firmware version");
        }
        if (message.Length > settings.Value.MaxMessageLength)
        {
            throw new ArgumentException($"{nameof(message)} too long");
        }

        lock (MessagesToSend)
        {
            MessagesToSend.Enqueue(new Tuple<MessageTypeFlags, string>(flags, message));
        }
    }

    /// <summary>
    /// Abort all files in RRF on the given channel asynchronously
    /// </summary>
    /// <param name="channel">Channel where all the files have been aborted</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Asynchronous task</returns>
    /// <exception cref="InvalidOperationException">Not connected over SPI</exception>
    public async Task AbortAllAsync(CodeChannel channel, CancellationToken cancellationToken = default)
    {
        // Only the wait for the channel is cancellable. The abort must run to its end under the lock, and the token of the caller
        // is usually that of a code from the job, which the abort itself cancels
        bool isJobForked;
        using (await channels[channel].LockAsync(cancellationToken))
        {
            isJobForked = channels[channel].IsJobForked;
            await channels[channel].AbortAllFilesAsync();
        }

        // Aborting a job channel aborts the job, and a forked job has a second stream. Its buffered codes are never answered
        // once the firmware has stopped reading the job, so the job would not end unless that channel is aborted as well.
        // Boards without multiple motion systems have no second job channel.
        if (isJobForked && channel is CodeChannel.File or CodeChannel.File2)
        {
            CodeChannel otherChannel = (channel == CodeChannel.File) ? CodeChannel.File2 : CodeChannel.File;
            using (await channels[otherChannel].LockAsync(CancellationToken.None))
            {
                await channels[otherChannel].AbortAllFilesAsync();
            }
        }
    }

    /// <summary>
    /// Resolve the pending and buffered codes of the job channels and leave their macros, as a pause notification does.
    /// Used when a job is cancelled while a feed hold has stopped it, because no pause has cleaned up before
    /// </summary>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Asynchronous task</returns>
    public async Task InvalidateJobChannelsAsync(CancellationToken cancellationToken = default)
    {
        foreach (CodeChannel channel in new[] { CodeChannel.File, CodeChannel.File2 })
        {
            using (await channels[channel].LockAsync(cancellationToken))
            {
                channels[channel].PrintPaused();
            }
        }
    }

    /// <summary>
    /// Send a pending code to the firmware
    /// </summary>
    /// <param name="code">Code to send</param>
    /// <param name="codeLength">Length of the binary code in bytes</param>
    /// <returns>Whether the code could be sent</returns>
    internal bool SendCode(Code code, int codeLength)
    {
        if (BufferSpace > codeLength && linkAdapter.WriteCode(code))
        {
            BytesReserved += codeLength;
            BufferSpace -= codeLength;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Invalidate pending codes and code-relevant requests due to an emergency stop
    /// </summary>
    internal void InvalidateCodes()
    {
        // No longer starting or stopping a print. Must do this before aborting the print
        using (PrintStateLock.Lock())
        {
            if (SetPrintInfoRequest is not null)
            {
                SetPrintInfoRequest.SetCanceled();
                SetPrintInfoRequest = null;
                SetPrintInfoFile = null;
            }
            if (StopPrintRequest is not null)
            {
                StopPrintRequest.SetCanceled();
                StopPrintRequest = null;
            }
        }

        // Resolve pending macros, unbuffered (system) codes and flush requests
        foreach (Channel.Processor channel in channels)
        {
            using (channel.Lock())
            {
                channel.Invalidate();
            }
        }

        // RRF keeps its buffered codes across an emergency stop and only reports its buffer space again when that changes,
        // so the last reported space stays valid. Forgetting it would block every code if nothing is left to change it
        BytesReserved = 0;

        // Resolve pending code result, expression evaluation, and variable requests
        lock (SetLastCodeResultRequests)
        {
            foreach (SetLastCodeResultRequest request in SetLastCodeResultRequests)
            {
                request.SetCanceled();
            }
            SetLastCodeResultRequests.Clear();
        }

        lock (EvaluateExpressionRequests)
        {
            foreach (EvaluateExpressionRequest request in EvaluateExpressionRequests)
            {
                request.SetCanceled();
            }
            EvaluateExpressionRequests.Clear();
        }

        lock (VariableRequests)
        {
            foreach (VariableRequest request in VariableRequests)
            {
                request.SetCanceled();
            }
            VariableRequests.Clear();
        }
    }

    /// <summary>
    /// Invalidate every resource due to a disconnect or reset
    /// </summary>
    internal void Invalidate()
    {
        // Invalidate codes and code-relevant requests. RRF starts over and reports its buffer space again
        InvalidateCodes();
        BufferSpace = MaxReportedBufferSpace = 0;

        // Resolve pending object model requests
        lock (ModelQueryRequests)
        {
            foreach (ModelQueryRequest request in ModelQueryRequests)
            {
                request.Tcs.SetCanceled();
            }
            ModelQueryRequests.Clear();
        }

        lock (UpdatedObjectModelKeys)
        {
            UpdatedObjectModelKeys.Clear();
        }

        // Clear messages to send to the firmware
        lock (MessagesToSend)
        {
            MessagesToSend.Clear();
        }
    }

    /// <summary>
    /// Invalidate pending codes and code-relevant requests due to an emergency stop asynchronously
    /// </summary>
    /// <returns>Asynchronous task</returns>
    internal async Task InvalidateCodesAsync(CancellationToken cancellationToken)
    {
        // No longer starting or stopping a print. Must do this before aborting the print
        using (await PrintStateLock.LockAsync(cancellationToken))
        {
            if (SetPrintInfoRequest is not null)
            {
                SetPrintInfoRequest.SetCanceled(cancellationToken);
                SetPrintInfoRequest = null;
                SetPrintInfoFile = null;
            }
            if (StopPrintRequest is not null)
            {
                StopPrintRequest.SetCanceled(cancellationToken);
                StopPrintRequest = null;
            }
        }

        // Resolve pending macros, unbuffered (system) codes and flush requests
        foreach (Channel.Processor channel in channels)
        {
            using (await channel.LockAsync(cancellationToken))
            {
                channel.Invalidate();
            }
        }

        // RRF keeps its buffered codes across an emergency stop and only reports its buffer space again when that changes,
        // so the last reported space stays valid. Forgetting it would block every code if nothing is left to change it
        BytesReserved = 0;

        // Resolve pending code result, expression evaluation, and variable requests
        lock (SetLastCodeResultRequests)
        {
            foreach (SetLastCodeResultRequest request in SetLastCodeResultRequests)
            {
                request.SetCanceled();
            }
            SetLastCodeResultRequests.Clear();
        }

        lock (EvaluateExpressionRequests)
        {
            foreach (EvaluateExpressionRequest request in EvaluateExpressionRequests)
            {
                request.SetCanceled();
            }
            EvaluateExpressionRequests.Clear();
        }

        lock (VariableRequests)
        {
            foreach (VariableRequest request in VariableRequests)
            {
                request.SetCanceled();
            }
            VariableRequests.Clear();
        }
    }

    /// <summary>
    /// Invalidate every resource due to a disconnect or reset asynchronously
    /// </summary>
    /// <returns>Asynchronous task</returns>
    internal async Task InvalidateAsync(CancellationToken cancellationToken)
    {
        // Invalidate codes and code-relevant requests. RRF starts over and reports its buffer space again
        await InvalidateCodesAsync(cancellationToken);
        BufferSpace = MaxReportedBufferSpace = 0;

        // Resolve pending object model requests
        lock (ModelQueryRequests)
        {
            foreach (ModelQueryRequest request in ModelQueryRequests)
            {
                request.Tcs.SetCanceled(cancellationToken);
            }
            ModelQueryRequests.Clear();
        }

        lock (UpdatedObjectModelKeys)
        {
            UpdatedObjectModelKeys.Clear();
        }

        // Clear messages to send to the firmware
        lock (MessagesToSend)
        {
            MessagesToSend.Clear();
        }
    }
}
