using DevTunnelSvc.Apps;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal sealed record TunnelListing(IReadOnlyList<TunnelSummary> Tunnels, string? Error = null)
{
    internal string Format()
    {
        var table = TunnelSummary.FormatTable(Tunnels);
        if (Error is null) return table;
        throw new InvalidOperationException(Tunnels.Count == 0 ? Error : $"{table}{Environment.NewLine}{Error}");
    }
}

internal sealed class TunnelProviders(ICloudTunnelProvider cloud, Func<bool> signedIn, SshServers servers,
    Func<SshServer, ITunnelProvider> ssh, RelayServers? relays = null, AppAccess? appAccess = null, AppElevation? elevation = null)
{
    internal SshServers Servers => servers;
    internal RelayServers Relays => relays ?? throw new InvalidOperationException("Relay support is not configured.");
    internal bool HasRelays => relays?.All.Count > 0;
    internal ICloudTunnelProvider Cloud => signedIn() ? cloud :
        throw new InvalidOperationException("Not signed in or saved sign-in expired. Run 'login' first.");

    internal ITunnelProvider For(TunnelKey key)
    {
        if (key.IsRelay) return Relays.Get(key.Server);
        return key.Server is null ? Cloud : ssh(servers.Get(key.Server));
    }

    internal async Task<ILiveTunnel> OpenAsync(Mapping map, Action<string> writeEvent, CancellationToken ct)
    {
        var provider = For(map.Tunnel);
        if (!map.HostsApp) return await provider.OpenAsync(map, ct);
        var endpoint = map.ApprovalId.HasValue
            ? await (elevation ?? throw new ApprovalRequiredException()).AttachAsync(map, ct)
            : new AppEndpoint(map.App!, appAccess ?? throw new InvalidOperationException("App hosting is not configured."));
        return await AppTunnel.OpenAsync(map.PortOnly(), provider, endpoint, writeEvent, ct);
    }

    internal void RequireElevation(TunnelKey key)
    {
        if (elevation is null) throw new InvalidOperationException("Elevation requires the signed-in Windows per-user service.");
        _ = For(key);
    }

    internal Task RevokeAsync(Mapping map, CancellationToken ct) => map.ApprovalId.HasValue && elevation is not null
        ? elevation.RevokeAsync(map, ct) : Task.CompletedTask;

    // The original --server catalog requests carry an alias, not a provider. Mapping IDs also specify the provider.
    internal ITunnelProvider Named(string? alias)
    {
        var name = TunnelKey.RequireName(alias);
        return relays?.Find(name) ?? ssh(servers.Get(name));
    }

    internal string Register(SshRegistration? registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (relays?.Find(registration.Name) is not null) throw new ArgumentException("This relay name already exists.");
        return servers.Add(new(registration.Name, registration.Destination, registration.Port, registration.Key, Guid.NewGuid()));
    }

    internal string RegisterRelay(string? alias, string? origin)
    {
        var name = TunnelKey.RequireName(alias);
        if (servers.All.Any(s => s.Name == name)) throw new ArgumentException("This SSH server name already exists.");
        return Relays.Add(name, origin);
    }

    internal string Registered()
    {
        if (!HasRelays) return servers.List();
        var lines = Relays.All.Select(r => $"{r.Server.Name}  {r.Server.Origin}  {(r.Login.SignedIn ? "signed in" : "signed out")}");
        return string.Join(Environment.NewLine, servers.All.Count == 0 ? lines : lines.Prepend(servers.List()));
    }

    internal Task<string> RemoveAsync(string name, CancellationToken ct) => relays?.Find(name) is { } provider
        ? relays.RemoveAsync(provider, ct) : Task.FromResult(servers.Remove(name));

    internal Task RevokeApprovalsAsync() => elevation?.LogoutAsync() ?? Task.CompletedTask;

    internal Task LogoutAsync() => HasRelays
        ? Task.WhenAll(Relays.All.Select(p => p.Login.ReplaceAsync(null, CancellationToken.None))) : Task.CompletedTask;

    internal async Task<TunnelListing> ListAsync(CancellationToken ct)
    {
        var registered = servers.All;
        if (registered.Count == 0 && !HasRelays) return new(await Cloud.ListAsync(ct));
        var lists = registered.Select(s => ReadAsync(s.Name, ssh(s), ct)).ToList();
        if (HasRelays) lists.AddRange(Relays.All.Select(r => ReadAsync(r.Server.Name, r, ct)));
        if (signedIn()) lists.Add(ReadAsync("Microsoft Dev Tunnels", cloud, ct));
        var results = await Task.WhenAll(lists);
        var errors = results.Select(r => r.Error).OfType<string>().ToArray();
        return new([.. results.SelectMany(r => r.Tunnels)], errors.Length == 0 ? null : string.Join(Environment.NewLine, errors));
    }

    private static async Task<TunnelListing> ReadAsync(string name, ITunnelProvider provider, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try { return new(await provider.ListAsync(deadline.Token)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new([], $"Tunnel list timed out on {name}."); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new([], $"Could not list tunnels on {name}: {ControlServer.ErrorMessage(ex)}");
        }
    }
}
