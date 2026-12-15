using Microsoft.Extensions.Logging;
using System.Collections.Generic;

namespace DuetPluginService;

/// <summary>
/// Settings class
/// </summary>
public sealed class Settings
{
    /// <summary>
    /// Default path to the configuration file
    /// </summary>
    public const string DefaultConfigFile = "/opt/dsf/conf/plugins.json";

    /// <summary>
    /// Minimum log level for console output
    /// </summary>
    public LogLevel LogLevel { get; set; } = LogLevel.Information;

    /// <summary>
    /// Path to the UNIX socket provided by DuetControlServer
    /// </summary>
    public string SocketPath { get; set; } = DuetAPI.Connection.Defaults.FullSocketPath;

    /// <summary>
    /// Directory holding DSF plugins
    /// </summary>
    public string PluginDirectory { get; set; } = "/opt/dsf/plugins";

    /// <summary>
    /// Disable AppArmor security policy generation (not recommended, potential security hazard)
    /// </summary>
    public bool DisableAppArmor { get; set; }

    /// <summary>
    /// Path to the utility that allows profile management
    /// </summary>
    public string AppArmorParser { get; set; } = "/usr/sbin/apparmor_parser";

    /// <summary>
    /// Directory holding AppArmor security profiles
    /// </summary>
    public string AppArmorTemplate { get; set; } = "/opt/dsf/conf/apparmor.conf";

    /// <summary>
    /// Directory holding AppArmor security profiles
    /// </summary>
    public string AppArmorProfileDirectory { get; set; } = "/etc/apparmor.d";

    /// <summary>
    /// Command to run before installing third-party packages
    /// </summary>
    public string PreinstallPackageCommand { get; set; } = "/usr/bin/apt-get";

    /// <summary>
    /// Command-line arguments to use before installing third-party packages
    /// </summary>
    public string PreinstallPackageArguments { get; set; } = "update";

    /// <summary>
    /// Command to install third-party packages
    /// </summary>
    public string InstallPackageCommand { get; set; } = "/usr/bin/apt-get";

    /// <summary>
    /// Command-line arguments to install third-party packages
    /// </summary>
    public string InstallPackageArguments { get; set; } = "install -y {package}";

    /// <summary>
    /// Command to check if a third-party package is present
    /// </summary>
    public string CheckPackageCommand { get; set; } = "/usr/bin/dpkg";

    /// <summary>
    /// Command-line arguments to check if a third-party package is present. Exit code 0 means it is
    /// </summary>
    public string CheckPackageArguments { get; set; } = "-s {package}";

    /// <summary>
    /// Command to remove third-party packages that a plugin brought along
    /// </summary>
    public string UninstallPackageCommand { get; set; } = "/usr/bin/apt-get";

    /// <summary>
    /// Command-line arguments to remove third-party packages that a plugin brought along
    /// </summary>
    public string UninstallPackageArguments { get; set; } = "purge -y {package}";

    /// <summary>
    /// Command to check if a systemd unit exists
    /// </summary>
    public string CheckUnitCommand { get; set; } = "/usr/bin/systemctl";

    /// <summary>
    /// Command-line arguments to check if a systemd unit exists. Exit code 0 means it exists
    /// </summary>
    public string CheckUnitArguments { get; set; } = "list-unit-files --no-legend {unit}";

    /// <summary>
    /// Command to mask a systemd unit
    /// </summary>
    public string MaskUnitCommand { get; set; } = "/usr/bin/systemctl";

    /// <summary>
    /// Command-line arguments to mask a systemd unit
    /// </summary>
    public string MaskUnitArguments { get; set; } = "mask {unit}";

    /// <summary>
    /// Command to unmask a systemd unit
    /// </summary>
    public string UnmaskUnitCommand { get; set; } = "/usr/bin/systemctl";

    /// <summary>
    /// Command-line arguments to unmask a systemd unit
    /// </summary>
    public string UnmaskUnitArguments { get; set; } = "unmask {unit}";

    /// <summary>
    /// Directories in which installed packages place their systemd units
    /// </summary>
    public List<string> PackageUnitDirectories { get; set; } = ["/usr/lib/systemd/system", "/lib/systemd/system"];

    /// <summary>
    /// Directory in which the root plugin service records the units it masked and the packages it installed per plugin. This must not be writable by the dsf user
    /// </summary>
    public string MaskedUnitsDirectory { get; set; } = "/var/lib/duetpluginservice";

    /// <summary>
    /// Command to install third-party Python packages
    /// </summary>
    public string InstallPythonPackageCommand { get; set; } = "/opt/dsf/bin/pipInstall2.py";

    /// <summary>
    /// Command-line arguments to install third-party Python packages
    /// </summary>
    public string InstallPythonPackageArguments { get; set; } = "-m {manifestFile} -p {pluginPath}";

    /// <summary>
    /// Environment variables for the installation command
    /// </summary>
    public Dictionary<string, string> InstallPackageEnvironment { get; set; } = new Dictionary<string, string>()
        {
            { "DEBIAN_FRONTEND", "noninteractive"  }
        };

    /// <summary>
    /// Command to install a local package
    /// </summary>
    public string InstallLocalPackageCommand { get; set; } = "/usr/bin/dpkg";

    /// <summary>
    /// Command-line arguments to install a local package
    /// </summary>
    public string InstallLocalPackageArguments { get; set; } = "--force-confold -i {file}";

    /// <summary>
    /// Command to uninstall a local package
    /// </summary>
    public string UninstallLocalPackageCommand { get; set; } = "/usr/bin/dpkg";

    /// <summary>
    /// Command-line arguments to uninstall a local package
    /// </summary>
    public string UninstallLocalPackageArguments { get; set; } = "-r {package}";

    /// <summary>
    /// Command to launch Python plugin scripts that have a virtual environment
    /// </summary>
    public string PythonLaunchCommand { get; set; } = "/bin/bash";

    /// <summary>
    /// Command-line arguments to invoke Python scripts with virtual environments
    /// </summary>
    public string PythonLaunchArguments { get; set; } = "-c \"{pluginDir}/venv/bin/python {command} {args}\"";

    /// <summary>
    /// Timeout in ms for SIGTERM requests. When it expires plugin processes are forcefully killed
    /// </summary>
    public int StopTimeout { get; set; } = 4000;
}
