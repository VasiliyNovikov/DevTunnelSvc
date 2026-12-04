using System.Diagnostics;
using System.Security.Cryptography;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Updates;
using Microsoft.Win32;

namespace DevTunnelSvc.Platform;

internal sealed class WindowsPlatform : IHostPlatform
{
#if !WINDOWS_FIXTURE
    private static Task<int> Main(string[] args)
    {
        var app = new CliApplication(new WindowsPlatform());
        return app.RunAsync(args, (name, log, queries, stopped) => new TrayIcon(name, log, queries, stopped, app.RequireSingleFileUpdate),
            TrayUpdateUI.Command(app.GetUpdateInstallation), PowerShellCompletion.Command());
    }
#endif

    public CredentialProtection Credentials { get; } = new("github.dpapi",
        bytes => ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser),
        bytes => ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser));

    public LoginDesktop Desktop { get; } = new(page => new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true },
        () => (ProcessStartInfo[])[new(Path.Combine(Environment.SystemDirectory, "clip.exe"))]);

    public bool IsPublished(string executable) => WindowsBundle.IsPublished(executable);

    public bool ProbeBeforeLaunch => true;
    public Task LaunchServiceAsync(CancellationToken ct) =>
        LaunchAsync(ServiceLifetime.ApplicationExecutable(), info => Process.Start(info)!.Dispose());

    internal static Task LaunchAsync(string executable, Action<ProcessStartInfo> start)
    {
        // A separate hidden console prevents the service from retaining the updater's redirected handles.
        start(new ProcessStartInfo(executable, (string[])["run"]) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
        return Task.CompletedTask;
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValue = "DevTunnelSvc";

    public Task InstallAsync(string executable, bool refreshOnly, CancellationToken ct)
    {
        InstallForUser(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify),
            () => RegisterRunKey(executable, refreshOnly), ct);
        return Task.CompletedTask;
    }

    internal static void InstallForUser(string documents, Action registerStartup, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        registerStartup();
        PowerShellCompletion.Install(documents);
    }

    private static void RegisterRunKey(string executable, bool refreshOnly)
    {
        using var key = refreshOnly ? Registry.CurrentUser.OpenSubKey(RunKey, writable: true) : Registry.CurrentUser.CreateSubKey(RunKey);
        if (key is not null)
            RegisterStartup(executable, refreshOnly, key.GetValue(StartupValue, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string,
                (name, value) => key.SetValue(name, value));
    }

    internal static void RegisterStartup(string executable, bool refreshOnly, string? existing, Action<string, string> setValue)
    {
        var startup = new StartupCommand($"\"{executable}\"", "start");
        if ((!refreshOnly || startup.Owns(existing, StringComparison.OrdinalIgnoreCase)) && existing != startup.CommandLine)
            setValue(StartupValue, startup.CommandLine);
    }

    public ProcessStartInfo AutoUpdateProcess(string executable, string pid) =>
        new(executable, (string[])[AutoUpdates.Worker, pid]) { StartDetached = true };
}
