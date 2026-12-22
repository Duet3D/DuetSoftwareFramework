using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetAPI.Utility;
using DuetControlServer.Files;
using DuetControlServer.Model;
using DuetControlServer.Utility;
using NLog;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace DuetControlServer.Codes.Handlers
{
    /// <summary>
    /// Static class that processes M-codes in the control server
    /// </summary>
    public static class MCodes
    {
        /// <summary>
        /// Logger instance
        /// </summary>
        private static readonly NLog.Logger _logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>
        /// Process an M-code that should be interpreted by the control server
        /// </summary>
        /// <param name="code">Code to process</param>
        /// <returns>Result of the code if the code completed, else null</returns>
        public static async Task<Message?> Process(Commands.Code code)
        {
            if (code.IsFromFileChannel && JobProcessor.IsSimulating && code.MajorNumber is not 0 and not 1 and not 2)
            {
                // Ignore most M-codes from files in simulation mode...
                return null;
            }

            switch (code.MajorNumber)
            {
                // Stop or Unconditional stop
                // Sleep or Conditional stop
                // Program End
                case 0:
                case 1:
                case 2:
                    if (await Processor.FlushAsync(code, syncFileStreams: true))
                    {
                        // Attempt to cancel the print from any channel other than File2
                        if (code.Channel != CodeChannel.File2)
                        {
                            using (await JobProcessor.LockAsync(code.CancellationToken))
                            {
                                if (JobProcessor.IsFileSelected)
                                {
                                    // M0/M1/M2 is permitted from inside a job file, but only permitted from elsewhere if the job is already paused
                                    if (!code.IsFromFileChannel && !JobProcessor.IsPaused)
                                    {
                                        return new Message(MessageType.Error, "Pause the print before attempting to cancel it");
                                    }

                                    // Invalidate the print file and make sure no more codes are read from it
                                    JobProcessor.Cancel();
                                }
                            }
                        }

                        // Reassign the code's cancellation token to ensure M0/M1/M2 is forwarded to RRF
                        if (code.IsFromFileChannel)
                        {
                            code.ResetCancellationToken();
                        }
                        break;
                    }
                    throw new OperationCanceledException();

                // List SD card
                case 20:
                    if (await Processor.FlushAsync(code))
                    {
                        // Resolve the directory
                        if (!code.TryGetString('P', out string? virtualDirectory))
                        {
                            using (await Provider.AccessReadOnlyAsync())
                            {
                                virtualDirectory = Provider.Get.Directories.GCodes;
                            }
                        }
                        string physicalDirectory = await FilePath.ToPhysicalAsync(virtualDirectory);

                        // Make sure to stay within limits if it is a request from the firmware
                        int maxSize = -1;
                        if (code.Flags.HasFlag(CodeFlags.IsFromFirmware))
                        {
                            maxSize = Settings.MaxMessageLength;
                        }

                        // Check if JSON file lists were requested
                        int startAt = Math.Max(code.GetInt('R', 0), 0), type = code.GetInt('S', 0), maxItems = code.GetInt('C', -1);
                        if (type == 2)
                        {
                            string json = FileLists.GetFiles(virtualDirectory, physicalDirectory, startAt, true, maxSize, maxItems, code.ExplicitLineNumber);
                            return new Message(MessageType.Success, json);
                        }
                        if (type == 3)
                        {
                            string json = FileLists.GetFileList(virtualDirectory, physicalDirectory, startAt, maxSize, maxItems, code.ExplicitLineNumber);
                            return new Message(MessageType.Success, json);
                        }

                        // Print standard G-code response
                        Compatibility compatibility;
                        using (await Provider.AccessReadOnlyAsync())
                        {
                            compatibility = Provider.Get.Inputs[code.Channel]?.Compatibility ?? Compatibility.RepRapFirmware;
                        }

                        StringBuilder result = new();
                        if (compatibility == Compatibility.Default || compatibility == Compatibility.RepRapFirmware)
                        {
                            result.AppendLine("GCode files:");
                        }
                        else if (compatibility == Compatibility.Marlin || compatibility == Compatibility.NanoDLP)
                        {
                            result.AppendLine("Begin file list:");
                        }

                        bool itemFound = false;
                        foreach (string file in Directory.EnumerateFileSystemEntries(physicalDirectory).Order(StringComparer.Ordinal))
                        {
                            string filename = Path.GetFileName(file);
                            if (maxSize > 0 && result.Length + filename.Length + 3 > maxSize)
                            {
                                // Stay within limits...
                                break;
                            }

                            if (compatibility == Compatibility.Marlin || compatibility == Compatibility.NanoDLP)
                            {
                                result.AppendLine(filename);
                            }
                            else
                            {
                                if (itemFound)
                                {
                                    result.Append(',');
                                }
                                result.Append($"\"{filename}\"");
                            }
                            itemFound = true;
                        }

                        if (compatibility == Compatibility.Marlin || compatibility == Compatibility.NanoDLP)
                        {
                            if (!itemFound)
                            {
                                result.AppendLine("NONE");
                            }
                            result.Append("End file list");
                        }

                        return new Message(MessageType.Success, result.ToString());
                    }
                    throw new OperationCanceledException();

                // Initialize SD card
                case 21:
                    if (await Processor.FlushAsync(code))
                    {
                        if (code.GetInt('P', 0) == 0)
                        {
                            // M21 (P0) will always work because it's always mounted
                            return new Message();
                        }
                        throw new NotSupportedException();
                    }
                    throw new OperationCanceledException();

                // Release SD card
                case 22:
                    throw new NotSupportedException();

                // Select a file to print
                case 23:
                case 32:
                    if (await Processor.FlushAsync(code, syncFileStreams: true))
                    {
                        if (code.Channel != CodeChannel.File2)
                        {
                            string fileName = code.GetUnprecedentedString();
                            if (string.IsNullOrWhiteSpace(fileName))
                            {
                                return new Message(MessageType.Error, "Filename expected");
                            }

                            string physicalFile = await FilePath.ToPhysicalAsync(fileName, FileDirectory.GCodes);
                            if (!File.Exists(physicalFile))
                            {
                                return new Message(MessageType.Error, $"Could not find file {fileName}");
                            }

                            Task fileInfoSent;
                            using (await JobProcessor.LockAsync(code.CancellationToken))
                            {
                                if (!code.IsFromFileChannel && (JobProcessor.IsProcessing || JobProcessor.IsPaused))
                                {
                                    return new Message(MessageType.Error, "Cannot set file to print, because a file is already being printed");
                                }
                                fileInfoSent = await JobProcessor.SelectFile(fileName, physicalFile, false, code.IsFromFileChannel);
                            }
                            await fileInfoSent;

                            // Reassign the code's cancellation token so the job that just selected the next file still gets this code's reply
                            if (code.IsFromFileChannel)
                            {
                                code.ResetCancellationToken();
                            }
                        }

                        // Let RRF do everything else
                        break;
                    }
                    throw new OperationCanceledException();

                // Resume a file print
                case 24:
                    if (await Processor.FlushAsync(code, syncFileStreams: true))
                    {
                        if (code.Channel != CodeChannel.File2)
                        {
                            bool fileSelected, jobRunning, jobPaused;
                            using (await JobProcessor.LockAsync(code.CancellationToken))
                            {
                                fileSelected = JobProcessor.IsFileSelected;
                                jobRunning = JobProcessor.IsJobRunning;
                                jobPaused = JobProcessor.IsPaused;
                            }

                            if (!fileSelected)
                            {
                                return new Message(MessageType.Error, "Cannot print, because no file is selected!");
                            }

                            // RRF would start the file again in SBC mode if a job is already running
                            if (jobRunning && !jobPaused && !code.IsFromFileChannel)
                            {
                                await Updater.WaitForFullUpdate(code.CancellationToken);
                                using (await Provider.AccessReadOnlyAsync())
                                {
                                    // RRF handles a resume request itself while a pause is still being processed
                                    if (Provider.Get.State.Status is not (MachineStatus.Pausing or MachineStatus.Paused or MachineStatus.Resuming))
                                    {
                                        return new Message(MessageType.Error, "Cannot print, because a file is already being printed!");
                                    }
                                }
                            }
                        }

                        // Let RepRapFirmware process this request so it can invoke resume.g. When M24 completes, the file is resumed
                        break;
                    }
                    throw new OperationCanceledException();

                // Set SD position
                case 26:
                    if (await Processor.FlushAsync(code))
                    {
                        // Wait for inputs[].motionSystem to be up-to-date
                        await Updater.WaitForFullUpdate();

                        int motionSystem;
                        using (await Provider.AccessReadOnlyAsync())
                        {
                            motionSystem = Provider.Get.Inputs[code.Channel]?.MotionSystem ?? 0;
                        }

                        using (await JobProcessor.LockAsync(code.CancellationToken))
                        {
                            if (!JobProcessor.IsFileSelected)
                            {
                                return new Message(MessageType.Error, "Not printing a file");
                            }

                            if (code.TryGetLong('S', out long newPosition))
                            {
                                if (newPosition < 0L || newPosition > JobProcessor.FileLength)
                                {
                                    return new Message(MessageType.Error, "Position is out of range");
                                }

                                await JobProcessor.SetFilePosition(motionSystem, newPosition);
                            }
                        }

                        // P parameter is handled by RRF if present
                        break;
                    }
                    throw new OperationCanceledException();

                // Report SD print status
                case 27:
                    if (await Processor.FlushAsync(code))
                    {
                        // Wait for inputs[].motionSystem to be up-to-date
                        await Updater.WaitForFullUpdate();
                        int motionSystem;
                        using (await Provider.AccessReadOnlyAsync())
                        {
                            motionSystem = Provider.Get.Inputs[code.Channel]?.MotionSystem ?? 0;
                        }

                        using (await JobProcessor.LockAsync(code.CancellationToken))
                        {
                            if (JobProcessor.IsFileSelected)
                            {
                                long filePosition = await JobProcessor.GetFilePosition(motionSystem);
                                return new Message(MessageType.Success, $"SD printing byte {filePosition}/{JobProcessor.FileLength}");
                            }
                            return new Message(MessageType.Success, "Not SD printing.");
                        }
                    }
                    throw new OperationCanceledException();

                // Begin write to SD card
                case 28:
                    if (await Processor.FlushAsync(code))
                    {
                        int numChannel = (int)code.Channel;
                        using (await Commands.Code.FileLocks[numChannel].LockAsync(Program.CancellationToken))
                        {
                            if (Commands.Code.FilesBeingWritten[numChannel] is not null)
                            {
                                return new Message(MessageType.Error, "Another file is already being written to");
                            }

                            string file = code.GetUnprecedentedString();
                            if (string.IsNullOrWhiteSpace(file))
                            {
                                return new Message(MessageType.Error, "Filename expected");
                            }

                            string prefix = await code.EmulatingMarlin() ? "ok\n" : string.Empty;
                            string physicalFile = await FilePath.ToPhysicalAsync(file, FileDirectory.GCodes), parentDirectory = Path.GetDirectoryName(physicalFile)!;
                            try
                            {
                                if (!Directory.Exists(parentDirectory))
                                {
                                    Directory.CreateDirectory(parentDirectory);
                                }

                                FileStream fileStream = new(physicalFile, FileMode.Create, FileAccess.Write, FileShare.Read, Settings.FileBufferSize);
                                StreamWriter writer = new(fileStream, new UTF8Encoding(false), Settings.FileBufferSize);
                                Commands.Code.FilesBeingWritten[numChannel] = writer;
                                Commands.Code.FileWriterConnections[numChannel] = code.SourceConnection;
                                return new Message(MessageType.Success, prefix + $"Writing to file: {file}");
                            }
                            catch (Exception e)
                            {
                                _logger.Debug(e, "Failed to open file for writing");
                                return new Message(MessageType.Error, prefix + $"Can't open file {file} for writing.");
                            }
                        }
                    }
                    throw new OperationCanceledException();

                // End write to SD card
                case 29:
                    if (await Processor.FlushAsync(code))
                    {
                        int numChannel = (int)code.Channel;
                        using (await Commands.Code.FileLocks[numChannel].LockAsync(Program.CancellationToken))
                        {
                            StreamWriter? writer = Commands.Code.FilesBeingWritten[numChannel];
                            if (writer is not null)
                            {
                                Stream stream = writer.BaseStream;
                                await writer.DisposeAsync();
                                Commands.Code.FilesBeingWritten[numChannel] = null;
                                await stream.DisposeAsync();

                                if (await code.EmulatingMarlin())
                                {
                                    return new Message(MessageType.Success, "Done saving file.");
                                }
                                return new Message();
                            }
                            break;
                        }
                    }
                    throw new OperationCanceledException();

                // Delete a file on the SD card
                case 30:
                    if (await Processor.FlushAsync(code))
                    {
                        string file = code.GetUnprecedentedString();
                        string physicalFile = await FilePath.ToPhysicalAsync(file);

                        try
                        {
                            if (!File.Exists(physicalFile))
                            {
                                return new Message(MessageType.Error, $"Failed to delete file {file}: file not found");
                            }
                            File.Delete(physicalFile);
                            return new Message();
                        }
                        catch (Exception e)
                        {
                            _logger.Debug(e, "Failed to delete file");
                            return new Message(MessageType.Error, $"Failed to delete file {file}: {e.Message}");
                        }
                    }
                    throw new OperationCanceledException();

                // For case 32, see case 23

                // Return file information
                case 36:
                    if (await Processor.FlushAsync(code))
                    {
                        if (code.Parameters.Count > 0)
                        {
                            string virtualFilename = string.Empty;
                            try
                            {
                                if ((code.MinorNumber ?? 0) <= 0)
                                {
                                    // Get fileinfo
                                    virtualFilename = code.GetUnprecedentedString();
                                    string physicalFilename = await FilePath.ToPhysicalAsync(virtualFilename, FileDirectory.GCodes);
                                    GCodeFileInfo info = await InfoParser.Parse(physicalFilename, false);

                                    string json = JsonSerializer.Serialize(info, JsonHelper.DefaultJsonOptions);
                                    return new Message(MessageType.Success, ((code.ExplicitLineNumber != null) ? $"{{\"line\":{code.ExplicitLineNumber},\"err\":0," : "{\"err\":0,") + json[1..]);
                                }
                                else if (code.MinorNumber == 1 || code.MinorNumber == 2)
                                {
                                    // Get thumbnail or file fragment
                                    virtualFilename = code.GetString('P');
                                    string physicalFilename = await FilePath.ToPhysicalAsync(virtualFilename, FileDirectory.GCodes);

                                    string json = await InfoParser.ParseFileFragment(physicalFilename, code.GetLong('S'), code.MinorNumber == 1, code.ExplicitLineNumber);
                                    return new Message(MessageType.Success, json);
                                }
                                else
                                {
                                    throw new NotSupportedException();
                                }
                            }
                            catch (Exception e) when (e is not MissingParameterException and not InvalidParameterTypeException)
                            {
                                _logger.Debug(e, "Failed to return file information");
                                return new Message(MessageType.Success, ((code.ExplicitLineNumber != null) ? $"{{\"line\":{code.ExplicitLineNumber},\"err\":1,\"fileName\":" : "{\"err\":1,\"fileName\":") + JsonSerializer.Serialize(virtualFilename, JsonHelper.DefaultJsonOptions) + "}");
                            }
                        }
                        else
                        {
                            if (code.MinorNumber > 0)
                            {
                                // only plain M36 reports the file being printed when no file is given
                                throw new MissingParameterException('P');
                            }

                            using (await Provider.AccessReadOnlyAsync(code.CancellationToken))
                            {
                                if (Provider.Get.Job.File.FileName != null)
                                {
                                    string json = JsonSerializer.Serialize(Provider.Get.Job.File, JsonHelper.DefaultJsonOptions);
                                    return new Message(MessageType.Success, ((code.ExplicitLineNumber != null) ? $"{{\"line\":{code.ExplicitLineNumber},\"err\":0," : "{\"err\":0,") + json[1..]);
                                }
                            }
                            return new Message(MessageType.Success, (code.ExplicitLineNumber != null) ? $"{{\"line\":{code.ExplicitLineNumber},\"err\":1}}" : "{\"err\":1}");
                        }
                    }
                    throw new OperationCanceledException();

                // Simulate file
                case 37:
                    if (await Processor.FlushAsync(code, syncFileStreams: true))
                    {
                        if (code.Channel != CodeChannel.File2 && code.HasParameter('P'))
                        {
                            string fileName = code.GetString('P');
                            string physicalFile = await FilePath.ToPhysicalAsync(fileName, FileDirectory.GCodes);
                            if (!File.Exists(physicalFile))
                            {
                                return new Message(MessageType.Error, $"GCode file \"{fileName}\" not found");
                            }

                            Task fileInfoSent;
                            using (await JobProcessor.LockAsync(code.CancellationToken))
                            {
                                if (!code.IsFromFileChannel && (JobProcessor.IsProcessing || JobProcessor.IsPaused))
                                {
                                    return new Message(MessageType.Error, "Cannot set file to simulate, because a file is already being printed");
                                }

                                fileInfoSent = await JobProcessor.SelectFile(fileName, physicalFile, true, code.IsFromFileChannel);
                                // F0 suppresses writing the simulated time back to the file; absent or F1 updates it, as in standalone mode
                                JobProcessor.UpdateSimulatedTime = code.GetInt('F', 1) == 1;
                                // Simulation is started when M37 has been processed by the firmware
                            }
                            await fileInfoSent;
                        }

                        // Let RRF do everything else
                        break;
                    }
                    throw new OperationCanceledException();

                // Compute CRC32 checksum of target file
                case 38:
                    if (await Processor.FlushAsync(code))
                    {
                        string file = code.GetUnprecedentedString();
                        try
                        {
                            string physicalFile = await FilePath.ToPhysicalAsync(file);
                            await using FileStream stream = new(physicalFile, FileMode.Open, FileAccess.Read, FileShare.Read, Settings.FileBufferSize);
                            uint checksum = await CRC32.CalculateAsync(stream, Settings.FileBufferSize, code.CancellationToken);
                            return new Message(MessageType.Success, checksum.ToString("x8"));
                        }
                        catch (Exception e)
                        {
                            _logger.Debug(e, "Failed to compute CRC32 checksum");
                            if (e is AggregateException ae)
                            {
                                e = ae.InnerException!;
                            }
                            return new Message(MessageType.Error, $"Could not compute CRC32 checksum for file {file}: {e.Message}");
                        }
                    }
                    throw new OperationCanceledException();

                // Report SD card information
                case 39:
                    if (await Processor.FlushAsync(code))
                    {
                        using (await Provider.AccessReadOnlyAsync())
                        {
                            int index = code.GetInt('P', 0);
                            if (code.GetInt('S', 0) == 2)
                            {
                                if (index < 0 || index >= Provider.Get.Volumes.Count)
                                {
                                    return new Message(MessageType.Success, ((code.ExplicitLineNumber != null) ? $"{{\"line\":{code.ExplicitLineNumber}," : "{") + $"\"SDinfo\":{{\"slot\":{index},present:0}}}}");
                                }

                                Volume storage = Provider.Get.Volumes[index];
                                var output = new
                                {
                                    SDinfo = new
                                    {
                                        slot = index,
                                        present = 1,
                                        capacity = storage.Capacity,
                                        partitionSize = storage.PartitionSize,
                                        free = storage.FreeSpace,
                                        speed = storage.Speed
                                    }
                                };

                                if (code.ExplicitLineNumber != null)
                                {
                                    return new Message(MessageType.Success, $"{{\"line\":{code.ExplicitLineNumber},{JsonSerializer.Serialize(output)[1..]}");
                                }
                                return new Message(MessageType.Success, JsonSerializer.Serialize(output));
                            }
                            else
                            {
                                if (index < 0 || index >= Provider.Get.Volumes.Count)
                                {
                                    return new Message(MessageType.Error, $"Bad SD slot number: {index}");
                                }

                                Volume storage = Provider.Get.Volumes[index];
                                return new Message(MessageType.Success, $"SD card in slot {index}: capacity {storage.Capacity / (1000 * 1000 * 1000):F2}Gb, partition size {storage.PartitionSize / (1000 * 1000 * 1000):F2}Gb,free space {storage.FreeSpace / (1000 * 1000 * 1000):F2}Gb, speed {storage.Speed / (1000 * 1000):F2}MBytes/sec");
                            }
                        }
                    }
                    throw new OperationCanceledException();

                // Flag current macro file as (not) pausable
                case 98:
                    {
                        if (code.TryGetInt('R', out int rParam))
                        {
                            if (await Processor.FlushAsync(code))
                            {
                                await SPI.Interface.SetMacroPausable(code.Channel, rParam == 1);
                            }
                            else
                            {
                                throw new OperationCanceledException();
                            }
                        }
                        break;
                    }
                
                // Set Debug Level
                // We only support some options for M111 P-1:
                // - S"<level>" sets the log level where the level corresponds to the available NLog log levels
                // - Onnn can be used to turn on/off logging via generic messages (accessible then e.g. via web UI)
                case 111:
                {
                    if (code.TryGetInt('P', out int pParam) && pParam == -1)
                    {
                        if (await Processor.FlushAsync(code))
                        {
                            bool seen = false;
                            if (code.TryGetString('S', out string? levelString))
                            {
                                NLog.LogLevel level = NLog.LogLevel.FromString(levelString);
                                foreach (var rule in LogManager.Configuration?.LoggingRules ?? [])
                                {
                                    rule.SetLoggingLevels(level, NLog.LogLevel.Fatal);
                                }
                                Settings.LogLevel = level;
                                seen = true;
                            }
                            if (code.TryGetBool('O', out bool oParam))
                            {
                                if (oParam)
                                {
                                    if (LogManager.Configuration?.FindTargetByName("MessageLogTarget") == null)
                                    {
                                        // Only add this target once and don't allow higher log level than debug, else we may get recursion
                                        MessageLogTarget logTarget = new();
                                        LogManager.Configuration?.AddTarget("MessageLogTarget", logTarget);
                                        LogManager.Configuration?.AddRule(Settings.LogLevel > NLog.LogLevel.Trace ? Settings.LogLevel : NLog.LogLevel.Debug, NLog.LogLevel.Fatal, logTarget);
                                    }
                                }
                                else
                                {
                                    LogManager.Configuration?.RemoveTarget("MessageLogTarget");
                                }
                                seen = true;
                            }

                            if (seen)
                            {
                                LogManager.ReconfigExistingLoggers();
                                return new Message();
                            }
                            return new Message(MessageType.Success, $"Current DCS log level: {Settings.LogLevel}");
                        }
                    }
                    break;
                }

                // Emergency Stop
                case 112:
                    if (code.Flags.HasFlag(CodeFlags.IsPrioritized) || await Processor.FlushAsync(code))
                    {
                        // Wait for potential firmware updates to complete first
                        await SPI.Interface.WaitForUpdateAsync();

                        // Perform emergency stop but don't wait longer than 4.5s
                        Task stopTask = SPI.Interface.EmergencyStop();
                        Task completedTask = await Task.WhenAny(stopTask, Task.Delay(4500, Program.CancellationToken));
                        if (stopTask != completedTask)
                        {
                            // Halt timed out, kill this program
                            await Program.ShutdownAsync(true);
                            return new Message(MessageType.Error, "Halt timed out, killing DCS");
                        }

                        // RRF halted
                        using (await Provider.AccessReadWriteAsync())
                        {
                            Provider.Get.State.Status = MachineStatus.Halted;
                        }
                        return new Message();
                    }
                    throw new OperationCanceledException();

                // Publish MQTT message
                case 118:
                {
                    if (code.TryGetInt('P', out int pParam) && pParam == 6)
                    {
                        if (await Processor.FlushAsync(code))
                        {
                            return await MQTT.PublishAsync(code);
                        }
                        throw new OperationCanceledException();
                    }
                    break;
                }

                // Immediate DSF diagnostics
                case 122:
                    if (code.GetInt('B', 0) == 0 && code.GetUnprecedentedString() == "DSF")
                    {
                        Message result = new();
                        await Diagnostics(result);
                        return result;
                    }
                    break;

                // Query object model
                case 409:
                    {
                        if (code.TryGetInt('I', out int iVal) && iVal > 0)
                        {
                            return new Message(MessageType.Error, "M409 I1 is reserved for internal purposes only");
                        }

                        if (code.TryGetString('K', out string? key) && (!code.TryGetInt('R', out int rParam) || rParam == 0))
                        {
                            string trimmedKey = key.TrimStart('#');
                            if (!trimmedKey.StartsWith("network") && !trimmedKey.StartsWith("plugins") && !trimmedKey.StartsWith("sbc") && !trimmedKey.StartsWith("volumes"))
                            {
                                // Only return query results for network/plugins/sbc/volume keys as part of M409
                                break;
                            }

                            // Wait until pending codes have finished
                            if (!await Processor.FlushAsync(code))
                            {
                                throw new OperationCanceledException();
                            }

                            // Retrieve filtered OM data
                            code.TryGetString('F', out string? flags);
                            bool includeNulls = flags is not null && flags.Contains('n');
                            JsonSerializerOptions jsonOptions = includeNulls ? JsonHelper.DefaultJsonOptions : JsonHelper.NoNullJsonOptions;
                            using JsonDocument queryResult = JsonSerializer.SerializeToDocument(Filter.GetFiltered(key + ".**"), jsonOptions);

                            // Get down to the requested depth
                            JsonElement result = queryResult.RootElement;
                            if (key is not null)
                            {
                                foreach (string depth in key.Split('.'))
                                {
                                    if (result.ValueKind == JsonValueKind.Object)
                                    {
                                        foreach (var subItem in result.EnumerateObject())
                                        {
                                            result = subItem.Value;
                                            break;
                                        }
                                    }
                                }
                            }

                            // Generate final OM response
                            object finalResult;
                            if (result.ValueKind == JsonValueKind.Array)
                            {
                                finalResult = new
                                {
                                    key,
                                    flags = flags ?? string.Empty,
                                    result,
                                    next = 0
                                };
                            }
                            else
                            {
                                finalResult = new
                                {
                                    key,
                                    flags = flags ?? string.Empty,
                                    result
                                };
                            }

                            string json = JsonSerializer.Serialize(finalResult, jsonOptions);
                            return new Message(MessageType.Success, (code.ExplicitLineNumber != null) ? $"{{\"line\":{code.ExplicitLineNumber}," + json[1..] : json);
                        }
                        else
                        {
                            break;
                        }
                    }

                // Create Directory on SD-Card
                case 470:
                    if (await Processor.FlushAsync(code))
                    {
                        string path = code.GetString('P'), physicalPath = await FilePath.ToPhysicalAsync(path);
                        try
                        {
                            Directory.CreateDirectory(physicalPath);
                            return new Message();
                        }
                        catch (Exception e)
                        {
                            _logger.Debug(e, "Failed to create directory");
                            return new Message(MessageType.Error, $"Failed to create directory {path}: {e.Message}");
                        }
                    }
                    throw new OperationCanceledException();

                // Rename File/Directory on SD-Card
                case 471:
                    if (await Processor.FlushAsync(code))
                    {
                        string from = code.GetString('S'), to = code.GetString('T');
                        try
                        {
                            string source = await FilePath.ToPhysicalAsync(from), destination = await FilePath.ToPhysicalAsync(to);
                            if (File.Exists(source))
                            {
                                if (File.Exists(destination) && code.GetBool('D', false))
                                {
                                    File.Delete(destination);
                                }
                                File.Move(source, destination);
                            }
                            else if (Directory.Exists(source))
                            {
                                if (Directory.Exists(destination) && code.GetBool('D', false))
                                {
                                    // This could be recursive but at the moment we mimic RRF's behaviour
                                    Directory.Delete(destination);
                                }
                                Directory.Move(source, destination);
                            }
                            else
                            {
                                throw new FileNotFoundException();
                            }
                            return new Message();
                        }
                        catch (Exception e)
                        {
                            _logger.Debug(e, "Failed to rename file or directory");
                            return new Message(MessageType.Error, $"Failed to rename file or directory {from} to {to}: {e.Message}");
                        }
                    }
                    throw new OperationCanceledException();

                // Delete file/directory
                case 472:
                    if (await Processor.FlushAsync(code))
                    {
                        string path = code.GetString('P'), physicalPath = await FilePath.ToPhysicalAsync(path);
                        if (await FilePath.IsVolumeRootAsync(physicalPath))
                        {
                            return new Message(MessageType.Error, $"Cannot delete {path} because it is the root directory of a volume");
                        }

                        try
                        {
                            if (Directory.Exists(physicalPath))
                            {
                                _ = code.TryGetBool('R', out bool recursive);
                                Directory.Delete(physicalPath, recursive);
                            }
                            else
                            {
                                File.Delete(physicalPath);
                            }
                            return new Message();
                        }
                        catch (Exception e)
                        {
                            _logger.Debug(e, "Failed to delete file or directory");
                            return new Message(MessageType.Error, $"Failed to delete file or directory {path}: {e.Message}");
                        }
                    }
                    throw new OperationCanceledException();

                // Print settings
                case 503:
                    if (await Processor.FlushAsync(code))
                    {
                        string configFile = await FilePath.ToPhysicalAsync(FilePath.ConfigFile, FileDirectory.System);
                        if (File.Exists(configFile))
                        {
                            string content = await File.ReadAllTextAsync(configFile);
                            return new Message(MessageType.Success, content);
                        }

                        string configFileFallback = await FilePath.ToPhysicalAsync(FilePath.ConfigFileFallback, FileDirectory.System);
                        if (File.Exists(configFileFallback))
                        {
                            string content = await File.ReadAllTextAsync(configFileFallback);
                            return new Message(MessageType.Success, content);
                        }
                        return new Message(MessageType.Error, "Configuration file not found");
                    }
                    throw new OperationCanceledException();

                // Set configuration file folder
                case 505:
                    if (await Processor.FlushAsync(code))
                    {
                        if (code.TryGetString('P', out string? directory))
                        {
                            await using (await SPI.Interface.LockAllMovementSystemsAndWaitForStandstill(code.Channel))
                            {
                                string physicalDirectory = (code.MinorNumber != 1)
                                    ? await FilePath.ToPhysicalAsync(directory, "sys")
                                    : await FilePath.ToPhysicalAsync(directory, "www");

                                if (Directory.Exists(physicalDirectory))
                                {
                                    string virtualDirectory = await FilePath.ToVirtualAsync(physicalDirectory);
                                    using (await Provider.AccessReadWriteAsync())
                                    {
                                        if (code.MinorNumber != 1)
                                        {
                                            Provider.Get.Directories.System = virtualDirectory;
                                        }
                                        else
                                        {
                                            Provider.Get.Directories.Web = virtualDirectory;
                                        }
                                    }
                                    return new Message();
                                }
                            }
                            return new Message(MessageType.Error, "Directory not found");
                        }

                        using (await Provider.AccessReadOnlyAsync())
                        {
                            return new Message(MessageType.Success, $"{((code.MinorNumber != 1) ? "Sys" : "HTTP")} file path is {((code.MinorNumber != 1) ? Provider.Get.Directories.System : Provider.Get.Directories.Web)}");
                        }
                    }
                    throw new OperationCanceledException();

                // Set Name
                case 550:
                    if (await Processor.FlushAsync(code))
                    {
                        if (code.TryGetString('P', out string? newName))
                        {
                            if (newName.Length > 40)
                            {
                                return new Message(MessageType.Error, "Machine name is too long");
                            }

                            // Strip letters and digits from the machine name
                            string machineName = string.Empty;
                            foreach (char c in Environment.MachineName)
                            {
                                if (char.IsLetterOrDigit(c))
                                {
                                    machineName += c;
                                }
                            }

                            // Strip letters and digits from the desired name
                            string desiredName = string.Empty;
                            foreach (char c in newName)
                            {
                                if (char.IsLetterOrDigit(c))
                                {
                                    desiredName += c;
                                }
                            }

                            // Make sure the subset of letters and digits is equal
                            if (!machineName.Equals(desiredName, StringComparison.CurrentCultureIgnoreCase))
                            {
                                return new Message(MessageType.Error, "Machine name must consist of the same letters and digits as configured by the Linux hostname");
                            }

                            // Hostname is legit - pass this code on to RRF so it can update the name too
                        }
                        break;
                    }
                    throw new OperationCanceledException();

                // Set Password
                case 551:
                    if (await Processor.FlushAsync(code))
                    {
                        if (code.TryGetString('P', out string? password))
                        {
                            using (await Provider.AccessReadWriteAsync())
                            {
                                Provider.Password = password;
                            }
                        }
                        break;
                    }
                    throw new OperationCanceledException();

                // Configure network protocols
                case 586:
                    if (await Processor.FlushAsync(code))
                    {
                        // Configure MQTT
                        if (code.MinorNumber == 4)
                        {
                            return MQTT.Configure(code);
                        }
                        else if (code.TryGetInt('P', out int pParam) && pParam == 4)
                        {
                            return await MQTT.ConfigureProtocolAsync(code);
                        }

                        // Set CORS site
                        if (code.TryGetString('C', out string? corsSite))
                        {
                            using (await Provider.AccessReadWriteAsync())
                            {
                                Provider.Get.Network.CorsSite = string.IsNullOrWhiteSpace(corsSite) ? null : corsSite;
                            }
                            return new Message();
                        }

                        // Report CORS state
                        using (await Provider.AccessReadOnlyAsync())
                        {
                            if (string.IsNullOrEmpty(Provider.Get.Network.CorsSite))
                            {
                                return new Message(MessageType.Success, "CORS disabled");
                            }
                            return new Message(MessageType.Success, $"CORS enabled for site '{Provider.Get.Network.CorsSite}'");
                        }
                    }
                    throw new OperationCanceledException();

                // Set IP address (reserved in SBC mode)
                case 552:
                    if (await Processor.FlushAsync(code))
                    {
                        return new Message(MessageType.Error, "M552 is reserved for SBC mode");
                    }
                    throw new OperationCanceledException();

                // Binary file uploads (the file data cannot follow a code sent via DSF)
                case 559:
                case 560:
                    if (await Processor.FlushAsync(code))
                    {
                        return new Message(MessageType.Error, $"M{code.MajorNumber} is only supported on USB and serial inputs of the main board");
                    }
                    throw new OperationCanceledException();

                // Synchronise motion systems
                case 598:
                    // The file readers must rendezvous here like the firmware ones do, else read-ahead evaluates expressions and meta keywords out of order
                    if (code.IsFromFileChannel && !await Processor.FlushAsync(code, syncFileStreams: true))
                    {
                        throw new OperationCanceledException();
                    }
                    break;

                // Fork input reader
                case 606:
                    if (await Processor.FlushAsync(code))
                    {
                        if (code.TryGetInt('S', out int sParam) && sParam == 1)
                        {
                            using (await Provider.AccessReadOnlyAsync())
                            {
                                if (Provider.Get.Inputs[CodeChannel.File2] is null)
                                {
                                    // Command not supported. Let RRF decide what to do
                                    break;
                                }
                            }

                            // Try to fork the file and report an error if anything went wrong
                            Message result = await JobProcessor.ForkAsync(code.CancellationToken);
                            if (result.Type != MessageType.Success)
                            {
                                return result;
                            }
                        }

                        // Let RRF carry on
                        break;
                    }
                    throw new OperationCanceledException();

                // Start/stop event logging to SD card
                case 929:
                    if (await Processor.FlushAsync(code))
                    {
                        if (!code.TryGetInt('S', out int sParam))
                        {
                            using (await Provider.AccessReadOnlyAsync())
                            {
                                if (Provider.Get.State.LogLevel == DuetAPI.ObjectModel.LogLevel.Off)
                                {
                                    return new Message(MessageType.Success, "Event logging is disabled");
                                }
                                return new Message(MessageType.Success, $"Event logging is enabled at log level {Provider.Get.State.LogLevel.ToString().ToLowerInvariant()}");
                            }
                        }

                        if (sParam > 0 && sParam < 4)
                        {
                            DuetAPI.ObjectModel.LogLevel logLevel = sParam switch
                            {
                                1 => DuetAPI.ObjectModel.LogLevel.Warn,
                                2 => DuetAPI.ObjectModel.LogLevel.Info,
                                3 => DuetAPI.ObjectModel.LogLevel.Debug,
                                _ => DuetAPI.ObjectModel.LogLevel.Off
                            };

                            string defaultLogFile = Utility.Logger.DefaultLogFile;
                            using (await Provider.AccessReadOnlyAsync())
                            {
                                if (!string.IsNullOrEmpty(Provider.Get.State.LogFile))
                                {
                                    defaultLogFile = Provider.Get.State.LogFile;
                                }
                            }

                            await Utility.Logger.StartAsync(code.GetString('P', defaultLogFile), logLevel);
                        }
                        else
                        {
                            await Utility.Logger.StopAsync();
                        }
                        return new Message();
                    }
                    throw new OperationCanceledException();

                // Update the firmware
                case 997:
                    if (code.GetIntArray('S', [0]).Contains(0) && code.GetInt('B', 0) == 0)
                    {
                        if (await Processor.FlushAsync(code))
                        {
                            // Get the IAP and Firmware files
                            string? iapFile, firmwareFile;
                            using (await Provider.AccessReadOnlyAsync())
                            {
                                if (Provider.Get.Boards.Count == 0)
                                {
                                    return new Message(MessageType.Error, "No boards have been detected");
                                }

                                // There are now two different IAP binaries, check which one to use
                                iapFile = Provider.Get.Boards[0].IapFileNameSBC;
                                if (!code.TryGetString('P', out firmwareFile))
                                {
                                    firmwareFile = Provider.Get.Boards[0].FirmwareFileName;
                                }
                            }

                            if (string.IsNullOrEmpty(iapFile) || string.IsNullOrEmpty(firmwareFile))
                            {
                                return new Message(MessageType.Error, "Cannot update firmware because IAP and firmware filenames are unknown");
                            }

                            string physicalIapFile = await FilePath.ToPhysicalAsync(iapFile, FileDirectory.Firmware);
                            if (!File.Exists(physicalIapFile))
                            {
                                string fallbackIapFile = await FilePath.ToPhysicalAsync($"0:/firmware/{iapFile}");
                                if (!File.Exists(fallbackIapFile))
                                {
                                    fallbackIapFile = await FilePath.ToPhysicalAsync(iapFile, FileDirectory.System);
                                    if (!File.Exists(fallbackIapFile))
                                    {
                                        return new Message(MessageType.Error, $"Failed to find IAP file {iapFile}");
                                    }
                                }
                                _logger.Warn("Using fallback IAP file {0}", fallbackIapFile);
                                physicalIapFile = fallbackIapFile;
                            }

                            string physicalFirmwareFile = await FilePath.ToPhysicalAsync(firmwareFile, FileDirectory.Firmware);
                            if (!File.Exists(physicalFirmwareFile))
                            {
                                string fallbackFirmwareFile = await FilePath.ToPhysicalAsync($"0:/firmware/{firmwareFile}");
                                if (!File.Exists(fallbackFirmwareFile))
                                {
                                    fallbackFirmwareFile = await FilePath.ToPhysicalAsync(firmwareFile, FileDirectory.System);
                                    if (!File.Exists(fallbackFirmwareFile))
                                    {
                                        return new Message(MessageType.Error, $"Failed to find firmware file {firmwareFile}");
                                    }
                                }
                                _logger.Warn("Using fallback firmware file {0}", fallbackFirmwareFile);
                                physicalFirmwareFile = fallbackFirmwareFile;
                            }

                            // IAP erases the flash before it receives the firmware image, so an empty file would brick the board
                            if (new FileInfo(physicalFirmwareFile).Length == 0)
                            {
                                return new Message(MessageType.Error, $"Firmware file {firmwareFile} is empty");
                            }

                            // Stop all the plugins
                            Commands.StopPlugins stopCommand = new();
                            await stopCommand.Execute();

                            // Flash the firmware
                            await using FileStream iapStream = new(physicalIapFile, FileMode.Open, FileAccess.Read, FileShare.Read, Settings.FileBufferSize);
                            await using FileStream firmwareStream = new(physicalFirmwareFile, FileMode.Open, FileAccess.Read, FileShare.Read, Settings.FileBufferSize);
                            if (Path.GetExtension(firmwareFile).Equals(".uf2", StringComparison.OrdinalIgnoreCase))
                            {
                                await using MemoryStream unpackedFirmwareStream = await Firmware.UnpackUF2(firmwareStream);
                                await SPI.Interface.UpdateFirmware(iapStream, unpackedFirmwareStream);
                            }
                            else
                            {
                                await SPI.Interface.UpdateFirmware(iapStream, firmwareStream);
                            }

                            // Updating the firmware resets the controller, which invalidates every channel and cancels
                            // this very code. Reassign its cancellation token so it can report success instead of cancelled
                            code.ResetCancellationToken();

                            // Terminate the program - or - restart the plugins when done
                            if (Settings.UpdateOnly || !Settings.NoTerminateOnReset)
                            {
                                _ = code.Task.ContinueWith(async task =>
                                {
                                    await task;
                                    await Program.ShutdownAsync();
                                }, TaskContinuationOptions.RunContinuationsAsynchronously);
                            }
                            else
                            {
                                await Updater.WaitForFullUpdate();

                                Commands.StartPlugins startCommand = new();
                                await startCommand.Execute();
                            }
                            return new Message();
                        }
                        throw new OperationCanceledException();
                    }
                    break;

                // Request resend of line
                case 998:
                    throw new NotSupportedException();

                // Reset controller
                case 999:
                    if (code.Parameters.Count == 0)
                    {
                        if (code.Flags.HasFlag(CodeFlags.IsPrioritized) || await Processor.FlushAsync(code))
                        {
                            // Wait for potential firmware updates to complete first
                            await SPI.Interface.WaitForUpdateAsync();

                            // Perform firmware reset but don't wait longer than 4.5s
                            Task resetTask = SPI.Interface.ResetFirmware();
                            Task completedTask = await Task.WhenAny(resetTask, Task.Delay(4500, Program.CancellationToken));
                            if (resetTask != completedTask)
                            {
                                // Reset timed out, kill this program
                                await Program.ShutdownAsync(true);
                                return new Message(MessageType.Error, "Reset timed out, killing DCS");
                            }

                            // Firmware reset
                            return new Message();
                        }
                        throw new OperationCanceledException();
                    }
                    break;
            }
            return null;
        }

        /// <summary>
        /// React to an executed M-code before its result is returned
        /// </summary>
        /// <param name="code">Code processed by RepRapFirmware</param>
        /// <returns>Result to output</returns>
        /// <remarks>This method shall be used only to update values that are time-critical. Others are supposed to be updated via the object model</remarks>
        public static async Task CodeExecuted(Commands.Code code)
        {
            if (code.Result is null || code.Result.Type != MessageType.Success)
            {
                return;
            }

            switch (code.MajorNumber)
            {
                // Stop or Unconditional stop
                // Sleep or Conditional stop
                // Resume print
                // Select file and start SD print
                // Simulate file
                case 0:
                case 1:
                case 24:
                case 32:
                case 37:
                    // RRF has executed the code, so the job must follow even if the macro that sent it is aborted right after it, e.g. by M99
                    using (await JobProcessor.LockAsync(Program.CancellationToken))
                    {
                        // Start sending file instructions to RepRapFirmware or finish the cancellation process
                        JobProcessor.Resume();
                    }
                    break;

                // Pop
                case 121:
                    await Updater.WaitForFullUpdate(code.CancellationToken);        // This may change inputs[].active, so sync the OM here
                    break;

                // Diagnostics
                case 122:
                    if (code.GetParameter('B') is not { IsExpression: true } && code.GetParameter('P') is not { IsExpression: true } && code.GetInt('B', 0) == 0 && code.GetInt('P', 0) == 0 && code.GetUnprecedentedString() != "DSF" && !string.IsNullOrEmpty(code.Result.Content))
                    {
                        // Append our own diagnostics to RRF's M122 output
                        await Diagnostics(code.Result);
                    }
                    break;

                // Send/receive data
                case 260:
                case 261:
                    if (code.Result?.Type != MessageType.Error && code.File != null && code.TryGetString('V', out string? varName))
                    {
                        // These codes can create local variables, so keep track of them
                        using (await code.File.LockAsync())
                        {
                            code.File.AddLocalVariable(code, varName);
                        }
                    }
                    break;

                // Query object model
                case 409:
                    if (code.HasParameter('I') && !string.IsNullOrWhiteSpace(code.Result.Content))
                    {
                        // Clear output of M409 K"..." I1 case an outdated firmware version is used with this DSF build
                        code.Result.Content = string.Empty;
                    }
                    break;

                // Select movement queue number
                case 596:
                    // This changes the executing state of the channel; track it locally because the OM copy of inputs[].active lags behind
                    if (code.Result?.Type != MessageType.Error && code.TryGetInt('P', out int commandedQueue))
                    {
                        Processor.SetCommandedQueue(code.Channel, commandedQueue);
                    }
                    break;

                // Fork input reader
                case 606:
                    if (code.TryGetInt('S', out int sParam) && sParam == 1)
                    {
                        // RRF has forked the input reader, so the second job must start even if a pause cancels the codes of the job right now
                        _logger.Debug("Requesting full model update after M606 S1");
                        await Updater.WaitForFullUpdate(Program.CancellationToken);     // This changes inputs[].active, so sync the OM here
                        _logger.Debug("Requested full model update after M606 S1");

                        Processor.SetFileStreamsForked(true);
                        SPI.Channel.Processor.StartCopiedMacros();
                        using (await JobProcessor.LockAsync())
                        {
                            JobProcessor.StartSecondJob();
                        }
                    }
                    break;

                // Reset controller
                case 999:
                    if (!Settings.NoTerminateOnReset && code.Parameters.Count == 0)
                    {
                        // DCS is supposed to terminate via M999 unless this option is explicitly disabled
                        _ = code.Task.ContinueWith(async task =>
                        {
                            await task;
                            await Program.ShutdownAsync();
                        }, TaskContinuationOptions.RunContinuationsAsynchronously);
                    }
                    break;
            }
        }

        /// <summary>
        /// Print the diagnostics
        /// </summary>
        /// <param name="result">Target to write to</param>
        /// <returns>Asynchronous task</returns>
        private static async Task Diagnostics(Message result)
        {
            BuildDateTimeAttribute buildAttribute = (BuildDateTimeAttribute)Attribute.GetCustomAttribute(System.Reflection.Assembly.GetExecutingAssembly(), typeof(BuildDateTimeAttribute))!;
            StringBuilder builder = new();
            builder.AppendLine("=== Duet Control Server ===");
            builder.AppendLine($"Duet Control Server version {Program.Version} ({buildAttribute.Date ?? "unknown build time"}, {(Environment.Is64BitProcess ? "64-bit" : "32-bit")})");

            Processor.Diagnostics(builder);
            await JobProcessor.Diagnostics(builder);
            IPC.Processors.CodeInterception.Diagnostics(builder);
            Provider.Diagnostics(builder);
            await SPI.Interface.Diagnostics(builder);

            result.Append(MessageType.Success, builder.ToString());
        }
    }
}
