using System.Diagnostics;
using System.Reflection;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;
using Microsoft.Win32.SafeHandles;

namespace DevTunnelSvc.Platform;

internal static class ServiceLifetime
{
    internal static SshHostIdentity UserHome => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { } home && Path.IsPathFullyQualified(home)
        ? new(home) : throw new InvalidOperationException("A per-user home directory is required.");

    internal static async Task RunAsync(TextWriter log, ControlPipe name, string stateDirectory, SshHostIdentity home, AutoUpdateActions backgroundUpdates,
        CredentialProtection credentials, Func<HttpClient> createRelayTransport, CancellationToken ct, TrayLifetime.Factory? createTray = null,
        Func<CancellationTokenSource, IDisposable?>? registerShutdown = null, bool serveDesktop = false, AppElevation? elevation = null)
    {
        var events = new AppLog(stateDirectory, "service", log.WriteLine);
        events.Write($"Starting DevTunnelSvc {CliApplication.Version}.");
        try
        {
            using var instance = InstanceLease.Acquire(stateDirectory);
            // Manual replacements and previous SCM workers can skip the installed update callback.
            UpdateMigrations.Run(stateDirectory, events.Write, home.ServiceOwned ? MigrationTarget.ManagedService : MigrationTarget.User);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var term = registerShutdown?.Invoke(lifetime);
            using var transport = createRelayTransport();
            await ServiceHost.RunAsync(name, stateDirectory, home, log, events.Write, backgroundUpdates, credentials, transport,
                createTray, lifetime, serveDesktop, elevation);
        }
        catch (Exception ex) { events.Write($"Service failed: {AppLog.ErrorCode(ex)}"); throw; }
        events.Write("Service stopped.");
    }

    internal static async Task<string> StartAsync(bool checkExisting, Func<CancellationToken, Task<string>> status,
        Func<CancellationToken, Task> launch, CancellationToken ct)
    {
        if (checkExisting)
        {
            try { return await status(ct); }
            catch (IOException ex) when (ex.InnerException is TimeoutException) { /* Launch if the service is not listening. */ }
        }
        await launch(ct);
        for (var attempt = 0; ; attempt++)
        {
            try { return await status(ct); }
            catch (IOException ex) when (ex.InnerException is TimeoutException && attempt < 4)
            {
                await Task.Delay(150, ct);
            }
        }
    }

    internal static string ApplicationVersion => typeof(ServiceLifetime).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    internal static string ApplicationExecutable() => RequireExecutable(Environment.ProcessPath);

    internal static string RequireExecutable(string? executable)
    {
        var path = executable ?? throw new InvalidOperationException("Executable path unavailable.");
        if (string.Equals(Path.GetFileNameWithoutExtension(path), "dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Use the published devtunnelsvc executable for this command.");
        return path;
    }

    internal static async Task<int> ExitCodeAsync(ProcessStartInfo info, CancellationToken ct)
    {
        using var process = SafeProcessHandle.Start(info);
        return (await process.WaitForExitAsync(ct)).ExitCode;
    }
}
