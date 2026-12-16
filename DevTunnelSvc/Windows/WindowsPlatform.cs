using System.Diagnostics;
using System.Security.Cryptography;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Updates;
using Microsoft.Win32;

namespace DevTunnelSvc.Platform;

internal sealed class WindowsPlatform(Func<WindowsServiceRegistration?> registration, Func<CancellationToken, Task> launchInteractive,
    Func<Mapping[]> readUserMappings) : IHostPlatform
{
    internal Func<UpdateOptions, CancellationToken, Task<string>>? ManagedUpdate { get; init; }
    public AppElevation? AppElevation { get; init; }
    public ControlPipe Endpoint => registration()?.Instance?.Pipe ?? new ControlPipe(Control.PipeName);

    public Task<string> SendAsync(Request request, CancellationToken ct) =>
        registration()?.Instance is { } managed ? SendManagedAsync(request, managed.Pipe, ct) : Control.SendAsync(request, Control.PipeName, ct);

    internal async Task<string> SendManagedAsync(Request request, ControlPipe pipe, CancellationToken ct)
    {
        if (request.Command == "login") request = await PrepareLoginAsync(request, pipe, ct);
        // The service account cannot revoke approvals held in the caller's Windows sign-in.
        if (request.Command == "logout" && AppElevation is not null) await AppElevation.LogoutAsync();
        return await Control.SendAsync(request, pipe, ct);
    }

    private async Task<Request> PrepareLoginAsync(Request login, ControlPipe pipe, CancellationToken ct) =>
        (await Control.SendAsync(new("mapping-import-status"), pipe, ct)) switch
        {
            "pending" => login with { Command = "login-with-mappings", Import = [.. readUserMappings().Where(m => !m.HostsApp).Select(SavedMapping.From)] },
            "complete" => login,
            _ => throw new InvalidDataException("Invalid mapping enrollment status.")
        };

    public Func<UpdateOptions, CancellationToken, Task<string>>? NativeUpdate => registration()?.Instance is null ? null :
        ManagedUpdate ?? throw new InvalidOperationException("The managed updater is not configured.");

    public CredentialProtection Credentials => UserProtection;
    internal static CredentialProtection UserProtection { get; } = new("github.dpapi",
        bytes => ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser),
        bytes => ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser));

    public LoginDesktop Desktop { get; } = new(page => new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true },
        () => (ProcessStartInfo[])[new(Path.Combine(Environment.SystemDirectory, "clip.exe"))]);

    public bool IsPublished(string executable)
    {
        registration()?.RequireWorker(UpdateWorker.OriginalImage(executable) ?? executable);
        return WindowsBundle.IsPublished(executable);
    }

    public bool ProbeBeforeLaunch => registration() is null;
    public Task LaunchServiceAsync(CancellationToken ct) => registration() is { } scm ? scm.ChangeAsync(true, ct) : launchInteractive(ct);

    public async Task<string> StopAsync(Func<CancellationToken, Task<string>> stopForeground, CancellationToken ct)
    {
        if (registration() is not { } scm) return await stopForeground(ct);
        await scm.ChangeAsync(false, ct);
        return "Windows Service stopped.";
    }

    public void RequireForegroundAllowed()
    {
        if (registration() is not null)
            throw new InvalidOperationException("Windows Service mode is installed. Use 'start' for the service or 'tray' for the desktop client.");
    }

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
        var scm = registration();
        if (!refreshOnly) scm?.RequireWorker(executable);
        InstallForUser(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify),
            () => RegisterRunKey(executable, refreshOnly, scm), ct);
        return scm is null && AppElevation is not null ? AppElevation.NotifyVersionAsync(CliApplication.Version, ct) : Task.CompletedTask;
    }

    internal static void InstallForUser(string documents, Action registerStartup, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        registerStartup();
        PowerShellCompletion.Install(documents);
    }

    private static void RegisterRunKey(string executable, bool refreshOnly, WindowsServiceRegistration? registration)
    {
        if (registration is not null && !string.Equals(registration.Worker, executable, StringComparison.OrdinalIgnoreCase)) return;
        WriteRunKey(executable, refreshOnly, registration is not null);
    }

    private static void WriteRunKey(string executable, bool refreshOnly, bool desktopOnly)
    {
        using var key = refreshOnly ? Registry.CurrentUser.OpenSubKey(RunKey, writable: true) : Registry.CurrentUser.CreateSubKey(RunKey);
        if (key is not null)
            RegisterStartup(executable, refreshOnly, key.GetValue(StartupValue, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string,
                (name, value) => key.SetValue(name, value), desktopOnly);
    }

    internal static void RegisterStartup(string executable, bool refreshOnly, string? existing, Action<string, string> setValue, bool desktopOnly = false)
    {
        var startup = SignInCommand(executable, desktopOnly);
        if ((!refreshOnly || startup.Owns(existing, StringComparison.OrdinalIgnoreCase)) && existing != startup.CommandLine)
            setValue(StartupValue, startup.CommandLine);
    }

    private static StartupCommand SignInCommand(string executable, bool desktopOnly) =>
        new($"\"{executable}\"", desktopOnly ? "tray" : "start");

    public ProcessStartInfo AutoUpdateProcess(string executable, string pid) =>
        new(executable, (string[])[AutoUpdates.Worker, pid]) { StartDetached = true };
}
