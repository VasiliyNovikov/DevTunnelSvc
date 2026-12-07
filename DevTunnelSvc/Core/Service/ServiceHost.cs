using DevTunnelSvc.Auth;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Service;

internal static class ServiceHost
{
    internal static async Task RunAsync(ControlPipe name, string directory, TextWriter log, Action<string> writeEvent,
        AutoUpdateActions backgroundUpdates, CredentialProtection protection, TrayLifetime.Factory? createTray, CancellationTokenSource lifetime, bool serveDesktop)
    {
        using var http = GitHubOAuth.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(20);
        using var credential = new SessionCredential(new CredentialFile(directory, protection), (token, ct) => GitHubOAuth.RefreshAsync(http, token, ct), TimeProvider.System);
        await using var backend = new TunnelBackend(() => credential.RequireTokenAsync(lifetime.Token), writeEvent: writeEvent);
        await using var service = new TunnelService(backend, credential, new MappingFile(directory), writeEvent);
        await using var updates = new AutoUpdates(directory, backgroundUpdates, writeEvent, lifetime.Token);
        // Close the tray and await any management query before disposing the backend or its credential.
        var queries = new TrayQueries(() => updates.Enabled, updates.Releases, service.ListTunnelsAsync);
        using var tray = new TrayLifetime(name.Name, writeEvent, queries, createTray);
        var controls = ControlServer.RunAsync(name, (r, ct) => updates.DispatchAsync(r, service.ExecuteAsync, ct), log, writeEvent, lifetime.Token);
        if (serveDesktop) await DesktopQueries.ServeAsync(name, queries, controls, log, writeEvent, lifetime);
        else await tray.WaitAsync(controls, lifetime);
    }
}
