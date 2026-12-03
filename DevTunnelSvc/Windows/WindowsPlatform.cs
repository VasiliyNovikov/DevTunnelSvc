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
            TrayUpdateUI.Command(app.GetUpdateInstallation));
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

    public Task InstallAsync(string executable, CancellationToken ct)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        RegisterStartup(executable, (name, value) => key.SetValue(name, value));
        return Task.CompletedTask;
    }

    internal static void RegisterStartup(string executable, Action<string, string> setValue) => setValue("DevTunnelSvc", $"\"{executable}\" start");

    public ProcessStartInfo AutoUpdateProcess(string executable, string pid) =>
        new(executable, (string[])[AutoUpdates.Worker, pid]) { StartDetached = true };
}
