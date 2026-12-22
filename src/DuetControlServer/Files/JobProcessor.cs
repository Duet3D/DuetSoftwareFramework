using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetControlServer.Model;
using DuetControlServer.SPI.Communication.FirmwareRequests;
using DuetControlServer.SPI.Communication.Shared;
using DuetControlServer.Utility;
using Nito.AsyncEx;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Code = DuetControlServer.Commands.Code;

namespace DuetControlServer.Files
{
    /// <summary>
    /// Main class dealing with job files
    /// </summary>
    /// <remarks>
    /// Lock this class whenever it is accessed (except for <see cref="Diagnostics(StringBuilder)"/>)
    /// </remarks>
    public static class JobProcessor
    {
        /// <summary>
        /// Logger instance
        /// </summary>
        private static readonly NLog.Logger _logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>
        /// Lock around the print class
        /// </summary>
        private static readonly AsyncLock _lock = new();

        /// <summary>
        /// Lock this class
        /// </summary>
        /// <returns>Disposable lock</returns>
        public static IDisposable Lock() => _lock.Lock(Program.CancellationToken);

        /// <summary>
        /// Lock this class
        /// </summary>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Disposable lock</returns>
        public static IDisposable Lock(CancellationToken cancellationToken) => _lock.Lock(cancellationToken);

        /// <summary>
        /// Lock this class asynchronously
        /// </summary>
        /// <returns>Disposable lock</returns>
        public static AwaitableDisposable<IDisposable> LockAsync() => _lock.LockAsync(Program.CancellationToken);

        /// <summary>
        /// Lock this class asynchronously
        /// </summary>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Disposable lock</returns>
        public static AwaitableDisposable<IDisposable> LockAsync(CancellationToken cancellationToken) => _lock.LockAsync(cancellationToken);

        /// <summary>
        /// Condition to trigger when the print is supposed to resume
        /// </summary>
        private static readonly AsyncConditionVariable _resume = new(_lock);

        /// <summary>
        /// Condition to trigger when the print has finished
        /// </summary>
        private static readonly AsyncConditionVariable _finished = new(_lock);

        /// <summary>
        /// First job file being read from
        /// </summary>
        private static CodeFile? _file;

        /// <summary>
        /// Second job file being read from
        /// </summary>
        private static CodeFile? _file2;

        /// <summary>
        /// Second job task (if any)
        /// </summary>
        private static Task? _secondFileTask;

        /// <summary>
        /// Internal cancellation token source used to cancel pending codes when necessary
        /// </summary>
        private static CancellationTokenSource _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(Program.CancellationToken);

        /// <summary>
        /// Indicates if a file has been selected for printing
        /// </summary>
        public static bool IsFileSelected => _file is not null;

        /// <summary>
        /// Indicates if the file being printed has been forked to a second stream
        /// </summary>
        public static bool IsForked => _file2 is not null;

        /// <summary>
        /// Indicates if a print is live
        /// </summary>
        public static bool IsProcessing { get; private set; }

        /// <summary>
        /// Indicates if a job is running, from its start until it has ended and including any pauses, like RRF's PrintMonitor::IsPrinting
        /// </summary>
        /// <remarks>
        /// This is volatile to allow fast access without locking the class first
        /// </remarks>
        public static bool IsJobRunning
        {
            get => _isJobRunning;
            private set => _isJobRunning = value;
        }
        private static volatile bool _isJobRunning;

        /// <summary>
        /// Indicates if a file is being simulated
        /// </summary>
        /// <remarks>
        /// This is volatile to allow fast access without locking the class first
        /// </remarks>
        public static bool IsSimulating
        {
            get => _isSimulating;
            private set => _isSimulating = value;
        }
        private static volatile bool _isSimulating;

        /// <summary>
        /// Whether the simulated time is written back to the file when a simulation completes (cleared by M37 F0)
        /// </summary>
        public static bool UpdateSimulatedTime { get; set; } = true;

        /// <summary>
        /// Indicates if the file print has been paused
        /// </summary>
        public static bool IsPaused { get; private set; }

        /// <summary>
        /// Indicates if the file print has been cancelled
        /// </summary>
        public static bool IsCancelled { get; private set; }

        /// <summary>
        /// Indicates if the file print has been aborted
        /// </summary>
        public static bool IsAborted { get; private set; }

        /// <summary>
        /// Defines if the file position is supposed to be set by the Print task
        /// </summary>
        private static long? _pausePosition;

        /// <summary>
        /// Reason why the print has been paused
        /// </summary>
        private static PrintPausedReason _pauseReason;

        /// <summary>
        /// Set when a resume arrives while the file tasks may still be draining towards the pause, so it is not lost.
        /// Each file task consumes its own flag instead of waiting for a resume that already happened
        /// </summary>
        private static bool _resumePending, _resumePending2;

        /// <summary>
        /// Get the current file position
        /// </summary>
        /// <param name="motionSystem">Motion system</param>
        /// <returns>File position</returns>
        public static async Task<long> GetFilePosition(int motionSystem)
        {
            if (_file is not null && motionSystem == 0)
            {
                using (await _file.LockAsync())
                {
                    return _file.Position;
                }
            }

            if (_file2 is not null && motionSystem == 1)
            {
                using (await _file2.LockAsync())
                {
                    return _file2.Position;
                }
            }

            return 0;
        }

        /// <summary>
        /// Dictionary of codes vs. synchronization tasks
        /// </summary>
        private static readonly Dictionary<Code, TaskCompletionSource<bool>> _syncRequests = [];

        /// <summary>
        /// Synchronize the File and File2 code streams, may only be called when a job is live
        /// </summary>
        /// <param name="code">Code to synchronize at</param>
        /// <returns>True if the sync request was successful, false otherwise</returns>
        /// <remarks>
        /// This must be called while the Job class is NOT locked and it must be called from the same
        /// code on File *AND* File2, else the sync request is never resolved (or at least not before the file is cancelled)
        /// </remarks>
        public static async Task<bool> DoSync(Code code)
        {
            if (!code.IsFromFileChannel)
            {
                throw new ArgumentException("Code is not from a file channel");
            }
            if (code.FilePosition is null)
            {
                throw new ArgumentException("Code has no file position and cannot be used for sync requests", nameof(code));
            }

            using (await LockAsync(code.CancellationToken))
            {
                if (_file is null || _file.IsClosed || _file2 is null || _file2.IsClosed)
                {
                    // There is nothing to sync if the files have finished or if there is only one file stream...
                    return true;
                }
            }

            Task<bool> syncTask;
            lock (_syncRequests)
            {
                foreach (Code item in _syncRequests.Keys)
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
        /// Set the current file position
        /// </summary>
        /// <param name="motionSystem">Motion system</param>
        /// <param name="filePosition">New file position</param>
        /// <returns>File position</returns>
        public static async Task SetFilePosition(int motionSystem, long filePosition)
        {
            if (_file is not null && motionSystem == 0)
            {
                using (await _file.LockAsync())
                {
                    await _file.RewindAsync(filePosition);
                }
            }

            if (_file2 is not null && motionSystem == 1)
            {
                using (await _file2.LockAsync())
                {
                    await _file2.RewindAsync(filePosition);
                }
            }

            lock (_syncRequests)
            {
                foreach (Code code in _syncRequests.Keys.ToList())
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
        /// Returns the length of the file being printed in bytes
        /// </summary>
        public static long FileLength => _file is not null ? _file.Length : 0;

        /// <summary>
        /// Start a new file print
        /// </summary>
        /// <param name="fileName">File to print</param>
        /// <param name="physicalFile">Physical file to print</param>
        /// <param name="simulating">Whether the file is being simulated</param>
        /// <returns>Task that completes when the firmware has been told about the new file</returns>
        /// <remarks>
        /// This class has to be locked when this method is called. The returned task must only be awaited once the lock has been released
        /// </remarks>
        public static async Task<Task> SelectFile(string fileName, string physicalFile, bool simulating = false, bool fromJobFile = false)
        {
            // Analyze and open the file
            GCodeFileInfo info = await InfoParser.Parse(physicalFile, true);
            CodeFile file = new(fileName, physicalFile, CodeChannel.File);

            // A file being printed may start another file print
            if (IsFileSelected)
            {
                Cancel();
                if (fromJobFile)
                {
                    // The code selecting this file is still being executed by the job that was just cancelled, so waiting
                    // for that job here would deadlock. The print loop starts this file when the current print has ended
                    _pendingFile = file;
                    _pendingFileInfo = info;
                    _pendingFileSimulating = simulating;
                    return Task.CompletedTask;
                }
                await _finished.WaitAsync(Program.CancellationToken);
            }

            return await ApplyFileSelection(file, info, simulating);
        }

        /// <summary>
        /// Apply a new file selection and tell the firmware about it
        /// </summary>
        /// <param name="file">File to print</param>
        /// <param name="info">Information about the file</param>
        /// <param name="simulating">Whether the file is being simulated</param>
        /// <returns>Task that completes when the firmware has been told about the new file</returns>
        private static async Task<Task> ApplyFileSelection(CodeFile file, GCodeFileInfo info, bool simulating)
        {
            // Update the state
            IsCancelled = IsAborted = false;
            IsSimulating = simulating;
            _file = file;
            _pausePosition = null;

            // Update the object model
            using (await Provider.AccessReadWriteAsync())
            {
                Provider.Get.Job.File.Assign(info);
            }

            // Notify RepRapFirmware and start processing the file in the background
            _logger.Info("Selected file {0}", file.FileName);
            return await SPI.Interface.SetPrintFileInfo(info);
        }

        /// <summary>
        /// File selected by the job file being printed, started when the current print has ended
        /// </summary>
        private static CodeFile? _pendingFile;

        /// <summary>
        /// Information about the file waiting to be printed
        /// </summary>
        private static GCodeFileInfo? _pendingFileInfo;

        /// <summary>
        /// Whether the file waiting to be printed is going to be simulated
        /// </summary>
        private static bool _pendingFileSimulating;

        /// <summary>
        /// Whether the print loop may start the next print without waiting for a resume request
        /// </summary>
        private static bool _startPendingFile;

        /// <summary>
        /// Fork the file being processed to execute concurrently
        /// </summary>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Message result</returns>
        /// <remarks>
        /// This class must not be locked when this method is called
        /// </remarks>
        public static async Task<Message> ForkAsync(CancellationToken cancellationToken)
        {
            using (await LockAsync(cancellationToken))
            {
                if (_file is null)
                {
                    return new Message(MessageType.Error, "No file is selected");
                }

                // Ignore the command if already forked
                if (_file2 is not null)
                {
                    return new Message();
                }
            }

            // Copy the stack in case this is invoked from a macro file.
            // We need to pass the macro file position as well if applicable to resume the second macro file from the right position.
            // The SPI task locks the channels before it locks this class, so this class must not be locked while they are acquired
            await SPI.Interface.CopyStateAsync(CodeChannel.File, CodeChannel.File2);

            using (await LockAsync(cancellationToken))
            {
                if (_file is not null && _file2 is null)
                {
                    // Start printing using the second file channel if applicable.
                    // Lock the file here because the copy constructor accesses file.NextFilePosition
                    using (await _file.LockAsync())
                    {
                        _file2 = new(_file, CodeChannel.File2);
                    }
                }
            }
            return new Message();
        }

        /// <summary>
        /// Start the second file job if applicable
        /// </summary>
        public static void StartSecondJob()
        {
            if (IsProcessing && _file2 is not null && _secondFileTask is null)
            {
                _secondFileTask = DoFilePrint(_file2);
            }
        }

        /// <summary>
        /// Print from the given file and send resulting codes to the specified channel
        /// </summary>
        /// <param name="file">File to read from</param>
        /// <returns>Asynchronous task</returns>
        private static async Task DoFilePrint(CodeFile file)
        {
            // Get the cancellation token and drop a stale pending resume from before this task started
            CancellationToken cancellationToken;
            using (await LockAsync())
            {
                cancellationToken = _cancellationTokenSource.Token;
                if (file.Channel == CodeChannel.File)
                {
                    _resumePending = false;
                }
                else
                {
                    _resumePending2 = false;
                }
            }

            // Use a code pool for print files
            Queue<Code> codePool = new();
            for (int i = 0; i < Math.Max(Settings.BufferedPrintCodes, 1); i++)
            {
                codePool.Enqueue(new Code());
            }

            // Copy the full stack and assign the job file so flush requests are properly handled
            Codes.Processor.SetJobFile(file.Channel, file);

            // Process the file being printed
            Queue<Code> codes = new();
            long currentFilePosition = file.Position;
            do
            {
                // Fill up the code buffer
                while (codePool.TryDequeue(out Code? sharedCode))
                {
                    // Stop reading codes if the print has been paused or aborted
                    using (await LockAsync())
                    {
                        if (IsPaused || IsAborted)
                        {
                            cancellationToken = _cancellationTokenSource.Token;
                            codePool.Enqueue(sharedCode);
                            break;
                        }
                    }

                    // Try to read the next code
                    Code? readCode = null;
                    try
                    {
                        try
                        {
                            readCode = await file.ReadCodeAsync(sharedCode);
                            if (readCode is null)
                            {
                                codePool.Enqueue(sharedCode);
                                break;
                            }
                            readCode.CancellationToken = cancellationToken;
                        }
                        catch
                        {
                            codePool.Enqueue(sharedCode);
                            throw;
                        }

                        readCode.Flags |= CodeFlags.Asynchronous;
                        codes.Enqueue(readCode);
                        await readCode.Execute();
                    }
                    catch (Exception e)
                    {
                        using (await LockAsync())
                        {
                            if (!IsAborted)
                            {
                                if (e is not OperationCanceledException)
                                {
                                    if (e is AggregateException ae)
                                    {
                                        e = ae.InnerException!;
                                    }
                                    await Logger.LogOutputAsync(MessageType.Error, $"in job file (channel {file.Channel}) line {readCode?.LineNumber ?? file.LineNumber}: {e.Message}");
                                    _logger.Error(e);
                                }
                                Abort();
                            }
                        }
                    }
                }

                // Is there anything more to do?
                if (codes.TryDequeue(out Code? code))
                {
                    try
                    {
                        try
                        {
                            // Logging of regular messages is done by the code itself, no need to take care of it here
                            await code.Task;

                            // Keep track of the file position. Comments are resolved internally and finish even when the
                            // print is paused, so they must not advance the position past the point RRF actually stopped at
                            if (!code.IsNonFirmwareComment)
                            {
                                currentFilePosition = (code.FilePosition ?? 0L) + (code.Length ?? 0L);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            // Code has been cancelled, don't log this. This can happen when the file being printed is exchanged, when a
                            // pausable macro is interrupted, or when a code interceptor attempted to intercept a code on an inactive channel
                        }
                        catch (Exception e)
                        {
                            if (e is AggregateException ae)
                            {
                                e = ae.InnerException!;
                            }
                            await Logger.LogOutputAsync(MessageType.Error, $"in job file (channel {file.Channel}) line {code.LineNumber ?? 0}: {e.Message}");
                            _logger.Warn(e);
                        }
                    }
                    finally
                    {
                        // Code has finished, add it back to the code pool
                        codePool.Enqueue(code);
                    }
                }
                else
                {
                    // Resolve pending sync requests waiting for this particular file channel
                    lock (_syncRequests)
                    {
                        foreach (Code syncingCode in _syncRequests.Keys.ToArray())
                        {
                            if (syncingCode.File != file)
                            {
                                _syncRequests[syncingCode].TrySetResult(false);
                                _syncRequests.Remove(syncingCode);
                            }
                        }
                    }

                    // Flush one last time in case plugins inserted codes at the end of a print file.
                    // Do this only if the job finished successfully, else we may get stuck in a deadlock
                    try
                    {
                        await Codes.Processor.FlushAsync(file);
                    }
                    catch (OperationCanceledException)
                    {
                        // ignored
                    }

                    // Codes complete when the firmware has queued them, so it may still be executing moves
                    // from this file that a pause can rewind into. Wait for them to finish before treating
                    // the job as complete, else a late pause notification would hit an already closed job
                    bool waitForMoves;
                    using (await LockAsync())
                    {
                        waitForMoves = !IsPaused && !IsAborted && !file.IsClosed;
                    }
                    if (waitForMoves)
                    {
                        try
                        {
                            Code waitCode = new()
                            {
                                Channel = file.Channel,
                                File = file,			// the code pipeline routes codes by their file, so it must be the job file being finished
                                Type = CodeType.MCode,
                                MajorNumber = 400
                            };
                            await waitCode.Execute();

                            // A pause deferred behind that wait executes the moment it completes and its pause
                            // notification trails the M400 reply, so process past it before deciding
                            await Updater.WaitForFullUpdate(Program.CancellationToken);
                        }
                        catch (OperationCanceledException)
                        {
                            // cancelled by a pause or abort arriving in the meantime, the checks below deal with it
                        }
                    }

                    using (await LockAsync())
                    {
                        // The pending flag catches a task that is still draining when a resume already cleared IsPaused,
                        // else it would treat the job as finished without ever rewinding its file
                        if (IsPaused || (file.Channel == CodeChannel.File ? _resumePending : _resumePending2))
                        {
                            // Adjust the file position
                            currentFilePosition = _pausePosition ?? currentFilePosition;
                            await SetFilePosition(file.Channel == CodeChannel.File ? 0 : 1, currentFilePosition);
                            _logger.Info("Job on {0} has been paused at byte {1}, reason {2}", file.Channel, _pausePosition is null ? $"{currentFilePosition} (no fpos from firmware)" : currentFilePosition.ToString(), _pauseReason);

                            // Wait for the print to be resumed unless that already happened while we were still draining
                            IsProcessing = false;
                            if (file.Channel == CodeChannel.File ? _resumePending : _resumePending2)
                            {
                                IsPaused = false;
                            }
                            else
                            {
                                await _resume.WaitAsync(Program.CancellationToken);
                            }

                            // Consume the pending resume of this channel in both cases so it cannot trigger a bogus second pause later
                            if (file.Channel == CodeChannel.File)
                            {
                                _resumePending = false;
                            }
                            else
                            {
                                _resumePending2 = false;
                            }

                            // A pause reported while this task waited has cancelled the token it took when it saw the first pause
                            cancellationToken = _cancellationTokenSource.Token;

                            IsProcessing = !IsAborted && !IsCancelled;
                        }
                        else
                        {
                            // No more codes available - print must have finished
                            break;
                        }
                    }
                }
            } while (!Program.CancellationToken.IsCancellationRequested);

            // No longer printing
            Codes.Processor.SetJobFile(file.Channel, null);
        }

        /// <summary>
        /// Wait for the firmware to stop the print after it has been told that the job file is complete.
        /// The firmware has the last word on that: a pause that starts before it gets there leaves the job paused at the end of the file,
        /// from where it can still be resumed or cancelled, so the job file must remain selected until the firmware reports that it is no longer printing
        /// </summary>
        /// <returns>Asynchronous task</returns>
        private static async Task WaitForFirmwareToStopPrint()
        {
            do
            {
                await Updater.WaitForFullUpdate(Program.CancellationToken);
                using (await LockAsync())
                {
                    if (IsAborted)
                    {
                        break;
                    }

                    // No file task is left that could process a resume request
                    if (IsPaused)
                    {
                        IsProcessing = false;
                    }
                }

                using (await Provider.AccessReadOnlyAsync())
                {
                    if (Provider.Get.Job.Duration is null)
                    {
                        break;
                    }
                }
            } while (true);
        }

        /// <summary>
        /// Perform actual print jobs
        /// </summary>
        public static async Task Run()
        {
            do
            {
                // Wait for the next print to start
                bool startingNewPrint;
                using (await LockAsync())
                {
                    // A file selected by the previous job is already waiting to be printed
                    if (!_startPendingFile)
                    {
                        await _resume.WaitAsync(Program.CancellationToken);
                    }
                    _startPendingFile = false;
                    startingNewPrint = !_file!.IsClosed;
                    IsProcessing = IsJobRunning = startingNewPrint;
                }

                // Deal with the file print
                if (startingNewPrint)
                {
                    _logger.Info("Starting file print");

                    // The file input reader always starts un-forked and on motion system 0, mirroring RRF at the start of a print.
                    // A job that was cancelled may have left another motion system selected
                    Codes.Processor.SetFileStreamsForked(false);
                    Codes.Processor.SetCommandedQueue(CodeChannel.File, 0);

                    // Start the main job
                    Task fileTask = DoFilePrint(_file);

                    // In case a forked print is supposed to start, start it here
                    using (await LockAsync())
                    {
                        if (_file2 is not null && _secondFileTask is null)
                        {
                            _secondFileTask = DoFilePrint(_file2);
                        }
                    }

                    // Run the main job
                    await fileTask;

                    // Wait for the forked job to complete (if any)
                    Task? secondFileTask;
                    using (await LockAsync())
                    {
                        secondFileTask = _secondFileTask;
                        _secondFileTask = null;
                    }

                    if (secondFileTask is not null)
                    {
                        await secondFileTask;
                    }

                    // Get the last print result
                    bool isCancelled, isAborted, isSimulating, updateSimulatedTime;
                    string physicalFileName;
                    using (await LockAsync())
                    {
                        isCancelled = IsCancelled;
                        isAborted = IsAborted;
                        isSimulating = IsSimulating;
                        updateSimulatedTime = UpdateSimulatedTime;
                        physicalFileName = _file.PhysicalFileName;
                    }

                    // Notify RRF
                    try
                    {
                        if (!isCancelled && !isAborted)
                        {
                            await SPI.Interface.StopPrint(PrintStoppedReason.NormalCompletion);
                            await WaitForFirmwareToStopPrint();
                            using (await LockAsync())
                            {
                                isCancelled = IsCancelled;
                                isAborted = IsAborted;
                            }
                        }

                        if (isCancelled)
                        {
                            // Prints are cancelled by M0/M1/M2 which is processed by RRF
                            _logger.Info("Cancelled job file");
                        }
                        else if (isAborted)
                        {
                            await SPI.Interface.StopPrint(PrintStoppedReason.Abort);
                            _logger.Info("Aborted job file");
                        }
                        else
                        {
                            _logger.Info("Finished job file");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // SPI link lost while attempting to notify RRF, don't attempt anything else next
                        isAborted = true;
                    }

                    // Update special fields that are not available in RRF
                    using (await Provider.AccessReadWriteAsync())
                    {
                        Provider.Get.Job.File.CustomInfo.Clear();
                        Provider.Get.Job.LastFileAborted = isAborted;
                        Provider.Get.Job.LastFileCancelled = isCancelled;
                        Provider.Get.Job.LastFileSimulated = isSimulating;
                    }

                    // Update the last simulated time
                    if (isSimulating && updateSimulatedTime && !isAborted && !isCancelled)
                    {
                        // Wait for the simulation time to be available
                        int? lastDuration = null;
                        int upTime = 0;
                        while (!Program.CancellationToken.IsCancellationRequested)
                        {
                            await Updater.WaitForFullUpdate();
                            using (await Provider.AccessReadOnlyAsync())
                            {
                                if (Provider.Get.State.UpTime < upTime || Provider.Get.Job.LastDuration is not null)
                                {
                                    lastDuration = Provider.Get.Job.LastDuration;
                                    break;
                                }
                                upTime = Provider.Get.State.UpTime;
                            }
                        }

                        // Try to update the last simulated time
                        if (lastDuration > 0)
                        {
                            await InfoParser.UpdateSimulatedTime(physicalFileName, lastDuration.Value);
                        }
                        else
                        {
                            _logger.Warn("Failed to update simulation time because it was not set in the object model");
                        }
                    }
                }

                Task fileInfoSent = Task.CompletedTask;
                using (await LockAsync())
                {
                    // We are no longer printing a file...
                    _finished.NotifyAll();

                    // Dispose of the files
                    _file!.Dispose();
                    _file2?.Dispose();
                    _file = _file2 = null;

                    // End, un-forking the file input reader like RRF does when a print stops
                    Codes.Processor.SetFileStreamsForked(false);
                    IsProcessing = IsJobRunning = IsSimulating = IsPaused = false;

                    // Select the file that the job just finished asked for with M23 or M32
                    if (_pendingFile is not null)
                    {
                        fileInfoSent = await ApplyFileSelection(_pendingFile, _pendingFileInfo!, _pendingFileSimulating);
                        _pendingFile = null;
                        _pendingFileInfo = null;
                    }
                }

                try
                {
                    await fileInfoSent;
                }
                catch (OperationCanceledException) when (!Program.CancellationToken.IsCancellationRequested)
                {
                    // An emergency stop or a controller reset invalidates the request before it is sent and aborts the newly selected file as well
                }
            }
            while (!Program.CancellationToken.IsCancellationRequested);
        }

        /// <summary>
        /// Called when the print is being paused
        /// </summary>
        /// <param name="filePosition">File position where the print was paused</param>
        /// <param name="pauseReason">Reason why the print has been paused</param>
        public static void Pause(long? filePosition, PrintPausedReason pauseReason)
        {
            if (IsFileSelected)
            {
                _cancellationTokenSource.Cancel();
                _cancellationTokenSource.Dispose();
                _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(Program.CancellationToken);

                IsPaused = true;
                _resumePending = _resumePending2 = false;
                _pausePosition = filePosition;
                _pauseReason = pauseReason;
            }
        }

        /// <summary>
        /// Resume a file print
        /// </summary>
        public static void Resume()
        {
            if (_pendingFile is not null)
            {
                // Still finishing the print that selected the next file, which the print loop starts once it is done
                _startPendingFile = true;
                return;
            }

            if (IsFileSelected)
            {
                if (IsPaused)
                {
                    // A file task may still be draining towards the pause and would wait forever after processing it
                    _resumePending = _resumePending2 = true;
                }
                if (!IsProcessing)
                {
                    IsPaused = false;
                    _resume.NotifyAll();
                }
            }
        }

        /// <summary>
        /// Cancel the current print (e.g. when M0/M1 is called)
        /// </summary>
        public static void Cancel()
        {
            if (IsFileSelected)
            {
                _cancellationTokenSource.Cancel();
                _cancellationTokenSource.Dispose();
                _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(Program.CancellationToken);

                _file!.Close();
                _file2?.Close();

                IsCancelled = IsPaused;
                Resume();
            }
        }

        /// <summary>
        /// Abort the current print asynchronously. This is called when the print could not complete as expected
        /// </summary>
        /// <returns>Asynchronous task</returns>
        public static void Abort()
        {
            if (IsFileSelected)
            {
                _cancellationTokenSource.Cancel();
                _cancellationTokenSource.Dispose();
                _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(Program.CancellationToken);

                _file!.Close();
                _file2?.Close();

                IsAborted = true;
                _pendingFile = null;
                _pendingFileInfo = null;
                Resume();
            }
        }

        /// <summary>
        /// Print diagnostics of this class
        /// </summary>
        /// <param name="builder">String builder</param>
        /// <returns>Asynchronous task</returns>
        public static async Task Diagnostics(StringBuilder builder)
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(Program.CancellationToken);
            IDisposable? lockObject = null;
            try
            {
                cts.CancelAfter(2000);
                lockObject = await _lock.LockAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                builder.AppendLine("Failed to lock JobProcessor within 2 seconds");
            }

            if (IsFileSelected)
            {
                builder.Append($"File {_file!.FileName} is selected");
                if (IsProcessing)
                {
                    builder.Append(", processing");
                }
                if (IsSimulating)
                {
                    builder.Append(", simulating");
                }
                if (IsPaused)
                {
                    builder.Append(", paused");
                }
                if (IsCancelled)
                {
                    builder.Append(", cancelled");
                }
                if (IsAborted)
                {
                    builder.Append(", aborted");
                }
                builder.AppendLine();
            }

            lockObject?.Dispose();
        }
    }
}
