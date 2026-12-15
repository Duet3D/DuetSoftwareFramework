using DuetAPI.ObjectModel;
using DuetAPI.Utility;
using DuetAPIClient;
using DuetPluginService.PermissionManagers;
using DuetSharedLibrary;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DuetPluginService.IPC;

/// <summary>
/// Implementation of the <see cref="DuetAPI.Commands.InstallPlugin"/> command
/// </summary>
/// <param name="permissionManager">Permission manager</param>
/// <param name="pluginStore">Plugin store</param>
/// <param name="loggerFactory">Logger factory</param>
/// <param name="settings">Application settings</param>
public sealed class InstallPlugin(IPermissionManager permissionManager, PluginStore pluginStore, ILoggerFactory loggerFactory, IOptions<Settings> settings) : DuetAPI.Commands.InstallPlugin
{
    private readonly Settings _settings = settings.Value;

    /// <summary>
    /// Install or upgrade a plugin
    /// </summary>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Asynchronous task</returns>
    /// <exception cref="ArgumentException">Plugin installation failed</exception>
    [UnsupportedOSPlatform("windows")]
    public override async Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        // Extract the plugin manifest
        using ZipArchive zipArchive = ZipFile.OpenRead(PluginFile);
        Plugin plugin = await ExtractManifest(zipArchive);
        ILogger logger = loggerFactory.CreateLogger($"Plugin {plugin.Id}");

        // Obtain virtual SD path
        string sdPath;
        using (CommandConnection connection = new())
        {
            await connection.ConnectAsync(_settings.SocketPath, cancellationToken);
            sdPath = await connection.ResolvePathAsync("0:/", cancellationToken);
        }

        if (Environment.IsPrivilegedProcess)
        {
            // Run preinstall routine if needed
            if (plugin.SbcPackageDependencies.Count > 0 && !string.IsNullOrEmpty(_settings.PreinstallPackageCommand))
            {
                logger.LogInformation("Running preinstall command");
                using Process process = Process.Start(_settings.PreinstallPackageCommand, _settings.PreinstallPackageArguments);
                await process.WaitForExitAsync(cancellationToken);
            }

            // Mask only units that do not exist yet, before the package scripts can enable or start them.
            // The record lists the units masked by this plugin so that upgrades and uninstalls leave other masks alone
            string maskRecord = Path.Combine(_settings.MaskedUnitsDirectory, $"{plugin.Id}.masked");
            List<string> maskedUnits = File.Exists(maskRecord) ? [.. await File.ReadAllLinesAsync(maskRecord, cancellationToken)] : [];
            int previouslyMasked = maskedUnits.Count;
            List<string> newPackages = [];
            try
            {
                foreach (string unit in plugin.SbcMaskedUnits)
                {
                    if (maskedUnits.Contains(unit))
                    {
                        continue;
                    }

                    bool maskedByOtherPlugin = IsUnitMaskedByOtherPlugin(_settings, plugin.Id, unit);
                    if (!maskedByOtherPlugin && await RunUnitCommandAsync(_settings.CheckUnitCommand, _settings.CheckUnitArguments, unit, cancellationToken) == 0)
                    {
                        logger.LogInformation("Not masking unit {Unit} because it exists already", unit);
                    }
                    else
                    {
                        logger.LogInformation("Masking unit {Unit}", unit);
                        if (!maskedByOtherPlugin && await RunUnitCommandAsync(_settings.MaskUnitCommand, _settings.MaskUnitArguments, unit, cancellationToken) != 0)
                        {
                            throw new ArgumentException($"Failed to mask unit {unit}");
                        }
                        maskedUnits.Add(unit);
                        Directory.CreateDirectory(_settings.MaskedUnitsDirectory);
                        await File.WriteAllLinesAsync(maskRecord, maskedUnits, cancellationToken);
                    }
                }

                // Install plugin dependencies
                foreach (string package in plugin.SbcPackageDependencies)
                {
                    bool isNew = await RunPackageCommandAsync(_settings, _settings.CheckPackageCommand, _settings.CheckPackageArguments, package, true, cancellationToken) != 0;
                    logger.LogInformation("Installing package {Package}", package);
                    await InstallPackage(package, cancellationToken);
                    if (isNew)
                    {
                        newPackages.Add(package);
                    }
                }

                // The record lists the packages this plugin brought along so that they can be removed with it
                if (newPackages.Count > 0)
                {
                    string packageRecord = Path.Combine(_settings.MaskedUnitsDirectory, $"{plugin.Id}.packages");
                    Directory.CreateDirectory(_settings.MaskedUnitsDirectory);
                    await File.WriteAllLinesAsync(packageRecord, File.Exists(packageRecord) ? (await File.ReadAllLinesAsync(packageRecord, cancellationToken)).Union(newPackages) : newPackages, cancellationToken);
                }
            }
            catch
            {
                // Packages have to go before their units are unmasked, else a retry finds the units and does not mask them. The token may be cancelled already
                await UninstallPackagesAsync(_settings, newPackages, logger);

                // Units masked for an installation that did not complete must not stay masked
                foreach (string unit in maskedUnits.Skip(previouslyMasked))
                {
                    if (IsUnitMaskedByOtherPlugin(_settings, plugin.Id, unit))
                    {
                        logger.LogInformation("Unit {Unit} remains masked for another plugin", unit);
                    }
                    else
                    {
                        logger.LogInformation("Unmasking unit {Unit}", unit);
                        await RunUnitCommandAsync(_settings.UnmaskUnitCommand, _settings.UnmaskUnitArguments, unit, CancellationToken.None);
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
                if (!plugin.SbcMaskedUnits.Contains(unit) || !_settings.PackageUnitDirectories.Any(directory => File.Exists(Path.Combine(directory, unit))))
                {
                    if (IsUnitMaskedByOtherPlugin(_settings, plugin.Id, unit))
                    {
                        logger.LogInformation("Unit {Unit} remains masked for another plugin", unit);
                    }
                    else
                    {
                        logger.LogInformation("Unmasking unit {Unit}", unit);
                        if (await RunUnitCommandAsync(_settings.UnmaskUnitCommand, _settings.UnmaskUnitArguments, unit, cancellationToken) != 0)
                        {
                            throw new ArgumentException($"Failed to unmask unit {unit}");
                        }
                    }
                    maskedUnits.Remove(unit);
                }
            }

            if (maskedUnits.Count > 0)
            {
                await File.WriteAllLinesAsync(maskRecord, maskedUnits, cancellationToken);
            }
            else if (File.Exists(maskRecord))
            {
                File.Delete(maskRecord);
            }

            // Apply security profile for this plugin unless it gets root permissions anyway
            if (!plugin.SbcPermissions.HasFlag(SbcPermissions.SuperUser) && !_settings.DisableAppArmor)
            {

                // Install security profile
                await permissionManager.InstallProfileAsync(plugin, settings.Value.PluginDirectory, sdPath, cancellationToken);
                logger.LogInformation("Security profile installed");
            }
        }
        else
        {
            // Delete old files
            string pluginBase = Path.Combine(settings.Value.PluginDirectory, plugin.Id);
            if (!Upgrade && Directory.Exists(pluginBase))
            {
                try
                {
                    logger.LogWarning("Deleting previous installation directory");
                    Directory.Delete(pluginBase, true);
                }
                catch
                {
                    logger.LogError("Failed to remove previous installation directory {Directory}", pluginBase);
                    throw new ArgumentException($"Failed to remove previous installation directory {pluginBase}");
                }
            }

            // Clear file lists, they are assigned during the installation
            plugin.DsfFiles.Clear();
            plugin.DwcFiles.Clear();
            plugin.SdFiles.Clear();
            logger.LogInformation("Installing files");

            // Register the plugin before it is installed so that a failed installation can be rolled back via its file lists
            using (await pluginStore.LockAsync(cancellationToken))
            {
                pluginStore.Plugins.Add(plugin);
            }

            // Make plugin directory
            if (!Directory.Exists(pluginBase))
            {
                logger.LogDebug("Creating plugin base directory {Directory}", pluginBase);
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
                string allowedBase;
                if (entry.FullName.StartsWith("dsf/"))
                {
                    // Put DSF plugin files into <PluginDirectory>/<PluginName>/dsf
                    fileName = Path.Combine(pluginBase, entry.FullName);
                    allowedBase = pluginBase;
                    plugin.DsfFiles.Add(entry.FullName[4..]);
                }
                else if (entry.FullName.StartsWith("dwc/"))
                {
                    // Put DWC plugin files into <PluginDirectory>/<PluginName>/dwc
                    fileName = Path.Combine(pluginBase, entry.FullName);
                    allowedBase = pluginBase;
                    plugin.DwcFiles.Add(entry.FullName[4..]);
                }
                else if (entry.FullName.StartsWith("sd/"))
                {
                    // Put SD files into 0:/
                    fileName = Path.Combine(sdPath, entry.FullName[3..]);
                    allowedBase = sdPath;
                    plugin.SdFiles.Add(entry.FullName[3..]);
                }
                else
                {
                    // Skip other files
                    logger.LogWarning("Skipping installation of file {File}", entry.FullName);
                    continue;
                }

                // Guard against zip-slip: a malicious archive could use '..' segments or absolute paths in entry names
                // to escape the plugin directory and overwrite files elsewhere
                string resolvedFileName = Path.GetFullPath(fileName);
                string resolvedBase = Path.GetFullPath(allowedBase);
                if (!resolvedFileName.StartsWith(resolvedBase + Path.DirectorySeparatorChar, StringComparison.Ordinal) && resolvedFileName != resolvedBase)
                {
                    throw new ArgumentException($"Refusing to install entry {entry.FullName}: path escapes plugin directory");
                }

                // Make sure the parent directory exists
                string parentDirectory = Path.GetDirectoryName(fileName)!;
                if (!Directory.Exists(parentDirectory))
                {
                    logger.LogDebug("Creating new directory {Directory}", parentDirectory);
                    Directory.CreateDirectory(parentDirectory);
                }

                // Extract the file
                if (File.Exists(fileName) && plugin.SbcConfigFiles.Any(file => fileName == Path.Combine(sdPath, "sys", file) || fileName == Path.Combine(sdPath, file)))
                {
                    logger.LogDebug("Not overwriting config file {File}", entry.FullName);
                }
                else
                {
                    logger.LogDebug("Extracting {CompressedFile} to {File}", entry.FullName, fileName);
                    await using FileStream fileStream = new(fileName, FileMode.Create, FileAccess.Write, FileShare.None);
                    await using Stream zipFileStream = entry.Open();
                    await zipFileStream.CopyToAsync(fileStream);

                    // Make program binaries executable
                    if (!string.IsNullOrEmpty(plugin.SbcExecutable) &&
                        (entry.FullName == "dsf/" + plugin.SbcExecutable || entry.FullName == $"dsf/{architecture}/{plugin.SbcExecutable}" ||
                            plugin.SbcExtraExecutables.Any(executable => (entry.FullName == "dsf/" + executable) || (entry.FullName == $"dsf/{architecture}/{executable}"))))
                    {
                        logger.LogDebug("Changing mode of {File} to 770", fileName);
                        File.SetUnixFileMode(fileName,
                            UnixFileMode.UserWrite | UnixFileMode.UserRead | UnixFileMode.UserExecute |
                            UnixFileMode.GroupWrite | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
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
                string installWwwPath = Path.Combine(sdPath, "www", dwcFile);

                // Create parent directory first
                string directory = Path.GetDirectoryName(installWwwPath)!;
                if (!Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                // Remove any left-over file that may be blocking the path before creating a new one.
                // Path.Exists (unlike File.Exists) returns true for dead symlinks too
                if (Path.Exists(installWwwPath))
                {
                    File.Delete(installWwwPath);
                }

                // Attempt to symlink or copy the file
                try
                {
                    logger.LogDebug("Trying to create symlink {SourceFile} -> {File}", pluginWwwPath, installWwwPath);
                    File.CreateSymbolicLink(installWwwPath, pluginWwwPath);
                }
                catch (IOException e)
                {
                    logger.LogWarning(e, "Failed to create symlink to web directory, trying to copy web file instead...");
                    File.Copy(pluginWwwPath, installWwwPath, true);
                }
            }

            // Install refreshed plugin manifest
            logger.LogDebug("Installing plugin manifest");
            string manifestFilename = Path.Combine(settings.Value.PluginDirectory, $"{plugin.Id}.json");
            await using (FileStream manifestFile = new(manifestFilename, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(manifestFile, plugin, ObjectModelContext.Default.Plugin);
            }

            // Install Python packages. Because we're using a venv, this must happen after all other installation steps
            if (plugin.SbcPythonDependencies.Count > 0)
            {
                logger.LogDebug("Installing Python dependencies");
                await InstallPythonPackages(plugin.Id, cancellationToken);
            }
        }

        // Plugin installed
        if (Environment.IsPrivilegedProcess)
        {
            using (await pluginStore.LockAsync(cancellationToken))
            {
                pluginStore.Plugins.Add(plugin);
            }
        }

        // Done
        logger.LogInformation("Plugin installed");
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

        // Plugins with Python dependencies are launched via bash -c with the arguments interpolated into the
        // double-quoted command string. Reject any char that could break out of that quoting and execute arbitrary code
        if (!string.IsNullOrEmpty(plugin.SbcExecutableArguments) &&
            plugin.SbcExecutableArguments.AsSpan().IndexOfAny(['"', '$', '`', '\\', '\n', '\r']) >= 0)
        {
            throw new ArgumentException("SbcExecutableArguments must not contain shell metacharacters (\", $, `, \\, newline)");
        }

        // All OK
        return plugin;
    }

    /// <summary>
    /// Global lock for installing system packages
    /// </summary>
    private static readonly AsyncLock _packageLock = new();

    /// <summary>
    /// Install a Linux package
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <param name="package">Name of the package to install</param>
    private async Task InstallPackage(string package, CancellationToken cancellationToken)
    {
        if (!Environment.IsPrivilegedProcess)
        {
            throw new ArgumentException("Cannot install packages as regular user");
        }

        using (await _packageLock.LockAsync(cancellationToken))
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = _settings.InstallPackageCommand,
                Arguments = _settings.InstallPackageArguments.Replace("{package}", package)
            };
            foreach (var kv in _settings.InstallPackageEnvironment)
            {
                startInfo.EnvironmentVariables.Add(kv.Key, kv.Value);
            }

            using Process? process = Process.Start(startInfo);
            if (process is not null)
            {
                await process.WaitForExitAsync(cancellationToken);
                if (process.ExitCode != 0)
                {
                    throw new ArgumentException($"Failed to install package {package}, package manager exited with code {process.ExitCode}");
                }
            }
        }
    }

    /// <summary>
    /// Run a package manager command
    /// </summary>
    /// <param name="settings">Settings of the plugin service</param>
    /// <param name="command">Command to run</param>
    /// <param name="arguments">Command-line arguments with a {package} placeholder</param>
    /// <param name="package">Name of the package</param>
    /// <param name="discardOutput">Whether the output of the command is kept out of the log</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Exit code of the command</returns>
    private static async Task<int> RunPackageCommandAsync(Settings settings, string command, string arguments, string package, bool discardOutput, CancellationToken cancellationToken)
    {
        using (await _packageLock.LockAsync(cancellationToken))
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = command,
                Arguments = arguments.Replace("{package}", package),
                RedirectStandardOutput = discardOutput,
                RedirectStandardError = discardOutput
            };
            foreach (var kv in settings.InstallPackageEnvironment)
            {
                startInfo.EnvironmentVariables.Add(kv.Key, kv.Value);
            }

            using Process process = Process.Start(startInfo)!;
            if (discardOutput)
            {
                await Task.WhenAll(process.StandardOutput.ReadToEndAsync(cancellationToken), process.StandardError.ReadToEndAsync(cancellationToken));
            }
            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode;
        }
    }

    /// <summary>
    /// Remove packages that a plugin brought along
    /// </summary>
    /// <param name="settings">Settings of the plugin service</param>
    /// <param name="packages">Packages that were not present before the plugin was installed</param>
    /// <param name="logger">Logger of the plugin</param>
    /// <returns>Asynchronous task</returns>
    internal static async Task UninstallPackagesAsync(Settings settings, List<string> packages, ILogger logger)
    {
        foreach (string package in packages)
        {
            logger.LogInformation("Removing package {Package}", package);
            if (await RunPackageCommandAsync(settings, settings.UninstallPackageCommand, settings.UninstallPackageArguments, package, false, CancellationToken.None) != 0)
            {
                logger.LogWarning("Failed to remove package {Package}", package);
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
    /// <param name="settings">Settings of the plugin service</param>
    /// <param name="pluginId">Identifier of the plugin asking</param>
    /// <param name="unit">Name of the unit</param>
    /// <returns>True if another plugin relies on the unit being masked</returns>
    internal static bool IsUnitMaskedByOtherPlugin(Settings settings, string pluginId, string unit)
    {
        return Directory.Exists(settings.MaskedUnitsDirectory) && Directory.EnumerateFiles(settings.MaskedUnitsDirectory, "*.masked").Any(file => Path.GetFileNameWithoutExtension(file) != pluginId && File.ReadLines(file).Contains(unit));
    }

    /// <summary>
    /// Install a Python package
    /// </summary>
    /// <param name="plugin">Plugin identifier</param>
    private async Task InstallPythonPackages(string plugin, CancellationToken cancellationToken)
    {
        if (Environment.IsPrivilegedProcess)
        {
            throw new ArgumentException("Cannot install Python packages as root");
        }

        using (await _packageLock.LockAsync(cancellationToken))
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = _settings.InstallPythonPackageCommand,
                Arguments = _settings.InstallPythonPackageArguments
                    .Replace("{manifestFile}", Path.Combine(settings.Value.PluginDirectory, plugin + ".json"))
                    .Replace("{pluginPath}", Path.Combine(settings.Value.PluginDirectory, plugin))
            };
            foreach (var kv in _settings.InstallPackageEnvironment)
            {
                startInfo.EnvironmentVariables.Add(kv.Key, kv.Value);
            }

            using Process? process = Process.Start(startInfo);
            if (process is not null)
            {
                try
                {
                    await process.WaitForExitAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (!process.HasExited)
                {
                    try
                    {
                        // The installer only cleans up after itself and marks the venv as incomplete if it gets SIGTERM
                        process.Terminate();

                        // Do not link this CTS to the main CTS because we are shutting down at this point
                        using CancellationTokenSource timeoutCts = new(_settings.StopTimeout);
                        await process.WaitForExitAsync(timeoutCts.Token);
                    }
                    catch (Exception e) when (e is OperationCanceledException or IOException)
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
