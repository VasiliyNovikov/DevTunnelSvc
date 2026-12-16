using DevTunnelSvc.Apps;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Platform;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Service;

internal static class ServiceHost
{
    internal static async Task RunAsync(ControlPipe name, string directory, SshKeyHome home, TextWriter log, Action<string> writeEvent,
        AutoUpdateActions backgroundUpdates, CredentialProtection protection, TrayLifetime.Factory? createTray, CancellationTokenSource lifetime, bool serveDesktop,
        AppElevation? elevation)
    {
        using var http = GitHubOAuth.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(20);
        using var credential = CreateCredential(directory, protection, http);
        await using var backend = new TunnelBackend(() => credential.RequireTokenAsync(lifetime.Token), writeEvent: writeEvent);
        using var transport = RelayTransport.CreateClient();
        await using var relays = new RelayServers(directory, protection, http, transport, TimeProvider.System, writeEvent);
        var providers = CreateProviders(backend, credential, directory, home, relays, protection, elevation);
        await using var service = new TunnelService(providers, credential, new MappingFile(directory), writeEvent);
        await using var updates = new AutoUpdates(directory, backgroundUpdates, writeEvent, lifetime.Token);
        // Close the tray and await any management query before disposing the backend or its credential.
        var queries = new TrayQueries(() => updates.Enabled, updates.Releases, providers.ListAsync);
        using var tray = new TrayLifetime(name.Name, writeEvent, queries, createTray);
        var controls = ControlServer.RunAsync(name, (r, ct) => updates.DispatchAsync(r, service.ExecuteAsync, ct), log, writeEvent, lifetime.Token);
        if (serveDesktop) await DesktopQueries.ServeAsync(name, queries, controls, log, writeEvent, lifetime);
        else await tray.WaitAsync(controls, lifetime);
    }

    private static SessionCredential CreateCredential(string directory, CredentialProtection protection, HttpClient http) =>
        new(new CredentialFile(directory, protection), (token, ct) => GitHubOAuth.RefreshAsync(http, token, ct), TimeProvider.System);

    private static TunnelProviders CreateProviders(ICloudTunnelProvider cloud, SessionCredential credential, string directory,
        SshKeyHome home, RelayServers relays, CredentialProtection protection, AppElevation? elevation) =>
        new(cloud, () => credential.IsSignedIn, new(directory, home.ServiceOwned), server => new SshTunnelProvider(server, home), relays,
            new(directory, home, protection), home.ServiceOwned ? null : elevation);
}
