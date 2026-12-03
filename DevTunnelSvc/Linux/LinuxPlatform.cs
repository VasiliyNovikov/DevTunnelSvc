using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Platform;

internal sealed class LinuxPlatform(string configDirectory, Func<ProcessStartInfo, CancellationToken, Task<int>> runSystemctl) : IHostPlatform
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
            ServiceLifetime.ExitCodeAsync)).RunAsync(args);
    }

    public CredentialProtection Credentials { get; } = new("github.json", bytes => bytes, bytes => bytes);
    public LoginDesktop Desktop { get; } = LinuxDesktop.Create(Environment.GetEnvironmentVariable);

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Linux bundles load this assembly from memory.")]
    public bool IsPublished(string executable) => typeof(LinuxPlatform).Assembly.Location.Length == 0;

    public IDisposable RegisterShutdown(CancellationTokenSource lifetime) =>
        PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal => { signal.Cancel = true; lifetime.Cancel(); });

    public bool ProbeBeforeLaunch => false;
    public Task LaunchServiceAsync(CancellationToken ct) => SystemctlAsync(["start", Unit], ct);

    public async Task InstallAsync(string executable, CancellationToken ct)
    {
        var directory = Directory.CreateDirectory(Path.Combine(configDirectory, "systemd", "user"));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, Unit), UnitFile(executable), ct);
        await SystemctlAsync(["daemon-reload"], ct);
        await SystemctlAsync(["enable", Unit], ct);
    }

    internal static string UnitFile(string path)
    {
        if (path.Any(char.IsControl))
            throw new ArgumentException("Control characters are not supported in the executable path.");
        var escaped = path.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("%", "%%", StringComparison.Ordinal).Replace("$", "$$", StringComparison.Ordinal);
        return $"[Unit]\nDescription=DevTunnelSvc\n\n[Service]\nExecStart=\"{escaped}\" run\nRestart=on-failure\n\n[Install]\nWantedBy=default.target\n";
    }

    private async Task SystemctlAsync(string[] args, CancellationToken ct)
    {
        var code = await runSystemctl(new ProcessStartInfo("systemctl", args.Prepend("--user")), ct);
        if (code != 0) throw new InvalidOperationException($"systemctl --user {args[0]} failed ({code}).");
    }

    public ProcessStartInfo AutoUpdateProcess(string executable, string pid) => AutoUpdateProcess(executable, pid,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), Path.GetTempPath());

    // A child in the service's cgroup would be killed during shutdown. The new unit gets the manager's
    // environment, so pass the service's data and temporary roots to find the same lease and control pipe.
    internal static ProcessStartInfo AutoUpdateProcess(string executable, string pid, string dataHome, string temp) =>
        new("systemd-run", (string[])["--user", "--quiet", "--collect", "--unit=devtunnelsvc-auto-update",
            $"--setenv=XDG_DATA_HOME={dataHome}", $"--setenv=TMPDIR={temp}", "--", executable, AutoUpdates.Worker, pid]);
}
