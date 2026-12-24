using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.Connection;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes.Meta;
using DuetControlServer.Files;
using DuetControlServer.Utility;
using DuetSharedLibrary;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DuetControlServer.Codes;

/// <summary>
/// Main class delegating parallel G/M/T-code execution
/// </summary>
/// <param name="expressions">Expression parser</param>
/// <param name="model">Object model</param>
/// <param name="lifetime">Application lifetime</param>
/// <param name="serviceProvider">Service provider</param>
[DiagnosticsPriority(0)]
public sealed class CodeProcessor(Expressions expressions, Model.ObjectModel model, IHostApplicationLifetime lifetime, IServiceProvider serviceProvider) : IDiagnostics
{
    /// <summary>
    /// Lock around the files being written
    /// </summary>
    public readonly AsyncLock[] FileLocks = [.. Enum.GetValues<CodeChannel>().Select(channel => new AsyncLock()).ToArray()];

    /// <summary>
    /// Current stream writer of the files being written to (M28/M29)
    /// </summary>
    public readonly StreamWriter?[] FilesBeingWritten = new StreamWriter[Inputs.Total];

    /// <summary>
    /// IDs of the connections that started the files being written to, so that a code stream can abandon its file when it is closed
    /// </summary>
    public readonly int[] FileWriterConnections = new int[Inputs.Total];

    /// <summary>
    /// Processors per code channel
    /// </summary>
    public readonly Lazy<ChannelProcessor[]> Processors = new(() => [.. Enum.GetValues<CodeChannel>().Select(channel => ActivatorUtilities.CreateInstance<ChannelProcessor>(serviceProvider, channel)) ]);

    /// <summary>
    /// Cancellation source for the pipelines
    /// </summary>
    private readonly CancellationTokenSource _pipelineCts = new();

    /// <summary>
    /// Token that is triggered when the pipelines stop processing codes
    /// </summary>
    /// <remarks>
    /// This comes after the application lifetime starts to stop. Services shutting down before the code processor
    /// still wait for their codes, and a cancelled code only completes when it reaches the last stage
    /// </remarks>
    public CancellationToken PipelinesStopping => _pipelineCts.Token;

    /// <summary>
    /// Stop processing codes
    /// </summary>
    public void StopPipelines() => _pipelineCts.Cancel();

    /// <summary>
    /// Get diagnostics from every channel processor
    /// </summary>
    /// <param name="builder">String builder to write to</param>
    public void PrintDiagnostics(StringBuilder builder)
    {
        foreach (ChannelProcessor processor in Processors.Value)
        {
            processor.Diagnostics(builder);
        }
    }

    /// <summary>
    /// Get the pipeline state of the firmware stage from a given channel
    /// </summary>
    /// <param name="channel"></param>
    public Pipelines.PipelineStackItem GetFirmwareState(CodeChannel channel) => Processors.Value[(int)channel].FirmwareStackItem;

    /// <summary>
    /// Push a new state on the stack of a given channel procesor. Only to be used by the SPI channel processor!
    /// </summary>
    /// <param name="channel">Code channel</param>
    /// <param name="file">Optional file</param>
    /// <returns>Pipeline state</returns>
    public Pipelines.PipelineStackItem Push(CodeChannel channel, CodeFile? file = null) => Processors.Value[(int)channel].Push(file);

    /// <summary>
    /// Push a new state on the stack of a given pipeline. Only to be used by the SPI channel processor!
    /// </summary>
    /// <param name="channel">Code channel</param>
    public void Pop(CodeChannel channel) => Processors.Value[(int)channel].Pop();

    /// <summary>
    /// Assign the job file to the given channel. Only used by the job tasks!
    /// </summary>
    /// <param name="channel">Code channel</param>
    /// <param name="file">Job file</param>
    public void SetJobFile(CodeChannel channel, CodeFile? file) => Processors.Value[(int)channel].SetJobFile(file);

    /// <summary>
    /// Update the commanded motion system of a code channel after M596 was executed on it
    /// </summary>
    /// <param name="channel">Code channel the M596 was executed on</param>
    /// <param name="queueNumber">New commanded motion system number</param>
    /// <param name="jobFilePosition">Position of the M596 in the job file or null if it did not come from there</param>
    public void SetCommandedQueue(CodeChannel channel, int queueNumber, long? jobFilePosition = null) => Processors.Value[(int)channel].SetCommandedQueue(queueNumber, jobFilePosition);

    /// <summary>
    /// Called when a pause takes the job file of a file channel back to the given position
    /// </summary>
    /// <param name="channel">File channel</param>
    /// <param name="jobFilePosition">Position in the job file to carry on from</param>
    public void JobFileRewound(CodeChannel channel, long jobFilePosition) => Processors.Value[(int)channel].JobFileRewound(jobFilePosition);

    /// <summary>
    /// Update the executing states of the file channels when the file input reader is forked (M606 S1) or un-forked (end of job)
    /// </summary>
    /// <param name="forked">Whether the file input reader is forked</param>
    public void SetFileStreamsForked(bool forked)
    {
        ChannelProcessor file = Processors.Value[(int)CodeChannel.File], file2 = Processors.Value[(int)CodeChannel.File2];
        if (forked)
        {
            file2.CopyCommandedQueuesFrom(file);
        }
        file.ExecuteAllCommands = file2.ExecuteAllCommands = !forked;
    }

    /// <summary>
    /// Wait for all pending codes to finish
    /// </summary>
    /// <param name="channel">Code channel to wait for</param>
    /// <param name="flushAll">Flush all codes on all stack levels</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Whether the codes have been flushed successfully</returns>
    public ValueTask<bool> FlushAsync(CodeChannel channel, bool flushAll = false, CancellationToken cancellationToken = default) => Processors.Value[(int)channel].FlushAsync(flushAll, cancellationToken);

    /// <summary>
    /// Wait for all pending codes of the given file to finish
    /// </summary>
    /// <param name="file">Code file</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Whether the codes have been flushed successfully</returns>
    public ValueTask<bool> FlushAsync(CodeFile file, CancellationToken cancellationToken = default) => Processors.Value[(int)file.Channel].FlushAsync(file, cancellationToken);

    /// <summary>
    /// Wait for all pending codes on the same stack level as the given code to finish.
    /// By default this replaces all expressions as well for convenient parsing by the code processors.
    /// </summary>
    /// <param name="code">Code waiting for the flush</param>
    /// <param name="evaluateExpressions">Evaluate all expressions when pending codes have been flushed</param>
    /// <param name="evaluateAll">Evaluate the expressions or only SBC fields if evaluateExpressions is set to true</param>
    /// <param name="syncFileStreams">Whether the file streams are supposed to be synchronized (if applicable)</param>
    /// <param name="ifExecuting">Return true only if the corresponding code input is actually active (ignored if syncFileStreams is true)</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Whether the codes have been flushed successfully</returns>
    public async ValueTask<bool> FlushAsync(Commands.Code code, bool evaluateExpressions = true, bool evaluateAll = true, bool syncFileStreams = false, bool ifExecuting = true, CancellationToken cancellationToken = default)
    {
        // Wait for the pending codes on this channel to go
        if (!await Processors.Value[(int)code.Channel].FlushAsync(code, cancellationToken))
        {
            return false;
        }

        // See if any expressions need to be evaluated
        if (evaluateExpressions)
        {
            // Code is about to be processed internally, evaluate potential expressions
            await expressions.EvaluateAsync(code, evaluateAll, cancellationToken);
        }

        if (syncFileStreams && code.IsFromFileChannel)
        {
            // Wait for both file streams to reach the same position
            if (await DoSyncAsync(code, cancellationToken))
            {
                await code.UpdateNextFilePositionAsync(cancellationToken);
                return true;
            }
            return false;
        }
        else if (ifExecuting && model.MultipleMotionSystemsConfigured)
        {
            // Make sure the current code channel is executing G/M/T-codes.
            // This check is only needed with multiple motion systems where a channel
            // may be inactive because it belongs to a different motion system
            if (!Processors.Value[(int)code.Channel].IsExecuting)
            {
                return false;
            }
        }

        // Done
        await code.UpdateNextFilePositionAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Start the execution of a given code
    /// </summary>
    /// <param name="code">Code to enqueue</param>
    /// <returns>Asynchronous task</returns>
    public async ValueTask StartCodeAsync(Commands.Code code)
    {
        ChannelProcessor processor = Processors.Value[(int)code.Channel];
        PipelineStage stage = PipelineStage.Start;

        // M122 reports via multiple sub-functions and M409 may be answered by the firmware, so their replies span several data transfers.
        // No further code may be sent until they have been resolved, else a message box or macro request from the next code overtakes the missing chunks
        if (code.Type == CodeType.MCode && code.MajorNumber is 122 or 409)
        {
            code.Flags |= CodeFlags.Unbuffered;
        }

        // Deal with priority codes
        if (code.Flags.HasFlag(CodeFlags.IsPrioritized))
        {
            // Process this priority code here if it is idle or from the firmware (firmware codes must not change channel)
            if (code.Flags.HasFlag(CodeFlags.IsFromFirmware) || processor.IsIdle(code))
            {
                await processor.WriteCodeAsync(code, stage);
                return;
            }

            // Otherwise move it to another idle code channel with the same emulation type (if possible)
            using (await model.AccessReadOnlyAsync())
            {
                Compatibility compatibility = model.Inputs[code.Channel]?.Compatibility ?? Compatibility.RepRapFirmware;
                for (int input = 0; input < Inputs.Total; input++)
                {
                    CodeChannel channel = (CodeChannel)input;
                    if (channel != code.Channel && channel is not CodeChannel.File and not CodeChannel.File2)
                    {
                        ChannelProcessor next = Processors.Value[input];
                        if (model.Inputs[channel]?.Compatibility == compatibility && next.IsIdle(code))
                        {
                            code.Channel = channel;
                            await next.WriteCodeAsync(code, stage); // This can't block if the channel is idle
                            return;
                        }
                    }
                }
            }

            // Otherwise move it to an arbitrary idle code channel (if possible)
            for (int input = 0; input < Inputs.Total; input++)
            {
                CodeChannel channel = (CodeChannel)input;
                if (channel != code.Channel && channel is not CodeChannel.File and not CodeChannel.File2)
                {
                    ChannelProcessor next = Processors.Value[input];
                    if (next.IsIdle(code))
                    {
                        code.Channel = channel;
                        await next.WriteCodeAsync(code, stage);
                        return;
                    }
                }
            }

            // Log a warning if that failed
            processor.Logger.LogWarning("Failed to move priority code {Code} to an empty code channel because all of them are occupied", code);
        }

        // Deal with codes from code interceptors
        Commands.Code? codeBeingIntercepted = IPC.Processors.CodeInterception.GetCodeBeingIntercepted(code.Connection, out InterceptionMode mode);
        if (codeBeingIntercepted is not null)
        {
            // Make sure new codes from macros go the same route as regular macro codes
            if (code.Channel == codeBeingIntercepted.Channel && codeBeingIntercepted.Flags.HasFlag(CodeFlags.IsFromMacro))
            {
                code.Flags |= CodeFlags.IsFromMacro;
                code.File = codeBeingIntercepted.File;
            }

            // Skip start or pre stage if a new code from an active interception targets the same channel. That stage may be blocking when we get here
            if (codeBeingIntercepted.Channel == code.Channel)
            {
                stage = (mode == InterceptionMode.Pre) ? PipelineStage.ProcessInternally : PipelineStage.Pre;
            }
        }

        // Forward the code to the requested pipeline.
        // If it is marked to bypass the internal processing, send it straight to the Post stage to avoid
        // a potential deadlock when this code is started from within an internal processing handler
        if (code.Flags.HasFlag(CodeFlags.IsInternallyProcessed))
        {
            stage = PipelineStage.Post;
        }
        code.Stage = stage;
        await processor.WriteCodeAsync(code, stage);
    }

    /// <summary>
    /// Cancel a given code
    /// </summary>
    /// <param name="code">Code to cancel</param>
    /// <param name="e">Optional exception causing the cancellation</param>
    public void CancelCode(Commands.Code code, Exception? e = null)
    {
        code.Result = null;
        if (e is not null and not OperationCanceledException)
        {
            code.SetException(e);
        }
        CodeCompleted(code);
    }

    /// <summary>
    /// List of cancellation tokens to cancel pending codes while they are waiting for their execution
    /// </summary>
    /// <remarks>
    /// While it may appear nicer to move the cancellation functionality to the code pipeline itself,
    /// this coule lead to performance issues or unexpected behaviour due to intercepted codes. So leave it here for now
    /// </remarks>
    public readonly CancellationTokenSource[] CancellationTokenSources = [.. Enum.GetValues<CodeChannel>().Select(channel => CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping)) ];

    /// <summary>
    /// Cancel pending codes of the given channel
    /// </summary>
    /// <param name="channel">Channel to cancel codes from</param>
    public void CancelPending(CodeChannel channel)
    {
        lock (CancellationTokenSources)
        {
            // Cancel and dispose the existing CTS
            CancellationTokenSource oldTcs = CancellationTokenSources[(int)channel];
            oldTcs.Cancel();
            oldTcs.Dispose();

            // Create a new one
            CancellationTokenSources[(int)channel] = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        }
    }

    /// <summary>
    /// Execute a given code on a given pipeline stage
    /// </summary>
    /// <param name="code">Code to enqueue</param>
    public void CodeCompleted(Commands.Code code) => Processors.Value[(int)code.Channel].WriteCode(code, PipelineStage.Executed);

    /// <summary>
    /// Dictionary of codes vs. synchronization tasks
    /// </summary>
    private readonly Dictionary<Commands.Code, TaskCompletionSource<bool>> _syncRequests = [];

    /// <summary>
    /// Synchronize the File and File2 code streams, may only be called when a job is live
    /// </summary>
    /// <param name="code">Code to synchronize at</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>True if the sync request was successful, false otherwise</returns>
    /// <remarks>
    /// This must be called while the Job class is NOT locked and it must be called from the same
    /// code on File *AND* File2, else the sync request is never resolved (or at least not before the file is cancelled)
    /// </remarks>
    public async Task<bool> DoSyncAsync(Commands.Code code, CancellationToken cancellationToken = default)
    {
        if (!code.IsFromFileChannel)
        {
            throw new ArgumentException("Code is not from a file channel");
        }
        if (code.FilePosition is null)
        {
            throw new ArgumentException("Code has no file position and cannot be used for sync requests", nameof(code));
        }

        if (!Processors.Value[(int)CodeChannel.File].HasValidJobFile || !Processors.Value[(int)CodeChannel.File2].HasValidJobFile)
        {
            // There is nothing to sync if the files have finished or if there is only one file stream...
            return true;
        }

        Task<bool> syncTask;
        lock (_syncRequests)
        {
            foreach (Commands.Code item in _syncRequests.Keys)
            {
                if (code.Channel != item.Channel && code.FilePosition == item.FilePosition)
                {
                    _syncRequests[item].TrySetResult(true);
                    _syncRequests.Remove(item);
                    return true;
                }
            }

            TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _syncRequests.Add(code, tcs);
            syncTask = tcs.Task;
        }
        return await syncTask;
    }

    /// <summary>
    /// Resolve all sync requests that are after the given file position
    /// </summary>
    /// <param name="filePosition">File position</param>
    public void ResolveSyncRequestsAfter(long filePosition)
    {
        lock (_syncRequests)
        {
            foreach (Commands.Code code in _syncRequests.Keys.ToList())
            {
                if (code.FilePosition >= filePosition)
                {
                    _syncRequests[code].TrySetResult(false);
                    _syncRequests.Remove(code);
                }
            }
        }
    }

    /// <summary>
    /// Resolve all sync requests for a given file
    /// </summary>
    /// <param name="file">File</param>
    public void PurgeSyncRequestsFor(CodeFile file)
    {
        // Reset the job file of the channel; we only get here when it is done. Do this to avoid race conditions
        SetJobFile(file.Channel, null);

        // Remove all sync requests for this file
        lock (_syncRequests)
        {
            foreach (Commands.Code syncingCode in _syncRequests.Keys.ToArray())
            {
                if (syncingCode.File != file)
                {
                    _syncRequests[syncingCode].TrySetResult(false);
                    _syncRequests.Remove(syncingCode);
                }
            }
        }
    }
}
