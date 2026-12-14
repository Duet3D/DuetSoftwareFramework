using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Motion;
using DuetControlServer.Utility;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuetControlServer.Files.Job;

/// <summary>
/// The one task that owns the state of the job
/// </summary>
/// <remarks>
/// <para>
/// Every change of the job is a command dequeued here and performed by this task alone. No other
/// code writes job state and no caller holds a job lock: what the rest of DuetControlServer reads is
/// <see cref="State"/>, an immutable snapshot published as the last act of each transition. What is
/// accepted, what is refused and what is held is decided inside this loop from the phase it holds,
/// never by a handler reading the phase and then choosing which command to post, so no state is
/// reachable only by an interleaving.
/// </para>
/// <para>
/// The loop never waits for a macro. Anything that takes time is a <em>sequence</em>: a child task,
/// owned by this class and cancelled by it, which runs the macros and the motion steps and reports
/// what it did through <see cref="JobCommand.SequenceCompleted"/> for the loop to settle. That is
/// what keeps single ownership while a pause takes seconds, and what lets an abort be ordered
/// against a pause instead of racing it.
/// </para>
/// </remarks>
[DiagnosticsPriority(-1)]
internal sealed class JobController : BackgroundService, IAsyncDiagnostics
{
    private readonly CodeFactory _codeFactory;
    private readonly CodeProcessor _codeProcessor;
    private readonly EventLogger _eventLogger;
    private readonly FileFactory _fileFactory;
    private readonly Parser.FileInfoParser _fileInfoParser;
    private readonly JobSequences _sequences;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<JobController> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Model.ObjectModel _model;
    private readonly Settings _settings;

    /// <summary>
    /// Constructor of the job controller
    /// </summary>
    /// <param name="codeFactory">Code factory, for the readers' code pools</param>
    /// <param name="codeProcessor">Code processor</param>
    /// <param name="eventLogger">Event logger</param>
    /// <param name="fileFactory">File factory</param>
    /// <param name="fileInfoParser">File info parser</param>
    /// <param name="sequences">The macro and motion steps of each transition</param>
    /// <param name="lifetime">Host application lifetime</param>
    /// <param name="logger">Logger</param>
    /// <param name="loggerFactory">Logger factory, for the readers</param>
    /// <param name="model">Object model, for the status of the machine</param>
    /// <param name="settings">Settings</param>
    public JobController(CodeFactory codeFactory,
        CodeProcessor codeProcessor,
        EventLogger eventLogger,
        FileFactory fileFactory,
        Parser.FileInfoParser fileInfoParser,
        JobSequences sequences,
        IHostApplicationLifetime lifetime,
        ILogger<JobController> logger,
        ILoggerFactory loggerFactory,
        Model.ObjectModel model,
        IOptions<Settings> settings)
    {
        _codeFactory = codeFactory;
        _codeProcessor = codeProcessor;
        _eventLogger = eventLogger;
        _fileFactory = fileFactory;
        _fileInfoParser = fileInfoParser;
        _sequences = sequences;
        _lifetime = lifetime;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _model = model;
        _settings = settings.Value;
    }

    /// <summary>
    /// Commands waiting to be performed
    /// </summary>
    private readonly Channel<JobCommand> _commands = Channel.CreateUnbounded<JobCommand>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });

    /// <summary>
    /// What the job is doing, as one value
    /// </summary>
    /// <remarks>
    /// One field read, no lock. No combination is ever published that a single transition did not
    /// write, so a caller cannot see a job that half exists
    /// </remarks>
    public JobState State => _state;
    private volatile JobState _state = new();

    /// <summary>
    /// Whether a code is part of a simulation, which leaves the machine alone
    /// </summary>
    /// <param name="code">The code</param>
    /// <returns>True if the code comes from the file being simulated</returns>
    /// <remarks>RepRapFirmware's <c>GCodes::IsSimulating</c> as the code handlers ask it</remarks>
    public bool IsSimulating(DuetAPI.Commands.Code code) => code.IsFromFileChannel && State.IsSimulating;

    /// <summary>
    /// Whether the machine is simulating, by M37 S or by a simulated job
    /// </summary>
    /// <param name="simulationMode">The planner's M37 S mode, read under its lock</param>
    /// <returns>True while simulating</returns>
    /// <remarks>RepRapFirmware's <c>GCodes::IsSimulating</c> as the machine's own state asks it, whichever channel a code came on</remarks>
    public bool IsMachineSimulating(Motion.SimulationMode simulationMode)
        => simulationMode != Motion.SimulationMode.Off || State.IsSimulating;

    /// <summary>
    /// Token cancelled when the run that is going ends, after every stream has closed
    /// </summary>
    /// <remarks>
    /// One per run, cancelled once. Nothing has to re-read it, because nothing replaces it while the
    /// run is going, and no sequence runs under it
    /// </remarks>
    private CancellationTokenSource? _runTokenSource;

    // The sequence in flight, its token and who asked for it. Private to the loop: nothing outside
    // uses them, and a disposed source has no business in a record every reader keeps
    private Task? _sequence;
    private CancellationTokenSource? _sequenceTokenSource;
    private JobCommand? _sequenceRequest;
    private int _sequenceId;

    /// <summary>
    /// The M25 that asked for the pending pause, answered when the pause begins or is dropped
    /// </summary>
    /// <remarks>RepRapFirmware's <c>doingDeferredPause</c></remarks>
    private JobCommand? _heldPause;

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (JobCommand command in _commands.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await PerformAsync(command);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Failed to perform job command {Command}", command.GetType().Name);
                    command.Completion.TrySetException(e);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // expected on shutdown
        }
        finally
        {
            _commands.Writer.TryComplete();
        }
    }

    #region The surface the rest of DuetControlServer sees

    /// <summary>
    /// Where a stream has got to in the job file
    /// </summary>
    /// <param name="stream">Motion system</param>
    /// <returns>Byte offset, or zero if there is no such stream</returns>
    /// <remarks>The reader publishes this itself, so asking costs no command and no lock</remarks>
    public long GetFilePosition(int stream) => _state.Stream(stream)?.Reader.Position ?? 0;

    /// <summary>
    /// Select a file to print or simulate
    /// </summary>
    /// <param name="virtualFile">Virtual path of the file</param>
    /// <param name="physicalFile">Physical path of the file</param>
    /// <param name="simulating">Whether it is to be simulated rather than printed</param>
    /// <param name="updateSimulatedTime">Whether a completed simulation writes its time back</param>
    /// <param name="channel">Channel the selection was commanded from</param>
    /// <param name="startsNextRun">
    /// Whether the code goes on to start what it selected (M32, M37 P). Only read for a selection
    /// from the file channels, where it decides what the teardown does with the stored file
    /// </param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The message to report</returns>
    /// <remarks>The file is parsed and opened here, before the command is posted</remarks>
    public async ValueTask<Message> SelectFileAsync(string virtualFile, string physicalFile, bool simulating,
                                                    bool updateSimulatedTime, CodeChannel channel, bool startsNextRun,
                                                    CancellationToken cancellationToken)
    {
        GCodeFileInfo info = await _fileInfoParser.ParseAsync(physicalFile, true);
        CodeFile file = _fileFactory.Create(virtualFile, physicalFile, CodeChannel.File);
        return await PostAsync(new JobCommand.SelectFile(new JobFile(file, info, simulating, updateSimulatedTime),
                                                         channel, startsNextRun),
                               cancellationToken);
    }

    /// <summary>
    /// Start a selected job or resume a paused one
    /// </summary>
    /// <param name="channel">Channel the request came from, which <c>resume.g</c> runs on</param>
    /// <param name="runMacro">Whether to run <c>resume.g</c>, cleared by <c>M24 P0</c></param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The message to report</returns>
    public ValueTask<Message> StartOrResumeAsync(CodeChannel channel, bool runMacro, CancellationToken cancellationToken)
        => PostAsync(new JobCommand.StartOrResume(channel, runMacro), cancellationToken);

    /// <summary>
    /// Pause the job
    /// </summary>
    /// <param name="request">What kind of pause, and why</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The message to report, or an error if the job cannot be paused</returns>
    public ValueTask<Message> PauseAsync(PauseRequest request, CancellationToken cancellationToken)
        => PostAsync(new JobCommand.Pause(request), cancellationToken);

    /// <summary>
    /// Stop the job, which has to be paused unless the stop is from the job file
    /// </summary>
    /// <param name="channel">Channel the stop was commanded from, which the macro runs on</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The message to report, or an error if the job cannot be stopped</returns>
    public ValueTask<Message> StopAsync(CodeChannel channel, CancellationToken cancellationToken)
        => PostAsync(new JobCommand.Stop(channel), cancellationToken);

    /// <summary>
    /// Tear the job down because it cannot carry on, and abort the macros of a file channel
    /// </summary>
    /// <param name="channel">File channel whose macros to abort, whether or not there is a job</param>
    /// <returns>Asynchronous task</returns>
    /// <remarks>
    /// A code error, an <c>abort</c> keyword, the link going down, a shutdown. Awaited only as far as
    /// the transition: what the machine does about it is a sequence like any other
    /// </remarks>
    public async ValueTask AbortAsync(CodeChannel channel)
    {
        try
        {
            await PostAsync(new JobCommand.Abort(channel), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // The controller is shutting down, which is the same outcome
        }
        catch (ChannelClosedException)
        {
            // The same
        }
    }

    /// <summary>
    /// Tear the job down without waiting to hear that it has been
    /// </summary>
    /// <remarks>
    /// For the link dispatcher, which runs on a thread of its own and must not be held by whatever
    /// the job has in flight. The command is queued like any other, so it is still ordered against
    /// everything else the job is asked to do
    /// </remarks>
    public void Abort() => _commands.Writer.TryWrite(new JobCommand.Abort(CodeChannel.File));

    /// <summary>
    /// Fork the job onto the second file channel
    /// </summary>
    /// <param name="state">State of the job code that the second stream reads on after</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The message to report</returns>
    public ValueTask<Message> ForkAsync(CodeFileState state, CancellationToken cancellationToken)
        => PostAsync(new JobCommand.Fork(state), cancellationToken);

    /// <summary>
    /// Set where in the file a stream starts or carries on from
    /// </summary>
    /// <param name="stream">Motion system</param>
    /// <param name="position">Byte offset</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The message to report</returns>
    public ValueTask<Message> SetFilePositionAsync(int stream, long position, CancellationToken cancellationToken)
        => PostAsync(new JobCommand.SetFilePosition(stream, position), cancellationToken);

    /// <summary>
    /// Post a command and wait for the loop to answer it
    /// </summary>
    /// <param name="command">The command</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The reply</returns>
    /// <remarks>
    /// A caller that gives up does not affect what it asked for: the sequence runs under its own
    /// token, so a pause asked for from a dropped connection still finishes
    /// </remarks>
    private async ValueTask<Message> PostAsync(JobCommand command, CancellationToken cancellationToken)
    {
        await _commands.Writer.WriteAsync(command, cancellationToken);
        return await command.Completion.Task.WaitAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public ValueTask PrintDiagnosticsAsync(StringBuilder builder, CancellationToken cancellationToken)
    {
        JobState state = _state;
        if (state.File is JobFile file)
        {
            builder.Append($"File {file.File.FilePath.Virtual} is selected");
            builder.Append($", {char.ToLowerInvariant(state.Phase.ToString()[0])}{state.Phase.ToString()[1..]}");
            if (file.IsSimulating)
            {
                builder.Append(", simulating");
            }
            if (state.IsPausePending)
            {
                builder.Append(", pause pending");
            }
            builder.AppendLine();
        }
        return ValueTask.CompletedTask;
    }

    #endregion

    #region Transitions

    /// <summary>
    /// Perform one command
    /// </summary>
    /// <param name="command">The command</param>
    /// <returns>Asynchronous task</returns>
    private ValueTask PerformAsync(JobCommand command) => command switch
    {
        JobCommand.SelectFile c => OnSelectFileAsync(c),
        JobCommand.StartOrResume c => OnStartOrResumeAsync(c),
        JobCommand.Pause c => OnPauseAsync(c),
        JobCommand.Stop c => OnStopAsync(c),
        JobCommand.Abort c => OnAbortAsync(c),
        JobCommand.SetFilePosition c => OnSetFilePositionAsync(c),
        JobCommand.Fork c => OnForkAsync(c),
        JobCommand.ReaderStopped c => OnReaderStoppedAsync(c),
        JobCommand.MacroHeld c => OnMacroHeldAsync(c),
        JobCommand.ReaderFinished c => OnReaderFinishedAsync(c),
        JobCommand.ReaderFailed c => OnReaderFailedAsync(c),
        JobCommand.SequenceCompleted c => OnSequenceCompletedAsync(c),
        _ => ValueTask.CompletedTask
    };

    /// <summary>
    /// M23, M32 and M37 P: choose the file the next run reads
    /// </summary>
    private async ValueTask OnSelectFileAsync(JobCommand.SelectFile command)
    {
        JobState state = _state;
        string refusal = command.File.IsSimulating
                         ? "Cannot set file to simulate, because a file is already being printed"
                         : "Cannot set file to print, because a file is already being printed";

        if (command.Channel is CodeChannel.File or CodeChannel.File2)
        {
            // M23 or M32 from inside the job file, or from stop.g. The file is stored and taken up
            // from Idle once the run is torn down; a file already stored is displaced, and closed
            // here because nothing else holds it
            if (state.Phase is JobPhase.Running or JobPhase.Finishing)
            {
                state.NextFile?.File.File.Dispose();

                if (!command.StartsNextRun)
                {
                    // M23 only selects, and the run it was read from carries on: RepRapFirmware
                    // queues the file the same way and leaves starting it to M24 or M32
                    await PublishAsync(state with { NextFile = new NextSelection(command.File, Start: false) });
                    command.Reply(new Message());
                    return;
                }

                if (state.Phase == JobPhase.Finishing)
                {
                    // M32 from inside stop.g: the run's own stop.g and teardown are already under
                    // way, so the file is stored and FinishAsync chains it once they complete
                    await PublishAsync(state with { NextFile = new NextSelection(command.File, Start: true) });
                    command.Reply(new Message());
                    return;
                }

                // M32 chaining from a running job. RepRapFirmware's StartPrinting swaps the file in
                // place - no stop.g, no teardown, start.g only - which is the resume-after-power-fail
                // path, so the run is closed without either and the next file started from there.
                // The handler is answered at once, so nothing waits for the run it is a code of
                command.Reply(new Message());
                await ChainToNextFileAsync(state, command.File);
                return;
            }

            command.File.File.Dispose();
            command.Refuse(refusal);
            return;
        }

        if (state.IsJobInProgress)
        {
            command.File.File.Dispose();
            command.Refuse(refusal);
            return;
        }

        await AdoptAsync(command.File);
        command.Reply(new Message());
    }

    /// <summary>
    /// Make a file the one the next run reads
    /// </summary>
    /// <param name="file">The file</param>
    /// <returns>Asynchronous task</returns>
    private async ValueTask AdoptAsync(JobFile file)
    {
        // A file that was selected and never started is replaced outright
        JobState state = _state;
        await CloseStreamsAsync(state);

        await PublishAsync(new JobState
        {
            Phase = JobPhase.Selected,
            File = file,
            Streams = [NewStream(0, file.File)]
        });

        // A file is selected before M26 says where in it to start, so anything an earlier job left
        // behind belongs to that job rather than to this one
        _sequences.ForgetPreviousRun();
        await _sequences.PublishFileInfoAsync(file.Info, _lifetime.ApplicationStopping);

        _logger.LogInformation("Selected file {File}", file.File.FilePath.Virtual);
    }

    /// <summary>
    /// M24, M32 and M37: start what was selected, or resume what was paused
    /// </summary>
    private async ValueTask OnStartOrResumeAsync(JobCommand.StartOrResume command)
    {
        JobState state = _state;
        switch (state.Phase)
        {
            case JobPhase.Selected:
                await PublishAsync(state with { Phase = JobPhase.Starting, StopReason = null });
                _runTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);
                StartSequence(command, token => _sequences.StartAsync(_state, command.Channel, token));
                return;

            case JobPhase.Paused:
                await PublishAsync(state with { Phase = JobPhase.Resuming });
                StartSequence(command, token => _sequences.ResumeAsync(_state, command.RunMacro, token));
                return;

            case JobPhase.Starting:
            case JobPhase.Running:
            case JobPhase.Pausing:
            case JobPhase.Resuming:
                // TODO RRF ignores M24 only while pausing or resuming. While starting or running, StartPrinting
                // has moved fileToPrint into the file reader, so M24 is refused "Cannot print, because no file is selected!"
                // RepRapFirmware ignores a resume of a job that is already going where it was asked
                command.Reply(new Message());
                return;

            default:
                // Idle, Cancelling, Finishing and Aborting: the file is closed in every one of them
                command.Refuse("Cannot print, because no file is selected!");
                return;
        }
    }

    /// <summary>
    /// M25, M226, M600, M601 and the events that pause a job
    /// </summary>
    private async ValueTask OnPauseAsync(JobCommand.Pause command)
    {
        JobState state = _state;
        PauseRequest request = command.Request;

        if (state.Phase is JobPhase.Pausing or JobPhase.Paused or JobPhase.Resuming)
        {
            command.Refuse("Printing is already paused!");
            return;
        }
        if (state.Phase != JobPhase.Running)
        {
            command.Refuse("Cannot pause print, because no file is being printed!");
            return;
        }

        bool inMacro = _codeProcessor.IsDoingMacro(CodeChannel.File), canRestart = _codeProcessor.CanRestartMacros(CodeChannel.File);
        if (inMacro && request.Synchronous && (canRestart || request.InAnyMacro))
        {
            // The macro has reached the pause point itself, so the job stops in it as it is
            await BeginPauseAsync(command, request, inMacro: true);
            return;
        }

        // A job inside a macro that has not said it can be restarted must not be interrupted
        // part-way: the macro would be abandoned with no way to put back what it had already done.
        // Read here, inside the loop, so there is one decision point - a macro that ends before the
        // barrier arms leaves a boundary pause at the code that follows it, which is a pause either
        // way. RepRapFirmware's deferredPauseCommandPending
        if (inMacro && !canRestart)
        {
            if (request.InAnyMacro)
            {
                // Answered now, as the events that follow wait for the reply
                command.Reply(new Message());
                await PublishAsync(state with { PendingPauseInMacro = (state.PendingPauseInMacro ?? request).Serving(request) });
                if (state.PendingPauseInMacro is null)
                {
                    state.Stream(0)?.Reader.HoldMacroOrFreezeAtBoundary();
                }
                return;
            }

            if (state.PendingPause is PauseRequest held &&
                (held.Macro == PauseMacro.FilamentChange || request.Macro != PauseMacro.FilamentChange))
            {
                // A filament change takes priority over an ordinary pause and replaces it; anything
                // else is refused rather than stacked
                command.Reply(request.Synchronous ? new Message() : new Message(MessageType.Success, "Pausing is already pending"));
                return;
            }

            await PublishAsync(state with { PendingPause = request });
            state.Stream(0)?.Reader.FreezeAtBoundary();
            if (request.Synchronous)
            {
                // The macro the pause has to wait for is running the code that asked
                command.Reply(new Message());
            }
            else
            {
                _heldPause = command;
            }
            return;
        }

        await BeginPauseAsync(command, request);
    }

    /// <summary>
    /// Enter <see cref="JobPhase.Pausing"/> and run the pause sequence
    /// </summary>
    /// <param name="command">The request, or null for a pause the reader reported a boundary for</param>
    /// <param name="request">What kind of pause</param>
    /// <param name="inMacro">Whether the job stops in the macro it is in and carries on there</param>
    private async ValueTask BeginPauseAsync(JobCommand? command, PauseRequest request, bool inMacro = false)
    {
        // The finish a pause landed on top of is dropped: the reader reports Finished again once the
        // job resumes and runs out of codes a second time
        CancelSequence();

        // The freeze is the loop's, not the sequence's. Nothing more may be read or dispatched from
        // the moment the pause is accepted: a sequence is a task of its own, and the code that asked
        // for the pause would otherwise complete in the window before it started and let the reader
        // dispatch one more line - which the machine would then make, past the point being recorded
        foreach (JobStream stream in _state.Streams)
        {
            if (inMacro && (stream.Index == 0 || _codeProcessor.IsDoingMacro(stream.Channel)))
            {
                stream.Reader.HoldMacro();
            }
            else
            {
                stream.Reader.Freeze();
                stream.Reader.MacroHold.Release();
            }
        }

        request = request.Serving(_state.PendingPauseInMacro);

        // This pause serves every request made before it, except that a filament change asked for in the macro the
        // job stops in has still to be made when the macro ends
        bool keepPending = inMacro && _state.PendingPause?.Macro == PauseMacro.FilamentChange;
        await PublishAsync(_state with
        {
            Phase = JobPhase.Pausing,
            PendingPause = keepPending ? _state.PendingPause : null,
            PendingPauseInMacro = null
        });
        AnswerHeldPause();

        // A pause commanded from the job file itself is answered now rather than when the sequence
        // settles: the sequence has to wait for the code that asked to complete, and a reply held
        // until then would be a reply the code is waiting for. Where it stopped is reported through
        // the log, as it is for a pause nobody asked for
        if (request.Synchronous)
        {
            command?.Reply(new Message());
            command = null;
        }
        StartSequence(command, token => _sequences.PauseAsync(_state, request, token));
    }

    /// <summary>
    /// M0, M1 and M2
    /// </summary>
    private async ValueTask OnStopAsync(JobCommand.Stop command)
    {
        JobState state = _state;

        if (command.Channel is CodeChannel.File or CodeChannel.File2)
        {
            if (state.Phase == JobPhase.Running)
            {
                // The job reaching its end. Reading stops before the reply, so nothing more of the
                // file is dispatched while the code that asked completes; the reply comes before the
                // teardown, because the teardown has to wait for that code
                StopReading(state);
                command.Reply(new Message());
                await EndRunAsync(PrintStoppedReason.NormalCompletion);
                return;
            }
            command.Reply(new Message());
            return;
        }

        switch (state.Phase)
        {
            case JobPhase.Paused:
                await PublishAsync(state with { Phase = JobPhase.Cancelling, StopReason = PrintStoppedReason.UserCancelled });
                StopReading(_state);
                StartSequence(command, async token =>
                {
                    await CloseStreamsAsync(_state);
                    return await _sequences.StopAsync(command.Channel, PrintStoppedReason.UserCancelled, token);
                });
                return;

            default:
                command.Refuse("Pause the print before attempting to cancel it");
                return;
        }
    }

    /// <summary>
    /// A code error, an <c>abort</c>, the link going down or a shutdown
    /// </summary>
    private async ValueTask OnAbortAsync(JobCommand.Abort command)
    {
        JobState state = _state;

        // In one step, so that no macro carries on in the job and no other job starts under the abort. The reading
        // stops first, because the code that called an aborted macro ends with it
        StopReading(state);
        await _codeProcessor.AbortMacrosAsync(command.Channel);

        switch (state.Phase)
        {
            case JobPhase.Idle:
                command.Reply(new Message());
                return;

            case JobPhase.Selected:
                // Nothing was printing, so nothing is switched off. RepRapFirmware guards StopPrint's
                // heater switch-off with IsPrinting for the same reason
                await CloseStreamsAsync(state);
                await PublishAsync(new JobState());
                command.Reply(new Message());
                return;

            case JobPhase.Finishing:
                // The stop macro is cut short and never runs again; what is left is the teardown,
                // which the run cannot end without. The sequence that ran the macro unwinds first, so
                // that the next job does not start on top of it
                Task stopping = _sequence ?? Task.CompletedTask;
                CancelSequence();
                StartSequence(null, async token =>
                {
                    await stopping;
                    return await _sequences.TeardownAsync(_state, token);
                });
                command.Reply(new Message());
                return;

            case JobPhase.Aborting:
                command.Reply(new Message());
                return;

            default:
                await PublishAsync(state with { Phase = JobPhase.Aborting, PendingPause = null, PendingPauseInMacro = null });
                await DropPendingPauseAsync(state);
                if (_sequence is null)
                {
                    await EndRunAsync(PrintStoppedReason.Abort);
                }
                else
                {
                    // The sequence unwinds first, so an abort during a pause is ordered against it
                    // rather than racing it
                    CancelSequence(keepTask: true);
                }
                command.Reply(new Message());
                return;
        }
    }

    /// <summary>
    /// M26
    /// </summary>
    private async ValueTask OnSetFilePositionAsync(JobCommand.SetFilePosition command)
    {
        JobState state = _state;
        if (state.Phase is not (JobPhase.Selected or JobPhase.Paused))
        {
            command.Refuse("Not printing a file");
            return;
        }
        if (command.Position < 0 || command.Position > state.FileLength)
        {
            command.Refuse("Position is out of range");
            return;
        }

        if (state.Stream(command.Stream) is JobStream stream)
        {
            await stream.Reader.SetPositionAsync(command.Position, _lifetime.ApplicationStopping);
            if (stream.Index == 0 && state.IsPausePending)
            {
                // A filament change that waits for the end of the macro the job is moved out of
                await PublishAsync(state with { PendingPause = null });
            }
        }
        command.Reply(new Message());
    }

    /// <summary>
    /// M606 S1
    /// </summary>
    private async ValueTask OnForkAsync(JobCommand.Fork command)
    {
        JobState state = _state;
        if (state.Phase != JobPhase.Running || state.File is null)
        {
            command.Refuse("No file is selected");
            return;
        }
        if (state.Stream(1) is not null)
        {
            command.Reply(new Message());
            return;
        }

        JobStream first = state.Streams[0];
        CodeFile forked;
        using (await first.Reader.File.LockAsync(_lifetime.ApplicationStopping))
        {
            forked = _fileFactory.Fork(first.Reader.File, command.State, CodeChannel.File2);
        }

        JobStream stream = NewStream(1, forked);
        await PublishAsync(state with { Streams = state.Streams.Add(stream) });
        await stream.Reader.RunAsync(restartMacro: false, RunToken, _lifetime.ApplicationStopping);
        command.Reply(new Message());
    }

    /// <summary>
    /// A stream has come to rest at the boundary it was told to stop at
    /// </summary>
    private async ValueTask OnReaderStoppedAsync(JobCommand.ReaderStopped command)
    {
        if (_state.Phase == JobPhase.Running && _state.Stream(command.Stream) is { Reader.IsStoppedAtBoundary: true } stream)
        {
            await CarryOnFromBoundaryAsync(stream);
        }
        command.Reply(new Message());
    }

    /// <summary>
    /// Make the pause that waited for a stream to stop at the boundary, or let the stream read on
    /// </summary>
    /// <param name="stream">Stream that has stopped</param>
    /// <returns>Asynchronous task</returns>
    private async ValueTask CarryOnFromBoundaryAsync(JobStream stream)
    {
        if (stream.Index == 0 && (_state.PendingPause ?? _state.PendingPauseInMacro) is PauseRequest request)
        {
            // The macro was let finish, so the File channel is inside none by construction and
            // nothing was submitted past the last code's moves. The ring drains to rest at the
            // boundary, so the pause makes no stop and rewinds to where the reader says it is.
            // RepRapFirmware runs the pause as an M226 of the file's own
            await BeginPauseAsync(null, request with { Channel = CodeChannel.File, Synchronous = true });
            return;
        }

        // The job was paused in the macro that has ended, and the codes read ahead of it were dropped
        await stream.Reader.RewindAsync(null, _lifetime.ApplicationStopping);
        await stream.Reader.RunAsync(restartMacro: false, RunToken, _lifetime.ApplicationStopping);
    }

    /// <summary>
    /// The macro of a stream has come to rest where a pause was waiting for it to
    /// </summary>
    private async ValueTask OnMacroHeldAsync(JobCommand.MacroHeld command)
    {
        if (_state.Phase == JobPhase.Running && _state.PendingPauseInMacro is PauseRequest request)
        {
            await BeginPauseAsync(null, request with { Channel = CodeChannel.File, Synchronous = true }, inMacro: true);
        }
        command.Reply(new Message());
    }

    /// <summary>
    /// A stream has run out of codes
    /// </summary>
    private async ValueTask OnReaderFinishedAsync(JobCommand.ReaderFinished command)
    {
        command.Reply(new Message());

        JobState state = _state;
        if (state.Phase != JobPhase.Running)
        {
            return;
        }

        await PublishAsync(state with { Streams = [.. MarkFinished(state.Streams, command.Stream)] });
        foreach (JobStream stream in _state.Streams)
        {
            if (!stream.Finished)
            {
                return;
            }
        }

        // The moves the file queued last have still to be made, and the job is not over until they
        // have. The phase stays Running while they run, so a pause may still land: RepRapFirmware
        // waits for standstill at this same point, before it closes the file
        StartSequence(null, _sequences.WaitForLastMovesAsync);
    }

    /// <summary>
    /// A stream could not carry on
    /// </summary>
    private async ValueTask OnReaderFailedAsync(JobCommand.ReaderFailed command)
    {
        command.Reply(new Message());
        _logger.LogError(command.Error, "Job stream {Stream} failed", command.Stream);
        if (_state.IsProcessing || _state.IsPaused)
        {
            await OnAbortAsync(new JobCommand.Abort(CodeChannel.File));
        }
    }

    /// <summary>
    /// Settle the phase the sequence was working towards
    /// </summary>
    private async ValueTask OnSequenceCompletedAsync(JobCommand.SequenceCompleted command)
    {
        command.Reply(new Message());
        if (command.Id != _sequenceId)
        {
            // A sequence that was cancelled and replaced; its replacement settles the phase
            return;
        }

        JobCommand? request = _sequenceRequest;
        _sequence = null;
        _sequenceRequest = null;
        _sequenceTokenSource = null;

        await SettleSequenceAsync(request, command.Outcome);
    }

    /// <summary>
    /// Move the phase on to what the settled outcome says
    /// </summary>
    private async ValueTask SettleSequenceAsync(JobCommand? request, SequenceOutcome outcome)
    {
        JobState state = _state;
        switch (state.Phase)
        {
            case JobPhase.Starting:
                if (outcome.Failed)
                {
                    request?.Reply(outcome.Reply);
                    await EndRunAsync(PrintStoppedReason.Abort);
                    return;
                }
                await BeginRunningAsync(state with { Streams = [.. Starting(state.Streams)] });
                request?.Reply(outcome.Reply);
                return;

            case JobPhase.Pausing:
                // Every outcome settles to Paused, as RepRapFirmware's PauseSequenceAborted does:
                // the steps that cannot be cancelled have already run, so the machine is stopped and
                // must say so however the rest of the sequence ended
                await PublishAsync(_state with
                {
                    Phase = JobPhase.Paused,
                    Streams = [.. WithRewinds(_state.Streams, outcome.Rewinds)]
                });
                request?.Reply(outcome.Reply);
                return;

            case JobPhase.Resuming:
                if (outcome.Failed)
                {
                    await PublishAsync(_state with { Phase = JobPhase.Paused });
                    request?.Reply(outcome.Reply);
                    return;
                }
                await BeginRunningAsync(_state);
                request?.Reply(outcome.Reply);
                return;

            case JobPhase.Running:
                // The wait for the last moves. A pause that landed while they ran replaced this
                // sequence, so reaching here means the job really is over
                request?.Reply(outcome.Reply);
                await EndRunAsync(PrintStoppedReason.NormalCompletion);
                return;

            case JobPhase.Cancelling:
                // cancel.g has replaced stop.g, so the finish has only the teardown left
                request?.Reply(outcome.Reply);
                await PublishAsync(_state with { Phase = JobPhase.Finishing });
                StartSequence(null, token => _sequences.TeardownAsync(_state, token));
                return;

            case JobPhase.Aborting:
                request?.Reply(outcome.Reply);
                await EndRunAsync(PrintStoppedReason.Abort);
                return;

            case JobPhase.Finishing:
                request?.Reply(outcome.Reply);
                await FinishAsync();
                return;

            case JobPhase.Idle:
                // The stop sequence of an M0 with no job
                request?.Reply(outcome.Reply);
                return;

            default:
                request?.Reply(outcome.Reply);
                return;
        }
    }

    #endregion

    #region The steps a transition takes

    /// <summary>
    /// Tell every stream to read, and publish <see cref="JobPhase.Running"/>
    /// </summary>
    /// <param name="state">State to move on from</param>
    /// <returns>Asynchronous task</returns>
    /// <remarks>
    /// The readers are told last, so there is no window in which the job has been started or resumed
    /// and a reader has not been told, and none in which a reader reads before the head is back
    /// </remarks>
    private async ValueTask BeginRunningAsync(JobState state)
    {
        await PublishAsync(state with { Phase = JobPhase.Running });
        foreach (JobStream stream in state.Streams)
        {
            if (stream.Reader.IsReading)
            {
                // It is inside the macro it was paused in
                stream.Reader.MacroHold.Release();
            }
            else if (!stream.Reader.IsStoppedAtBoundary)
            {
                await stream.Reader.RunAsync(stream.RestartsMacro, RunToken, _lifetime.ApplicationStopping);
            }
        }
        await PublishAsync(_state with
        {
            Streams = [.. Restarted(_state.Streams)]
        });

        // The macro a stream was paused in may have ended in the meantime
        foreach (JobStream stream in state.Streams)
        {
            if (_state.Phase == JobPhase.Running && stream.Reader is { IsReading: false, IsStoppedAtBoundary: true })
            {
                await CarryOnFromBoundaryAsync(stream);
            }
        }
    }

    /// <summary>
    /// End the run: close the streams and run whatever macro the reason calls for
    /// </summary>
    /// <param name="reason">Why the run ended</param>
    /// <returns>Asynchronous task</returns>
    private async ValueTask EndRunAsync(PrintStoppedReason reason)
    {
        JobState state = _state;
        await DropPendingPauseAsync(state);
        await PublishAsync(state with { Phase = JobPhase.Finishing, StopReason = reason, PendingPause = null, PendingPauseInMacro = null });
        StopReading(_state);

        _logger.LogInformation(reason switch
        {
            PrintStoppedReason.UserCancelled => "Cancelled job file",
            PrintStoppedReason.Abort => "Aborted job file",
            _ => "Finished job file"
        });

        StartSequence(null, async token =>
        {
            try
            {
                // The streams are closed on the sequence rather than in the loop: closing waits for
                // the codes in flight, and one of them may be the very code that ended the run
                await CloseStreamsAsync(_state);
                await _sequences.StopAsync(CodeChannel.File, reason, token);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                // The stop half failing - the link dropping mid-abort, say - must not cost the run
                // its teardown: the object model has to say the job is over whatever state the
                // machine is in. A cancelled sequence still propagates, because whoever cancelled
                // it owns what follows
                _logger.LogError(e, "The stop step of the run's end failed; tearing the run down anyway");
            }
            return await _sequences.TeardownAsync(_state, token);
        });
    }

    /// <summary>
    /// Close a running job in place and chain into the file an M32 in it chose
    /// </summary>
    /// <param name="state">State the run is chaining from</param>
    /// <param name="next">The file to start once the run is closed</param>
    /// <returns>Asynchronous task</returns>
    /// <remarks>
    /// RepRapFirmware's <c>StartPrinting</c>, which chains one print to another (the
    /// resume-after-power-fail path) by swapping the file and running <c>start.g</c> only: no
    /// <c>stop.g</c>, no print-monitor teardown, so <c>lastFileName</c> and the duration fields are
    /// left for the chained run to overwrite. The close still runs on a sequence because it waits
    /// for the codes in flight, one of which is the M32 that asked for the chain
    /// </remarks>
    private async ValueTask ChainToNextFileAsync(JobState state, JobFile next)
    {
        await DropPendingPauseAsync(state);
        await PublishAsync(state with
        {
            Phase = JobPhase.Finishing,
            StopReason = PrintStoppedReason.NormalCompletion,
            PendingPause = null,
            PendingPauseInMacro = null,
            NextFile = new NextSelection(next, Start: true)
        });
        StopReading(_state);
        _logger.LogInformation("Chaining to file {File}", next.File.FilePath.Virtual);

        StartSequence(null, async token =>
        {
            await CloseStreamsAsync(_state);
            return new SequenceOutcome(new Message(), Failed: false);
        });
    }

    /// <summary>
    /// Publish <see cref="JobPhase.Idle"/> and start whatever M32 selected while the run was going
    /// </summary>
    /// <returns>Asynchronous task</returns>
    private async ValueTask FinishAsync()
    {
        JobState state = _state;
        await CloseStreamsAsync(state);

        _runTokenSource?.Cancel();
        _runTokenSource?.Dispose();
        _runTokenSource = null;

        NextSelection? next = state.NextFile;
        await PublishAsync(new JobState());

        if (next is not null)
        {
            // The stored file is taken up from Idle, by the same transitions every other caller
            // goes through: an M32 chains straight into it, an M23 leaves it selected for M24
            await AdoptAsync(next.File);
            if (next.Start)
            {
                await OnStartOrResumeAsync(new JobCommand.StartOrResume(CodeChannel.File, RunMacro: true));
            }
        }
    }

    /// <summary>
    /// Start a sequence and remember who is waiting for it
    /// </summary>
    /// <param name="request">The command to answer when it settles, or null if nobody is waiting</param>
    /// <param name="body">What the sequence does</param>
    /// <remarks>
    /// Its token is its own, linked to <c>ApplicationStopping</c> and to nothing else, so a caller
    /// that dies while awaiting its reply does not affect what it asked for
    /// </remarks>
    private void StartSequence(JobCommand? request, Func<CancellationToken, Task<SequenceOutcome>> body)
    {
        if (_sequence is not null)
        {
            // Enforced rather than assumed: a sequence that was silently replaced would keep
            // running with nothing to answer its caller. Whoever starts one either waited for the
            // settle or cancelled the predecessor
            throw new InvalidOperationException("A sequence is already in flight");
        }

        CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);
        _sequenceTokenSource = source;
        _sequenceRequest = request;
        _sequence = RunSequenceAsync(++_sequenceId, body, source);
    }

    /// <summary>
    /// Run a sequence and report what it did
    /// </summary>
    /// <remarks>
    /// The source is disposed here rather than by whoever cancels it: a cancelled sequence is still
    /// unwinding, and a token whose source has gone is one it cannot ask about
    /// </remarks>
    private async Task RunSequenceAsync(int id, Func<CancellationToken, Task<SequenceOutcome>> body,
                                        CancellationTokenSource source)
    {
        SequenceOutcome outcome;
        try
        {
            outcome = await body(source.Token);
        }
        catch (OperationCanceledException)
        {
            outcome = new SequenceOutcome(new Message(), Failed: true);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Job sequence failed");
            outcome = new SequenceOutcome(new Message(MessageType.Error, e.Message), Failed: true);
        }
        finally
        {
            source.Dispose();
        }

        try
        {
            await _commands.Writer.WriteAsync(new JobCommand.SequenceCompleted(id, outcome));
        }
        catch (ChannelClosedException)
        {
            // The controller has shut down
        }
    }

    /// <summary>
    /// Cancel the sequence in flight
    /// </summary>
    /// <param name="keepTask">
    /// Whether to leave the task in place so that its completion still settles a phase, which is
    /// what makes an abort wait for a pause to unwind
    /// </param>
    private void CancelSequence(bool keepTask = false)
    {
        try
        {
            _sequenceTokenSource?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The sequence finished as this was deciding to cancel it, which is the outcome asked for
        }
        if (!keepTask)
        {
            _sequenceRequest?.Reply(new Message());
            _sequence = null;
            _sequenceRequest = null;
            _sequenceId++;
        }
    }

    /// <summary>
    /// Say that a pause the job never got far enough to make will not happen
    /// </summary>
    /// <param name="state">State the run is ending from</param>
    /// <returns>Asynchronous task</returns>
    /// <remarks>
    /// The operator asked for a pause rather than for the job to finish, so it is said out loud
    /// </remarks>
    private async ValueTask DropPendingPauseAsync(JobState state)
    {
        AnswerHeldPause();
        if (state.PendingPauseInMacro is not null)
        {
            // Nor does it hold the macros any longer
            foreach (JobStream stream in state.Streams)
            {
                stream.Reader.MacroHold.Release();
            }
        }
        if (state.IsPausePending)
        {
            await _eventLogger.LogOutputAsync(MessageType.Warning,
                                              "Pause request dropped because the job ended before it could be actioned");
        }
    }

    /// <summary>
    /// Answer the M25 that asked for the pending pause
    /// </summary>
    private void AnswerHeldPause()
    {
        _heldPause?.Reply(new Message());
        _heldPause = null;
    }

    /// <summary>
    /// Stop every stream reading, without waiting for what is in flight
    /// </summary>
    private static void StopReading(JobState state)
    {
        foreach (JobStream stream in state.Streams)
        {
            stream.Reader.StopReading();
        }
    }

    /// <summary>
    /// Build a reader for a stream of the job
    /// </summary>
    private JobStream NewStream(int index, CodeFile file)
    {
        JobReader reader = new(index, file, _commands.Writer, _codeFactory, _codeProcessor, _eventLogger,
                               _loggerFactory.CreateLogger<JobReader>(), _settings.BufferedPrintCodes);
        return new JobStream(index, file.Channel, reader, RestartsMacro: false, Finished: false);
    }

    /// <summary>
    /// Close every stream of a state and forget them
    /// </summary>
    private static async ValueTask CloseStreamsAsync(JobState state)
    {
        foreach (JobStream stream in state.Streams)
        {
            await stream.Reader.CloseAsync();
        }
    }

    /// <summary>
    /// The streams as a run that has not begun starts them
    /// </summary>
    /// <remarks>RepRapFirmware's <c>StartPrinting</c> takes a start from an offset for a restart</remarks>
    private static IEnumerable<JobStream> Starting(ImmutableArray<JobStream> streams)
    {
        foreach (JobStream stream in streams)
        {
            yield return stream with { RestartsMacro = stream.Reader.Position > 0 };
        }
    }

    /// <summary>
    /// The streams with what a resume has just spent taken back off
    /// </summary>
    private static IEnumerable<JobStream> Restarted(ImmutableArray<JobStream> streams)
    {
        foreach (JobStream stream in streams)
        {
            yield return stream with { RestartsMacro = false, Finished = false };
        }
    }

    /// <summary>
    /// The streams with what the pause worked out for each of them
    /// </summary>
    private static IEnumerable<JobStream> WithRewinds(ImmutableArray<JobStream> streams,
                                                      IReadOnlyList<StreamRewind>? rewinds)
    {
        foreach (JobStream stream in streams)
        {
            JobStream result = stream;
            if (rewinds is not null)
            {
                foreach (StreamRewind rewind in rewinds)
                {
                    if (rewind.Stream == stream.Index)
                    {
                        result = stream with { RestartsMacro = rewind.RestartsMacro };
                        break;
                    }
                }
            }
            yield return result;
        }
    }

    /// <summary>
    /// The streams with the one that ran out of codes marked
    /// </summary>
    private static IEnumerable<JobStream> MarkFinished(ImmutableArray<JobStream> streams, int index)
    {
        foreach (JobStream stream in streams)
        {
            yield return stream.Index == index ? stream with { Finished = true } : stream;
        }
    }

    /// <summary>
    /// Token of the run that is going, or one already cancelled if none is
    /// </summary>
    private CancellationToken RunToken => _runTokenSource?.Token ?? _lifetime.ApplicationStopping;

    /// <summary>
    /// Make a new state visible, along with what <c>state.status</c> reads while the job is in it
    /// </summary>
    /// <param name="state">The state</param>
    /// <returns>Asynchronous task</returns>
    /// <remarks>Not cancelled by a shutdown, which the job still has to be torn down for</remarks>
    private async ValueTask PublishAsync(JobState state)
    {
        if (state.Status == _state.Status)
        {
            _state = state;
            return;
        }

        using (await _model.AccessReadWriteAsync(CancellationToken.None))
        {
            _state = state;
            _model.JobStatus = state.Status;
        }
    }

    #endregion
}
