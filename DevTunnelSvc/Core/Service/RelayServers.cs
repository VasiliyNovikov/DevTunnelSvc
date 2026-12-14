using System.Text.Json;
using DevTunnelSvc.Auth;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal sealed record RelayRegistrations(int Version, RelayServer[] Servers);

internal sealed class RelayServers : IAsyncDisposable
{
    private const int MaxServers = 32, MaxSize = 64 * 1024;
    private readonly string path;
    private readonly Func<RelayServer, RelayTunnelProvider> create;
    private volatile RelayTunnelProvider[] entries;
    internal IReadOnlyList<RelayTunnelProvider> All => entries;

    internal RelayServers(string directory, CredentialProtection protection, HttpClient github, HttpClient http,
        TimeProvider clock, Action<string> writeEvent)
    {
        StateFile.EnsureDirectory(directory);
        path = Path.Combine(directory, "relays.json");
        create = server =>
        {
            var credential = new SessionCredential(server.Credentials(directory, protection),
                (token, ct) => GitHubOAuth.RefreshAsync(github, token, ct, relay: true), clock);
            return new(new(server, new(server, credential, http, clock, writeEvent), http, writeEvent));
        };
        entries = [.. Load().Select(create)];
    }

    internal RelayTunnelProvider? Find(string name) => Array.Find(entries, r => r.Server.Name == name);

    internal RelayTunnelProvider Get(string? alias) => Find(TunnelKey.RequireName(alias)) ??
        throw new ArgumentException("Unknown HTTPS relay. Use 'server list'.");

    internal string Add(string name, string? address)
    {
        var server = new RelayServer(TunnelKey.RequireName(name), RelayServer.RequireOrigin(address), Guid.NewGuid());
        if (Find(name) is not null) throw new ArgumentException("This relay name already exists.");
        if (entries.Length >= MaxServers) throw new InvalidOperationException("Relay registration limit reached.");
        Save(entries.Select(e => e.Server).Append(server));
        entries = [.. entries, create(server)];
        return $"Registered {server.Origin} as {name}. Run 'login --server {name}' to sign in.";
    }

    internal async Task<string> RemoveAsync(RelayTunnelProvider provider, CancellationToken ct)
    {
        await provider.Login.ReplaceAsync(null, ct);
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
