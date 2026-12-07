using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Platform;

internal sealed class LinuxPlatform(string configDirectory, string dataDirectory, Func<ProcessStartInfo, CancellationToken, Task<int>> runSystemctl) : IHostPlatform
{
    private const string Unit = "devtunnelsvc.service";

    private static Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine("This DevTunnelSvc executable requires Linux.");
            return Task.FromResult(1);
        }
        return new CliApplication(new LinuxPlatform(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            ServiceLifetime.ExitCodeAsync)).RunAsync(args, platformCommands: ShellCompletion.Command());
    }

    public CredentialProtection Credentials { get; } = new("github.json", bytes => bytes, bytes => bytes);
    public LoginDesktop Desktop { get; } = LinuxDesktop.Create(Environment.GetEnvironmentVariable);

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Linux bundles load this assembly from memory.")]
    public bool IsPublished(string executable) => typeof(LinuxPlatform).Assembly.Location.Length == 0;

    public IDisposable RegisterShutdown(CancellationTokenSource lifetime) =>
        PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal => { signal.Cancel = true; lifetime.Cancel(); });

    public bool ProbeBeforeLaunch => false;
    public Task LaunchServiceAsync(CancellationToken ct) => SystemctlAsync(["start", Unit], ct);

    public async Task InstallAsync(string executable, bool refreshOnly, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(configDirectory) || !Path.IsPathFullyQualified(dataDirectory))
            throw new InvalidOperationException("Installation requires absolute per-user config and data directories.");
        await RegisterUnitAsync(executable, refreshOnly, ct);
        ct.ThrowIfCancellationRequested();
        ShellCompletion.Install(configDirectory, dataDirectory);
    }

    private async Task RegisterUnitAsync(string executable, bool refreshOnly, CancellationToken ct)
    {
        var directory = Path.Combine(configDirectory, "systemd", "user");
        var unit = Path.Combine(directory, Unit);
        if (refreshOnly)
        {
            if (!await RefreshUnitAsync(unit, UnitCommand(executable), ct)) return;
        }
        else
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(unit, UnitFile(executable), ct);
        }
        await SystemctlAsync(["daemon-reload"], ct);
        if (!refreshOnly) await SystemctlAsync(["enable", Unit], ct);
    }

    private static async Task<bool> RefreshUnitAsync(string path, StartupCommand startup, CancellationToken ct)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget is not null) return false;
        var lines = await File.ReadAllLinesAsync(path, ct);
        const string directive = "ExecStart=";
        var index = Array.FindIndex(lines, line => line.StartsWith(directive, StringComparison.Ordinal) &&
            startup.Owns(line[directive.Length..], StringComparison.Ordinal));
        if (index < 0) return false;
        var current = directive + startup.CommandLine;
        if (lines[index] != current)
        {
            lines[index] = current;
            await ReplaceUnitAsync(path, lines, ct);
        }
        return true;
    }

    private static async Task ReplaceUnitAsync(string path, string[] lines, CancellationToken ct)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.Copy(path, temp); // Preserve the unit's permissions and never partially rewrite the live unit.
        try
        {
            await File.WriteAllLinesAsync(temp, lines, ct);
            File.Replace(temp, path, destinationBackupFileName: null);
        }
        finally { File.Delete(temp); }
    }

    internal static string UnitFile(string path) =>
        $"[Unit]\nDescription=DevTunnelSvc\n\n[Service]\nExecStart={UnitCommand(path).CommandLine}\nRestart=on-failure\n\n[Install]\nWantedBy=default.target\n";

    private static StartupCommand UnitCommand(string path)
    {
        if (path.Any(char.IsControl))
            throw new ArgumentException("Control characters are not supported in the executable path.");
        var escaped = path.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("%", "%%", StringComparison.Ordinal).Replace("$", "$$", StringComparison.Ordinal);
        return new($"\"{escaped}\"", "run");
    }

    private async Task SystemctlAsync(string[] args, CancellationToken ct)
    {
        var code = await runSystemctl(new ProcessStartInfo("systemctl", args.Prepend("--user")), ct);
        if (code != 0) throw new InvalidOperationException($"systemctl --user {args[0]} failed ({code}).");
    }

    public ProcessStartInfo AutoUpdateProcess(string executable, string pid) => AutoUpdateProcess(executable, pid, Path.GetTempPath());

    public Task LaunchAutoUpdateAsync(string executable, int pid, CancellationToken ct) =>
        AutoUpdateLauncher.LaunchAsync(AutoUpdateProcess(executable, pid.ToString(CultureInfo.InvariantCulture)), ct);

    // A child in the service's cgroup would be killed during shutdown. The new unit gets the manager's
    // environment, so pass the same roots for installation, the service lease and the control pipe.
    internal ProcessStartInfo AutoUpdateProcess(string executable, string pid, string temp) =>
        new("systemd-run", (string[])["--user", "--quiet", "--collect", "--unit=devtunnelsvc-auto-update",
            $"--setenv=XDG_CONFIG_HOME={configDirectory}", $"--setenv=XDG_DATA_HOME={dataDirectory}", $"--setenv=TMPDIR={temp}",
            "--", executable, AutoUpdates.Worker, pid]);
}
