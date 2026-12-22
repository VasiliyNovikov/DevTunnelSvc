using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.RelayClient;

internal sealed class RelayTunnelProvider(RelayTransport relay) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<TunnelKey, HostedTunnel> hosts = new();
    internal RelayServer Server => relay.Server;
    internal RelayLogin Login => relay.Login;
    internal RelayViewers Viewers { get; } = new(relay);

    internal async Task ReplaceLoginAsync(GitHubCredential? signIn, CancellationToken ct)
    {
        await Viewers.CancelSetupAsync();
        await Login.ReplaceAsync(signIn, ct);
        await Viewers.CloseAsync();
    }

    public async Task<string> CreateAsync(string? name, CancellationToken cancellation)
    {
        var allocation = new TunnelAllocation(name is null ? null : TunnelKey.RequireName(name));
        using var response = await relay.SendAsync(HttpMethod.Post, RelayApi.Tunnels, cancellation, allocation);
        var result = await response.Content.ReadFromJsonAsync(RelayJson.Default.RelayTunnel, cancellation);
        return TunnelKey.Relay(Server.Name, result?.Name ?? throw new InvalidDataException("Missing relay tunnel name.")).ToString();
    }

    public async Task<IReadOnlyList<TunnelSummary>> ListAsync(CancellationToken cancellation)
    {
        using var reply = await relay.SendAsync(HttpMethod.Get, RelayApi.Tunnels, cancellation);
        var rows = await reply.Content.ReadFromJsonAsync(RelayJson.Default.RelayTunnelArray, cancellation)
            ?? throw new InvalidDataException("Missing relay catalog.");
        return rows.Select(row => new TunnelSummary(TunnelKey.Relay(Server.Name, row.Name).ToString(),
            row.Hosted ? 1UL : 0UL, checked((ulong)row.Connections), row.ExpiresAt?.UtcDateTime, row.Ports,
            row.Bytes, row.PortTraffic?.ToDictionary(p => p.Port, p => p.Bytes))).ToArray();
    }

    public async Task<bool> DeleteAsync(TunnelKey key, CancellationToken cancellation)
    {
        try { await relay.ChangeAsync(HttpMethod.Delete, $"{RelayApi.Tunnels}/{key.Id}", cancellation); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return false; }
        return true;
    }

    public Task<ILiveTunnel> OpenAsync(Mapping map, CancellationToken cancellation)
    {
        if (!map.Host) return SingleMapping.OpenAsync(relay, map, cancellation);
        var host = hosts.GetOrAdd(map.Tunnel, _ => new(relay));
        return host.AddRouteAsync(map, cancellation);
    }

    internal Task ReleaseHostAsync(TunnelKey key) =>
        hosts.TryGetValue(key, out var host) ? host.ReleaseAsync() : Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await Viewers.CloseAsync();
        foreach (var host in hosts.Values) await host.DisposeAsync();
        Login.Dispose();
    }
}
