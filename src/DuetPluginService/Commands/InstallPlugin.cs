using DuetAPI.ObjectModel;
using DuetAPI.Utility;
using Nito.AsyncEx;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DuetPluginService.Commands
{
    /// <summary>
    /// Implementation of the <see cref="DuetAPI.Commands.InstallPlugin"/> command
    /// </summary>
    public sealed class InstallPlugin : DuetAPI.Commands.InstallPlugin
    {
        /// <summary>
        /// Logger instance
        /// </summary>
        private NLog.Logger? _logger;

        /// <summary>
        /// Install or upgrade a plugin
        /// </summary>
        /// <returns>Asynchronous task</returns>
        /// <exception cref="ArgumentException">Plugin installation failed</exception>
        public override async Task Execute()
        {
            // Extract the plugin manifest
            using ZipArchive zipArchive = ZipFile.OpenRead(PluginFile);
            Plugin plugin = await ExtractManifest(zipArchive);
            _logger = NLog.LogManager.GetLogger($"Plugin {plugin.Id}");

            if (Program.IsRoot)
            {
                // Run preinstall routine if needed
                if (plugin.SbcPackageDependencies.Count > 0 && !string.IsNullOrEmpty(Settings.PreinstallPackageCommand))
                {
                    _logger.Info("Running preinstall command");
                    using Process process = Process.Start(Settings.PreinstallPackageCommand, Settings.PreinstallPackageArguments);
                    await process.WaitForExitAsync(Program.CancellationToken);
                }

                // Mask only units that do not exist yet, before the package scripts can enable or start them.
                // The record lists the units masked by this plugin so that upgrades and uninstalls leave other masks alone
                string maskRecord = Path.Combine(Settings.MaskedUnitsDirectory, $"{plugin.Id}.masked");
                List<string> maskedUnits = File.Exists(maskRecord) ? [.. await File.ReadAllLinesAsync(maskRecord, Program.CancellationToken)] : [];
                int previouslyMasked = maskedUnits.Count;
                try
                {
                    foreach (string unit in plugin.SbcMaskedUnits)
                    {
                        if (maskedUnits.Contains(unit))
                        {
                            continue;
                        }

                        bool maskedByOtherPlugin = IsUnitMaskedByOtherPlugin(plugin.Id, unit);
                        if (!maskedByOtherPlugin && await RunUnitCommandAsync(Settings.CheckUnitCommand, Settings.CheckUnitArguments, unit, Program.CancellationToken) == 0)
                        {
                            _logger.Info("Not masking unit {0} because it exists already", unit);
                        }
                        else
                        {
                            _logger.Info("Masking unit {0}", unit);
                            if (!maskedByOtherPlugin && await RunUnitCommandAsync(Settings.MaskUnitCommand, Settings.MaskUnitArguments, unit, Program.CancellationToken) != 0)
                            {
                                throw new ArgumentException($"Failed to mask unit {unit}");
                            }
                            maskedUnits.Add(unit);
                            Directory.CreateDirectory(Settings.MaskedUnitsDirectory);
                            await File.WriteAllLinesAsync(maskRecord, maskedUnits, Program.CancellationToken);
                        }
                    }

                    // Install plugin dependencies
                    foreach (string package in plugin.SbcPackageDependencies)
                    {
                        _logger.Info("Installing package {0}", package);
                        await InstallPackage(package);
                    }
                }
                catch
                {
                    // Units masked for an installation that did not complete must not stay masked. The token may be cancelled already
                    foreach (string unit in maskedUnits.Skip(previouslyMasked))
                    {
                        if (IsUnitMaskedByOtherPlugin(plugin.Id, unit))
                        {
                            _logger.Info("Unit {0} remains masked for another plugin", unit);
                        }
                        else
                        {
                            _logger.Info("Unmasking unit {0}", unit);
                            await RunUnitCommandAsync(Settings.UnmaskUnitCommand, Settings.UnmaskUnitArguments, unit, CancellationToken.None);
                        }
                    }
                    maskedUnits.RemoveRange(previouslyMasked, maskedUnits.Count - previouslyMasked);
                    if (maskedUnits.Count > 0)
                    {
                        await File.WriteAllLinesAsync(maskRecord, maskedUnits, CancellationToken.None);
                    }
                    else if (File.Exists(maskRecord))
                    {
                        File.Delete(maskRecord);
                    }
                    throw;
                }

                // Release masked units that no installed package provides or that the plugin no longer lists
                foreach (string unit in maskedUnits.ToArray())
                {
                    if (!plugin.SbcMaskedUnits.Contains(unit) || !Settings.PackageUnitDirectories.Any(directory => File.Exists(Path.Combine(directory, unit))))
                    {
                        if (IsUnitMaskedByOtherPlugin(plugin.Id, unit))
                        {
                            _logger.Info("Unit {0} remains masked for another plugin", unit);
                        }
                        else
                        {
                            _logger.Info("Unmasking unit {0}", unit);
                            if (await RunUnitCommandAsync(Settings.UnmaskUnitCommand, Settings.UnmaskUnitArguments, unit, Program.CancellationToken) != 0)
                            {
                                throw new ArgumentException($"Failed to unmask unit {unit}");
                            }
                        }
                        maskedUnits.Remove(unit);
                    }
                }

                if (maskedUnits.Count > 0)
                {
                    await File.WriteAllLinesAsync(maskRecord, maskedUnits, Program.CancellationToken);
                }
                else if (File.Exists(maskRecord))
                {
                    File.Delete(maskRecord);
                }

                // Apply security profile for this plugin unless it gets root permissions anyway
                if (!plugin.SbcPermissions.HasFlag(SbcPermissions.SuperUser))
                {
                    await Permissions.Manager.InstallProfile(plugin);
                    _logger.Info("Security profile installed");
                }
            }
            else
            {
                // Delete old files
                string pluginBase = Path.Combine(Settings.PluginDirectory, plugin.Id);
                if (!Upgrade && Directory.Exists(pluginBase))
                {
                    try
                    {
                        _logger.Warn("Deleting previous installation directory");
                        Directory.Delete(pluginBase, true);
                    }
                    catch
                    {
                        _logger.Error("Failed to remove previous installation directory {0}", pluginBase);
                        throw new ArgumentException($"Failed to remove previous installation directory {pluginBase}");
                    }
                }

                // Clear file lists, they are assigned during the installation
                plugin.DsfFiles.Clear();
                plugin.DwcFiles.Clear();
                plugin.SdFiles.Clear();
                _logger.Info("Installing files");

                // Register the plugin before it is installed so that a failed installation can be rolled back via its file lists
                using (await Plugins.LockAsync())
                {
                    Plugins.List.Add(plugin);
                }

                // Make plugin directory
                if (!Directory.Exists(pluginBase))
                {
                    _logger.Debug("Creating plugin base directory {0}", pluginBase);
                    Directory.CreateDirectory(pluginBase);
                }

                // Install new plugin files
                string architecture = RuntimeInformation.OSArchitecture switch
                {
                    Architecture.Arm => "arm",
                    Architecture.Arm64 => "arm64",
                    Architecture.X86 => "x86",
                    Architecture.X64 => "x86_64",
                    _ => "unknown"
                };

                foreach (ZipArchiveEntry entry in zipArchive.Entries)
                {
                    // Ignore plugin.json, it will be written when this archive has been extracted
                    // Also ignore directories, they are automatically created below
                    if (entry.FullName == "plugin.json" || entry.FullName.EndsWith('/'))
                    {
                        continue;
                    }

                    string fileName;
                    if (entry.FullName.StartsWith("dsf/"))
                    {
                        // Put DSF plugin files into <PluginDirectory>/<PluginName>/dsf
                        fileName = Path.Combine(pluginBase, entry.FullName);
                        plugin.DsfFiles.Add(entry.FullName[4..]);
                    }
                    else if (entry.FullName.StartsWith("dwc/"))
                    {
                        // Put DWC plugin files into <PluginDirectory>/<PluginName>/dwc
                        fileName = Path.Combine(pluginBase, entry.FullName);
                        plugin.DwcFiles.Add(entry.FullName[4..]);
                    }
                    else if (entry.FullName.StartsWith("sd/"))
                    {
                        // Put SD files into 0:/
                        fileName = Path.Combine(Settings.BaseDirectory, entry.FullName[3..]);
                        plugin.SdFiles.Add(entry.FullName[3..]);
                    }
                    else
                    {
                        // Skip other files
                        _logger.Warn("Skipping installation of file {0}", entry.FullName);
                        continue;
                    }

                    // Make sure the parent directory exists
                    string parentDirectory = Path.GetDirectoryName(fileName)!;
                    if (!Directory.Exists(parentDirectory))
                    {
                        _logger.Debug("Creating new directory {0}", parentDirectory);
                        Directory.CreateDirectory(parentDirectory);
                    }

                    // Extract the file
                    if (File.Exists(fileName) && plugin.SbcConfigFiles.Any(file => fileName == Path.Combine(Settings.BaseDirectory, "sys", file) || fileName == Path.Combine(Settings.BaseDirectory, file)))
                    {
                        _logger.Debug("Not overwriting config file {0}", entry.FullName);
                    }
                    else
                    {
                        _logger.Debug("Extracting {0} to {1}", entry.FullName, fileName);
                        await using FileStream fileStream = new(fileName, FileMode.Create, FileAccess.Write, FileShare.None);
                        await using Stream zipFileStream = entry.Open();
                        await zipFileStream.CopyToAsync(fileStream);

                        // Make program binaries executable
                        if (!string.IsNullOrEmpty(plugin.SbcExecutable) &&
                            (entry.FullName == "dsf/" + plugin.SbcExecutable || entry.FullName == $"dsf/{architecture}/{plugin.SbcExecutable}" ||
                             plugin.SbcExtraExecutables.Any(executable => (entry.FullName == "dsf/" + executable) || (entry.FullName == $"dsf/{architecture}/{executable}"))))
                        {
                            _logger.Debug("Changing mode of {0} to 770", fileName);
                            LinuxApi.Commands.Chmod(fileName,
                                LinuxApi.UnixPermissions.Write | LinuxApi.UnixPermissions.Read | LinuxApi.UnixPermissions.Execute,
                                LinuxApi.UnixPermissions.Write | LinuxApi.UnixPermissions.Read | LinuxApi.UnixPermissions.Execute,
                                LinuxApi.UnixPermissions.None);
                        }
                    }
                }

                // Retrieve the SBC executable
                if (!string.IsNullOrEmpty(plugin.SbcExecutable))
                {
                    string sbcExecutable = Path.Combine(pluginBase, "dsf", architecture, plugin.SbcExecutable);
                    if (!File.Exists(sbcExecutable))
                    {
                        sbcExecutable = Path.Combine(pluginBase, "dsf", plugin.SbcExecutable);
                    }

                    if (!File.Exists(sbcExecutable))
                    {
                        throw new ArgumentException($"SBC executable {plugin.SbcExecutable} not found");
                    }
                }

                // Install the web files. Try to use a symlink or copy the files if that failed
                foreach (string dwcFile in plugin.DwcFiles)
                {
                    string pluginWwwPath = Path.Combine(pluginBase, "dwc", dwcFile);
                    string installWwwPath = Path.Combine(Settings.BaseDirectory, "www", dwcFile);

                    // Create parent directory first
                    string directory = Path.GetDirectoryName(installWwwPath)!;
                    if (!Directory.Exists(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

#if true
# if NET_7_0_OR_GREATER
#  warning check if this is fixed in ASP.NET 7
# endif
                    // Copy the file. ASP.NET 5 and 6 do not perform lstat on symlinks so files served from symlinks are always truncated.
                    // It seems like .NET 6 also treats symlinks as open files for some reason, check if this is still the case in .NET 7 or later
                    _logger.Debug("Copying {0} -> {1}", pluginWwwPath, installWwwPath);
                    File.Copy(pluginWwwPath, installWwwPath, true);
#else
                    // Attempt to symlink or copy the file
                    if (!File.Exists(installWwwPath))
                    {
                        try
                        {
                            _logger.Debug("Trying to create symlink {0} -> {1}", pluginWwwPath, installWwwPath);
                            LinuxApi.Commands.Symlink(pluginWwwPath, installWwwPath);
                        }
                        catch (IOException e)
                        {
                            _logger.Debug(e);
                            _logger.Warn("Failed to create symlink to web directory, trying to copy web file instead...");
                            File.Copy(pluginWwwPath, installWwwPath);
                        }
                    }
#endif
                }

                // Install refreshed plugin manifest
                _logger.Debug("Installing plugin manifest");
                string manifestFilename = Path.Combine(Settings.PluginDirectory, $"{plugin.Id}.json");
                await using (FileStream manifestFile = new(manifestFilename, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await JsonSerializer.SerializeAsync(manifestFile, plugin, JsonHelper.DefaultJsonOptions);
                }

                // Install Python packages. Because we're using a venv, this must happen after all other installation steps
                if (plugin.SbcPythonDependencies.Count > 0)
                {
                    _logger.Debug("Installing Python dependencies");
                    await InstallPythonPackages(plugin.Id);
                }

                // Done
                _logger.Info("File installation complete");
            }

            // Plugin has been installed
            if (Program.IsRoot)
            {
                // The file lists are only in the manifest written by the regular service, and uninstalling a super-user plugin needs them
                string manifestFile = Path.Combine(Settings.PluginDirectory, $"{plugin.Id}.json");
                if (File.Exists(manifestFile))
                {
                    await using FileStream manifestStream = new(manifestFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using JsonDocument manifestJson = await JsonDocument.ParseAsync(manifestStream, cancellationToken: Program.CancellationToken);
                    plugin.UpdateFromJson(manifestJson.RootElement, false);
                }

                using (await Plugins.LockAsync())
                {
                    Plugins.List.Add(plugin);
                }
            }
        }

        /// <summary>
        /// Extract, parse, and verify the plugin manifest
        /// </summary>
        /// <param name="zipArchive">ZIP archive containing the plugin files</param>
        /// <returns>Plugin manifest</returns>
        /// <exception cref="ArgumentException">Plugin is incompatible</exception>
        private static async Task<Plugin> ExtractManifest(ZipArchive zipArchive)
        {
            // Extract the plugin manifest
            ZipArchiveEntry? manifestFile = zipArchive.GetEntry("plugin.json") ?? throw new ArgumentException("plugin.json not found in the ZIP file");
            Plugin plugin = new();
            await using (Stream manifestStream = manifestFile.Open())
            {
                using JsonDocument manifestJson = await JsonDocument.ParseAsync(manifestStream);
                plugin.UpdateFromJson(manifestJson.RootElement, false);
            }
            plugin.Pid = -1;

            // Check for reserved permissions
            if (plugin.SbcPermissions.HasFlag(SbcPermissions.ServicePlugins))
            {
                throw new ArgumentException("ServicePlugins permission is reserved for internal purposes");
            }

            // All OK
            return plugin;
        }

        /// <summary>
        /// Lock for installing system packages
        /// </summary>
        private static readonly AsyncLock _packageLock = new();

        /// <summary>
        /// Install a Linux package
        /// </summary>
        /// <param name="package">Name of the package to install</param>
        private static async Task InstallPackage(string package)
        {
            if (!Program.IsRoot)
            {
                throw new ArgumentException("Cannot install packages as regular user");
            }

            using (await _packageLock.LockAsync(Program.CancellationToken))
            {
                ProcessStartInfo startInfo = new()
                {
                    FileName = Settings.InstallPackageCommand,
                    Arguments = Settings.InstallPackageArguments.Replace("{package}", package)
                };
                foreach (var kv in Settings.InstallPackageEnvironment)
                {
                    startInfo.EnvironmentVariables.Add(kv.Key, kv.Value);
                }

                using Process? process = Process.Start(startInfo);
                if (process is not null)
                {
                    await process.WaitForExitAsync(Program.CancellationToken);
                    if (process.ExitCode != 0)
                    {
                        throw new ArgumentException($"Failed to install package {package}, package manager exited with code {process.ExitCode}");
                    }
                }
            }
        }

        /// <summary>
        /// Run a systemd unit command
        /// </summary>
        /// <param name="command">Command to run</param>
        /// <param name="arguments">Command-line arguments with a {unit} placeholder</param>
        /// <param name="unit">Name of the unit</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Exit code of the command</returns>
        internal static async Task<int> RunUnitCommandAsync(string command, string arguments, string unit, CancellationToken cancellationToken)
        {
            using Process process = Process.Start(command, arguments.Replace("{unit}", unit));
            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode;
        }

        /// <summary>
        /// Check if another plugin has recorded a systemd unit as masked by it
        /// </summary>
        /// <param name="pluginId">Identifier of the plugin asking</param>
        /// <param name="unit">Name of the unit</param>
        /// <returns>True if another plugin relies on the unit being masked</returns>
        internal static bool IsUnitMaskedByOtherPlugin(string pluginId, string unit)
        {
            return Directory.Exists(Settings.MaskedUnitsDirectory) && Directory.EnumerateFiles(Settings.MaskedUnitsDirectory, "*.masked").Any(file => Path.GetFileNameWithoutExtension(file) != pluginId && File.ReadLines(file).Contains(unit));
        }

        /// <summary>
        /// Install a Python package
        /// </summary>
        /// <param name="plugin">Plugin identifier</param>
        private static async Task InstallPythonPackages(string plugin)
        {
            if (Program.IsRoot)
            {
                throw new ArgumentException("Cannot install Python packages as root");
            }

            using (await _packageLock.LockAsync(Program.CancellationToken))
            {
                ProcessStartInfo startInfo = new()
                {
                    FileName = Settings.InstallPythonPackageCommand,
                    Arguments = Settings.InstallPythonPackageArguments
                        .Replace("{manifestFile}", Path.Combine(Settings.PluginDirectory, plugin + ".json"))
                        .Replace("{pluginPath}", Path.Combine(Settings.PluginDirectory, plugin))
                };
                foreach (var kv in Settings.InstallPackageEnvironment)
                {
                    startInfo.EnvironmentVariables.Add(kv.Key, kv.Value);
                }

                using Process? process = Process.Start(startInfo);
                if (process is not null)
                {
                    try
                    {
                        await process.WaitForExitAsync(Program.CancellationToken);
                    }
                    catch (OperationCanceledException) when (!process.HasExited)
                    {
                        try
                        {
                            // The installer only cleans up after itself and marks the venv as incomplete if it gets SIGTERM
                            LinuxApi.Commands.Kill(process.Id, LinuxApi.Signal.SIGTERM);

                            // Do not link this CTS to the main CTS because we are shutting down at this point
                            using CancellationTokenSource timeoutCts = new(Settings.StopTimeout);
                            await process.WaitForExitAsync(timeoutCts.Token);
                        }
                        catch (Exception e) when (e is OperationCanceledException or ArgumentException)
                        {
                            process.Kill(true);
                        }
                        throw;
                    }

                    if (process.ExitCode != 0)
                    {
                        throw new ArgumentException($"Failed to install packages for plugin {plugin}, package manager exited with code {process.ExitCode}");
                    }
                }
            }
        }
    }
}
