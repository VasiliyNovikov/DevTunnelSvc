using DevTunnelSvc.Apps;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Platform;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Service;

internal static class ServiceHost
{
    internal static async Task RunAsync(ControlPipe name, string directory, SshKeyHome home, TextWriter log, Action<string> writeEvent,
        AutoUpdateActions backgroundUpdates, CredentialProtection protection, HttpClient transport, TrayLifetime.Factory? createTray,
        CancellationTokenSource lifetime, bool serveDesktop, AppElevation? elevation, Func<string, SshPrograms>? createSshServer)
    {
        using var http = GitHubOAuth.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(20);
        await using var relays = new RelayServers(directory, protection, http, transport, TimeProvider.System, writeEvent);
        await using var service = new TunnelService(relays, new MappingFile(directory), writeEvent,
            new AppAccess(directory, home, protection, createSshServer), home.ServiceOwned ? null : elevation);
        await using var updates = new AutoUpdates(directory, backgroundUpdates, writeEvent, lifetime.Token);
        // Await any tray catalog query before disposing the relay registrations.
        var queries = new TrayQueries(() => updates.Enabled, updates.Releases, ct => TunnelListing.ReadAsync(relays.All, ct));
        using var tray = new TrayLifetime(name.Name, writeEvent, queries, createTray);
        var controls = ControlServer.RunAsync(name, (r, ct) => updates.DispatchAsync(r, service.ExecuteAsync, ct), log, writeEvent, lifetime.Token);
        if (serveDesktop) await DesktopQueries.ServeAsync(name, queries, controls, log, writeEvent, lifetime);
        else await tray.WaitAsync(controls, lifetime);
    }
}
