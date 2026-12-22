using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.Connection;
using DuetAPI.ObjectModel;
using DuetControlServer.IPC;
using DuetControlServer.IPC.Processors;
using DuetControlServer.Model;
using DuetControlServer.SPI;
using Nito.AsyncEx;

namespace DuetControlServer.Commands
{
    /// <summary>
    /// Implementation of the <see cref="DuetAPI.Commands.Code"/> command
    /// </summary>
    public sealed class Code : DuetAPI.Commands.Code, IConnectionCommand
    {
        /// <summary>
        /// Logger instance
        /// </summary>
        private static readonly NLog.Logger _logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>
        /// List of cancellation tokens to cancel pending codes while they are waiting for their execution
        /// </summary>
        /// <remarks>
        /// While it may appear nicer to move the cancellation functionality to the code pipeline itself,
        /// this coule lead to performance issues or unexpected behaviour due to intercepted codes. So leave it here for now
        /// </remarks>
        private static readonly CancellationTokenSource[] _cancellationTokenSources = new CancellationTokenSource[Inputs.Total];

        /// <summary>
        /// Static constructor of this class
        /// </summary>
        static Code()
        {
            for (int i = 0; i < Inputs.Total; i++)
            {
                _cancellationTokenSources[i] = CancellationTokenSource.CreateLinkedTokenSource(Program.CancellationToken);

                FileLocks[i] = new AsyncLock();
            }
        }

        /// <summary>
        /// Cancel pending codes of the given channel
        /// </summary>
        /// <param name="channel">Channel to cancel codes from</param>
        public static void CancelPending(CodeChannel channel)
        {
            lock (_cancellationTokenSources)
            {
                // Cancel and dispose the existing CTS
                CancellationTokenSource oldTcs = _cancellationTokenSources[(int)channel];
                oldTcs.Cancel();
                oldTcs.Dispose();

                // Create a new one
                _cancellationTokenSources[(int)channel] = CancellationTokenSource.CreateLinkedTokenSource(Program.CancellationToken);
            }
        }

        /// <summary>
        /// Log level for the reply as specified by the firmware via MessageTypeFlags.
        /// Null means no explicit level was set (DSF-internal code), in which case
        /// the default behavior applies (Success: Info, Warning/Error: Warn)
        /// </summary>
        internal LogLevel? ReplyLogLevel { get; set; }

        /// <summary>
        /// Cancellation token that may be used to cancel this code
        /// </summary>
        internal CancellationToken CancellationToken { get; set; }

        /// <summary>
        /// Used to reset the cancellation token of this code
        /// </summary>
        internal void ResetCancellationToken()
        {
            lock (_cancellationTokenSources)
            {
                CancellationToken = _cancellationTokenSources[(int)Channel].Token;
            }
        }

        /// <summary>
        /// Lock around the files being written
        /// </summary>
        public static readonly AsyncLock[] FileLocks = new AsyncLock[Inputs.Total];

        /// <summary>
        /// Current stream writer of the files being written to (M28/M29)
        /// </summary>
        public static readonly StreamWriter?[] FilesBeingWritten = new StreamWriter[Inputs.Total];

        /// <summary>
        /// IDs of the connections that started the files being written to, so that a code stream can abandon its file when it is closed
        /// </summary>
        public static readonly int[] FileWriterConnections = new int[Inputs.Total];

        /// <summary>
        /// Constructor of a new code
        /// </summary>
        public Code() : base() { }

        /// <summary>
        /// Constructor of a new code which also parses the given text-based G/M/T-code
        /// </summary>
        public Code(string code) : base(code) { }

        /// <summary>
        /// Source connection of this command
        /// </summary>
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
        /// Check if Marlin is being emulated
        /// </summary>
        /// <returns>True if Marlin is being emulated</returns>
        public async Task<bool> EmulatingMarlin()
        {
            using (await Provider.AccessReadOnlyAsync(Program.CancellationToken))
            {
                Compatibility compatibility = Provider.Get.Inputs[Channel]?.Compatibility ?? Compatibility.RepRapFirmware;
                return compatibility is Compatibility.Marlin or Compatibility.NanoDLP;
            }
        }

        /// <summary>
        /// Run a code received from an IPC client
        /// </summary>
        /// <returns>Result of the code</returns>
        /// <exception cref="CodeParserException">Code exceeds the limits of the G-code parser</exception>
        /// <exception cref="OperationCanceledException">Code has been cancelled</exception>
        public override async Task<object?> Invoke()
        {
            CheckParserLimits(this);
            return await base.Invoke();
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
        /// <returns>Result of the code</returns>
        /// <exception cref="OperationCanceledException">Code has been cancelled</exception>
        public override async Task<Message?> Execute()
        {
            // Assign a cancellation token when the execution starts.
            // Prioritized codes use the application cancellation token so they survive channel resets (e.g. emergency stop)
            if (CancellationToken == default)
            {
                if (Flags.HasFlag(CodeFlags.IsPrioritized))
                {
                    CancellationToken = Program.CancellationToken;
                }
                else
                {
                    CancellationToken = _cancellationTokenSources[(int)Channel].Token;
                }
            }

            // Send it to the code pipeline
            await Codes.Processor.StartCodeAsync(this);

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
                using (File.Lock())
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
        /// <returns>Asynchronous task</returns>
        internal async ValueTask UpdateNextFilePositionAsync()
        {
            if (File is not null && FilePosition is not null)
            {
                using (await File.LockAsync())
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
            (Type == CodeType.Comment && (string.IsNullOrWhiteSpace(Comment) || !Settings.FirmwareComments.Any(chunk => Comment.Contains(chunk))));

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
                Result = new(MessageType.Error, $"Bad command: {ToString().Trim()}");
                return true;
            }

            // Check if this code is supposed to be written to a file
            int numChannel = (int)Channel;
            using (await FileLocks[numChannel].LockAsync(Program.CancellationToken))
            {
                TextWriter? fileWriter = FilesBeingWritten[numChannel];
                if (fileWriter is not null && (Type != CodeType.MCode || MajorNumber != 29))
                {
                    _logger.Debug("Writing {0}", this);
                    fileWriter.WriteLine(this);
                    Result = new();
                    return true;
                }
            }

            // Try to process this code internally
            _logger.Debug("Processing {0}", this);

            // Flush the code channel and populate SBC fields where applicable
            if (Keyword == KeywordType.None && Expressions.ContainsSbcFields(this) && !await Interface.FlushAsync(this, true, false))
            {
                throw new OperationCanceledException();
            }

            // Attempt to process the code internally
            try
            {
                switch (Type)
                {
                    case CodeType.GCode:
                        Result = await Codes.Handlers.GCodes.Process(this);
                        break;
                    case CodeType.MCode:
                        Result = await Codes.Handlers.MCodes.Process(this);
                        break;
                    case CodeType.TCode:
                        Result = await Codes.Handlers.TCodes.Process(this);
                        break;
                    case CodeType.Keyword:
                        Result = await Codes.Handlers.Keywords.Process(this);
                        break;
                }

                if (Result is not null)
                {
                    return true;
                }
            }
            catch (Exception e) when (e is MissingParameterException or InvalidParameterTypeException)
            {
                Result = new(MessageType.Error, e.Message);
                return true;
            }
            catch (NotSupportedException) when (Type != CodeType.Keyword)
            {
                // Same reply as RRF gives for a code it does not implement
                Result = new(MessageType.Warning, $"{ToShortString()}: Command is not supported");
                return true;
            }

            // If the code could not be interpreted internally, post-process it
            if (!Flags.HasFlag(CodeFlags.IsPostProcessed))
            {
                bool resolved = await CodeInterception.Intercept(this, InterceptionMode.Post);

                Flags |= CodeFlags.IsPostProcessed;
                if (resolved)
                {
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
            Connection = null;
            ReplyLogLevel = null;
            Stage = Codes.PipelineStage.Start;
            File = null;
            _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            BinarySize = 0;
        }
    }
}