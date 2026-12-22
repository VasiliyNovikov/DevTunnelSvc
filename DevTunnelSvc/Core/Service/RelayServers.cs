using System.Text.Json;
using DevTunnelSvc.Auth;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal sealed record RelayRegistrations(int Version, RelayServer[] Servers);

internal class RelayServers : IAsyncDisposable
{
    internal const string InitialAlias = "default";
    internal const string NoneRegistered = "No relays registered. Run 'server add https://HOST' first.";
    private const int MaxServers = 32, MaxSize = 64 * 1024;
    private readonly string path;
    private readonly CredentialFile legacyGrant;
    private readonly Func<RelayServer, RelayTunnelProvider> create;
    private volatile RelayTunnelProvider[] entries;
    internal IReadOnlyList<RelayTunnelProvider> All => entries;
    internal bool SignedIn => entries.Any(r => r.Login.SignedIn);

    internal RelayServers(string directory, CredentialProtection protection, HttpClient github, HttpClient http,
        TimeProvider clock, Action<string> writeEvent)
    {
        StateFile.EnsureDirectory(directory);
        path = Path.Combine(directory, "relays.json");
        legacyGrant = new(directory, protection);
        create = server =>
        {
            var credential = new SessionCredential(server.Credentials(directory, protection),
                (token, ct) => GitHubOAuth.RefreshAsync(github, token, ct), clock);
            return new(new(server, new(server, credential, http, clock, writeEvent), http, writeEvent));
        };
        entries = [.. Load().Select(create)];
    }

    internal RelayTunnelProvider? Find(string name) => Array.Find(entries, r => r.Server.Name == name);

    internal RelayTunnelProvider Get(string? alias) => alias is null
        ? entries.FirstOrDefault() ?? throw new InvalidOperationException(NoneRegistered)
        : Find(TunnelKey.RequireName(alias)) ?? throw new ArgumentException("Unknown HTTPS relay. Use 'server list'.");

    // The first registration is the default, including in existing v1 files. Never rename a
    // registration: credentials, mappings and elevated approvals are bound to its original alias.
    internal string SetDefault(string alias)
    {
        var selected = Get(alias);
        if (selected != entries[0])
        {
            RelayTunnelProvider[] ordered = [selected, .. entries.Where(r => r != selected)];
            Save(ordered.Select(r => r.Server));
            entries = ordered;
        }
        return $"Default relay: {selected.Server.Name}.";
    }

    internal virtual OpenTunnel Resolve(TunnelKey tunnel) => Get(tunnel.Server).OpenAsync;

    internal Task CloseConnectionsAsync(IEnumerable<MappingSession> sessions) =>
        Task.WhenAll(sessions.GroupBy(s => s.Map.Tunnel).Select(CloseTunnelAsync)
            .Concat(entries.Select(r => r.Viewers.CloseAsync())));

    private async Task CloseTunnelAsync(IGrouping<TunnelKey, MappingSession> group)
    {
        try
        {
            // A service stop releases the shared lease, not a series of explicit unhosts.
            // Stop recovery first so a route cannot reclaim the lease during teardown.
            await Task.WhenAll(group.Select(s => s.StopRecoveryAsync()));
            if (Find(group.Key.Server) is { } relay) await relay.ReleaseHostAsync(group.Key);
        }
        finally { await Task.WhenAll(group.Select(s => s.DisposeAsync().AsTask())); }
    }

    internal string Registered()
    {
        var registered = entries;
        return registered.Length == 0 ? NoneRegistered : string.Join(Environment.NewLine,
            registered.Select(r => $"{r.Server.Name}  {r.Server.Origin}  {(r.Login.SignedIn ? "signed in" : "signed out")}{(r == registered[0] ? " (default)" : "")}"));
    }

    internal async Task LogoutAsync()
    {
        try { await Task.WhenAll(entries.Select(r => r.ReplaceLoginAsync(null, CancellationToken.None))); }
        finally { legacyGrant.Delete(); } // Forget an older installation's unscoped grant without ever loading it.
    }

    internal string Add(string? name, string? address)
    {
        if (name is null && entries.Length != 0)
            throw new ArgumentException("A default relay already exists. Use 'server add NAME https://HOST' to add another.");
        var server = new RelayServer(TunnelKey.RequireName(name ?? InitialAlias), RelayServer.RequireOrigin(address), Guid.NewGuid());
        if (Find(server.Name) is not null) throw new ArgumentException("This relay name already exists.");
        if (entries.Length >= MaxServers) throw new InvalidOperationException("Relay registration limit reached.");
        Save(entries.Select(e => e.Server).Append(server));
        entries = [.. entries, create(server)];
        return $"Registered {server.Origin} as {server.Name}.";
    }

    internal async Task<string> RemoveAsync(RelayTunnelProvider provider, CancellationToken ct)
    {
        await provider.ReplaceLoginAsync(null, ct);
        var remaining = entries.Where(r => r != provider).ToArray();
        Save(remaining.Select(p => p.Server));
        entries = remaining;
        await provider.DisposeAsync();
        return $"Removed local relay registration {provider.Server.Name}.";
    }

    private RelayServer[] Load()
    {
        try
        {
            var saved = StateFile.ReadPrivateJson(path, MappingJson.Default.RelayRegistrations, MaxSize,
                "Relay registrations must have mode 0600.", "Relay registrations exceed the storage limit.");
            if (saved is not { Version: 1, Servers.Length: <= MaxServers }) throw new InvalidDataException("Invalid relay registrations.");
            foreach (var entry in saved.Servers) (entry ?? throw new InvalidDataException("Missing relay registration.")).Validate();
            if (saved.Servers.DistinctBy(r => r.Name).Count() != saved.Servers.Length) throw new InvalidDataException("Duplicate relay alias.");
            return saved.Servers;
        }
        catch (FileNotFoundException) { return []; }
    }

    private void Save(IEnumerable<RelayServer> servers)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new RelayRegistrations(1, [.. servers]), MappingJson.Default.RelayRegistrations);
        if (data.Length > MaxSize) throw new InvalidDataException("Relay registrations exceed the storage limit.");
        StateFile.RejectLink(path);
        StateFile.WriteAtomically(path, data);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var entry in entries) await entry.DisposeAsync();
    }
}
