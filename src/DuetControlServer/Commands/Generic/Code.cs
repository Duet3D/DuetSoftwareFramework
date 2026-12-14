using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.Connection;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes.Handlers;
using DuetControlServer.IPC;
using DuetControlServer.IPC.Processors;
using DuetControlServer.Link;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DuetControlServer.Commands;

/// <summary>
/// Implementation of the <see cref="DuetAPI.Commands.Code"/> command
/// </summary>
public sealed class Code : DuetAPI.Commands.Code, IConnectionCommand
{
    // Private fields
    private readonly Codes.CodeProcessor _codeProcessor;
    private readonly Codes.Meta.Expressions _expressions;
    private readonly ICodeHandler _gCodes;
    private readonly ICodeHandler _mCodes;
    private readonly ICodeHandler _tCodes;
    private readonly ICodeHandler _keywords;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly LinkInterface _linkInterface;
    private readonly ILogger<Code> _logger;
    private readonly Model.ObjectModel _model;
    private readonly Settings _settings;

    /// <summary>
    /// Constructor of a new code
    /// </summary>
    /// <remarks>
    /// This must remain the only public constructor. CommandFactory instantiates commands through
    /// ActivatorUtilities.CreateFactory, which rejects any type offering more than one candidate
    /// </remarks>
    /// <param name="codeProcessor">Code processor</param>
    /// <param name="expressions">Meta G-code expression parser</param>
    /// <param name="gCodes">G-code handler</param>
    /// <param name="mCodes">M-code handler</param>
    /// <param name="tCodes">T-code handler</param>
    /// <param name="keywords">Keyword handler</param>
    /// <param name="lifetime">Host application lifetime</param>
    /// <param name="linkInterface">Link interface</param>
    /// <param name="logger">Logger instance</param>
    /// <param name="model">Object model</param>
    /// <param name="settings">Settings</param>
    public Code(Codes.CodeProcessor codeProcessor,
        Codes.Meta.Expressions expressions,
        [FromKeyedServices(Keys.GCodes)] ICodeHandler gCodes,
        [FromKeyedServices(Keys.MCodes)] ICodeHandler mCodes,
        [FromKeyedServices(Keys.TCodes)] ICodeHandler tCodes,
        [FromKeyedServices(Keys.Keywords)] ICodeHandler keywords,
        IHostApplicationLifetime lifetime,
        LinkInterface linkInterface,
        ILogger<Code> logger,
        Model.ObjectModel model,
        IOptions<Settings> settings) : base()
    {
        _codeProcessor = codeProcessor;
        _expressions = expressions;
        _gCodes = gCodes;
        _mCodes = mCodes;
        _tCodes = tCodes;
        _keywords = keywords;
        _lifetime = lifetime;
        _linkInterface = linkInterface;
        _logger = logger;
        _model = model;
        _settings = settings.Value;
    }

    /// <inheritdoc />
    public Connection? Connection
    {
        get => _connection;
        set
        {
            SourceConnection = value?.Id ?? 0;
            _connection = value;
        }
    }
    private Connection? _connection;

    /// <summary>
    /// Log level for the reply as specified by the firmware via MessageTypeFlags.
    /// Null means no explicit level was set (DSF-internal code), in which case
    /// the default behavior applies (Success: Info, Warning/Error: Warn)
    /// </summary>
    internal EventLogLevel? ReplyLogLevel { get; set; }

    /// <summary>
    /// Cancellation token that may be used to cancel this code
    /// </summary>
    internal CancellationToken CancellationToken { get; set; }

    /// <summary>
    /// Used to reset the cancellation token of this code
    /// </summary>
    internal void ResetCancellationToken()
    {
        lock (_codeProcessor.CancellationTokenSources)
        {
            CancellationToken = _codeProcessor.CancellationTokenSources[(int)Channel].Token;
        }
    }

    /// <summary>
    /// Run a code received from an IPC client after enforcing the structural limits of the G-code parser
    /// </summary>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Result of the code</returns>
    /// <exception cref="CodeParserException">Code exceeds the limits of the G-code parser</exception>
    /// <exception cref="OperationCanceledException">Code has been cancelled</exception>
    public override async Task<object?> InvokeAsync(CancellationToken cancellationToken = default)
    {
        CheckParserLimits(this);
        return await base.InvokeAsync(cancellationToken);
    }

    /// <summary>
    /// Enforce the structural limits of the G-code parser on a code supplied by an IPC client.
    /// Codes deserialised from JSON never pass through the parser that normally enforces them
    /// </summary>
    /// <param name="code">Code to check</param>
    /// <exception cref="CodeParserException">Code exceeds the limits of the G-code parser</exception>
    public static void CheckParserLimits(DuetAPI.Commands.Code code)
    {
        if (code.KeywordArgument?.Length > 255)
        {
            throw new CodeParserException("Keyword argument too long (> 255)", code);
        }
        if (code.Parameters.Count > 255)
        {
            throw new CodeParserException("Too many parameters (> 255)", code);
        }
    }

    /// <summary>
    /// Run an arbitrary G/M/T-code and wait for it to finish or to be enqueued if it is asynchronous
    /// </summary>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Result of the code</returns>
    /// <exception cref="OperationCanceledException">Code has been cancelled</exception>
    public override async Task<Message?> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        // Assign a cancellation token when the execution starts unless the file running this code has assigned its own.
        // Prioritized codes use the application stopping token so they survive channel resets (e.g. emergency stop)
        if (cancellationToken != default)
        {
            CancellationToken = cancellationToken;
        }
        else if (CancellationToken == default)
        {
            CancellationToken = Flags.HasFlag(CodeFlags.IsPrioritized) ? _lifetime.ApplicationStopping : _codeProcessor.CancellationTokenSources[(int)Channel].Token;
        }

        // Send it to the code pipeline
        await _codeProcessor.StartCodeAsync(this);

        // Wait for the result unless it has the asynchronous flag
        if (!Flags.HasFlag(CodeFlags.Asynchronous))
        {
            await Task;
            return Result;
        }
        return null;
    }

    /// <summary>
    /// Current stage of this code on the code pipeline
    /// </summary>
    internal Codes.PipelineStage? Stage { get; set; }

    /// <summary>
    /// File that started this code
    /// </summary>
    internal Files.CodeFile? File { get; set; }

    /// <summary>
    /// Update the next file position in case we need to fork this file
    /// </summary>
    internal void UpdateNextFilePosition()
    {
        if (File is not null && FilePosition is not null)
        {
            using (File.Lock(CancellationToken))
            {
                long nextFilePosition = FilePosition.Value + (Length ?? 0L);
                if (File.NextFilePosition < nextFilePosition)
                {
                    File.NextFilePosition = nextFilePosition;
                }
            }
        }
    }

    /// <summary>
    /// Update the next file position in case we need to fork this file
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Asynchronous task</returns>
    internal async ValueTask UpdateNextFilePositionAsync(CancellationToken cancellationToken)
    {
        if (File is not null && FilePosition is not null)
        {
            using (await File.LockAsync(cancellationToken))
            {
                long nextFilePosition = FilePosition.Value + (Length ?? 0L);
                if (File.NextFilePosition < nextFilePosition)
                {
                    File.NextFilePosition = nextFilePosition;
                }
            }
        }
    }

    /// <summary>
    /// Indicates if this is a comment or empty code that is not interpreted by RepRapFirmware
    /// </summary>
    /// <remarks>
    /// Such codes are resolved internally and never sent to the firmware, so a print cannot be paused at them
    /// </remarks>
    internal bool IsNonFirmwareComment => (Type == CodeType.None) ||
        (Type == CodeType.Comment && (string.IsNullOrWhiteSpace(Comment) || !_settings.FirmwareComments.Any(chunk => Comment.Contains(chunk))));

    /// <summary>
    /// Attempt to process this code internally
    /// </summary>
    /// <returns>Whether the code could be processed internally</returns>
    /// <exception cref="OperationCanceledException">Code has been cancelled</exception>
    internal async ValueTask<bool> ProcessInternally()
    {
        if (Keyword != KeywordType.None &&
            Keyword != KeywordType.Echo &&
            Keyword != KeywordType.Abort &&
            Keyword != KeywordType.Global &&
            Keyword != KeywordType.Var &&
            Keyword != KeywordType.Set &&
            Keyword != KeywordType.Skip)
        {
            // Flow control keywords are resolved by the file reader, so one that gets here did not come from a file
            Result = new Message(MessageType.Error, $"Bad command: {ToString().Trim()}");
            return true;
        }

        // Check if this code is supposed to be written to a file
        int numChannel = (int)Channel;
        using (await _codeProcessor.FileLocks[numChannel].LockAsync())
        {
            TextWriter? fileWriter = _codeProcessor.FilesBeingWritten[numChannel];
            if (fileWriter is not null && (Type != CodeType.MCode || MajorNumber != 29))
            {
                _logger.LogDebug("Writing {Code}", this);
                fileWriter.WriteLine(this);
                Result = new();
                return true;
            }
        }

        // Comments in round brackets are only valid in CNC mode. The code that selects the mode may still be on its way to the firmware,
        // so let the pending codes finish and the object model catch up before this one is refused
        if (Flags.HasFlag(CodeFlags.HasEncapsulatedComment) && _model.CurrentMachineMode != MachineMode.CNC)
        {
            if (!await _codeProcessor.FlushAsync(this, false, ifExecuting: false, cancellationToken: CancellationToken))
            {
                throw new OperationCanceledException();
            }
            await _model.WaitForFullUpdateAsync(CancellationToken);

            if (_model.CurrentMachineMode != MachineMode.CNC)
            {
                Result = new Message(MessageType.Error, "Comments in round brackets are only supported in CNC mode");
                return true;
            }
        }

        // Try to process this code internally
        _logger.LogDebug("Processing {Code}", this);

        // Flush the code channel and populate SBC fields where applicable
        if (Keyword == KeywordType.None && _expressions.ContainsSbcFields(this) && !await _codeProcessor.FlushAsync(this, true, false))
        {
            throw new OperationCanceledException();
        }

        // Attempt to process the code internally
        try
        {
            switch (Type)
            {
                case CodeType.GCode:
                    Result = await _gCodes.ProcessAsync(this, CancellationToken);
                    break;
                case CodeType.MCode:
                    Result = await _mCodes.ProcessAsync(this, CancellationToken);
                    break;
                case CodeType.TCode:
                    Result = await _tCodes.ProcessAsync(this, CancellationToken);
                    break;
                case CodeType.Keyword:
                    Result = await _keywords.ProcessAsync(this, CancellationToken);
                    break;
            }

            if (Result is not null)
            {
                if (Type is CodeType.GCode or CodeType.MCode or CodeType.TCode && (Type != CodeType.MCode || MajorNumber is not 112 and not 997 and not 999))
                {
                    // Update the last result but only if this code is no comment and if it is not shutting down the application
                    await _linkInterface.SetLastCodeResultAsync(this, CancellationToken);
                }
                return true;
            }
        }
        catch (Exception e) when (e is MissingParameterException or InvalidParameterTypeException)
        {
            Result = new(MessageType.Error, e.Message);
            await _linkInterface.SetLastCodeResultAsync(this, CancellationToken);
            return true;
        }
        catch (NotSupportedException) when (Type != CodeType.Keyword)
        {
            // Same reply as RRF gives for a code it does not implement
            Result = new(MessageType.Warning, $"{ToShortString()}: Command is not supported");
            await _linkInterface.SetLastCodeResultAsync(this, CancellationToken);
            return true;
        }

        // If the code could not be interpreted internally, post-process it
        if (!Flags.HasFlag(CodeFlags.IsPostProcessed))
        {
            bool resolved = await CodeInterception.InterceptAsync(this, InterceptionMode.Post);

            Flags |= CodeFlags.IsPostProcessed;
            if (resolved)
            {
                await _linkInterface.SetLastCodeResultAsync(this, CancellationToken);
                return true;
            }
        }

        // Do not send comments that may not be interpreted by RRF
        if (IsNonFirmwareComment)
        {
            Result = new Message();
            return true;
        }

        // Code has not been interpreted yet - let RRF deal with it
        return false;
    }

    /// <summary>
    /// Size of this code in binary representation
    /// </summary>
    internal int BinarySize { get; set; }

    /// <summary>
    /// Task to complete when this code is complete
    /// </summary>
    internal Task<Message?> Task => _tcs.Task;

    /// <summary>
    /// Set this code as complete
    /// </summary>
    public void SetFinished() => _tcs.TrySetResult(Result);

    /// <summary>
    /// Set this code as cancelled
    /// </summary>
    public void SetCancelled() => _tcs.TrySetCanceled();

    /// <summary>
    /// Set an exception for this code
    /// </summary>
    /// <param name="e">Exception to set</param>
    public void SetException(Exception e) => _tcs.TrySetException(e);

    /// <summary>
    /// Internal TCS representing the lifecycle of a code
    /// </summary>
    private TaskCompletionSource<Message?> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Resets more <see cref="Code"/> fields
    /// </summary>
    public override void Reset()
    {
        base.Reset();
        CancellationToken = default;
        Connection = null;
        ReplyLogLevel = null;
        Stage = Codes.PipelineStage.Start;
        File = null;
        _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        BinarySize = 0;
    }
}
