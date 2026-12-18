using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.RelayClient;

// The relay accepts one host connection per tunnel. The first host mapping opens it, later ones add routes to it,
// and removing the last route closes it. A mapping added after the connection ended reconnects every route.
// Each tunnel has its own gate, so an offline tunnel never blocks another.
internal sealed class HostedTunnel(RelayTransport relay) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<int, Mapping> routes = [];
    private volatile RelayHost? host;

    internal async Task<ILiveTunnel> AddRouteAsync(Mapping map, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (host is { Disconnected: false } live)
                await live.AddRouteAsync(map.TunnelPort, map.HostTarget, ct);
            else await ReconnectAsync([.. routes.Values, map], ct);
            routes.Add(map.TunnelPort, map);
            return new Route(this, map.TunnelPort);
        }
        finally { gate.Release(); }
    }

    private async Task RestoreRoutesAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            // Another route may already have restored the shared connection while we waited.
            if (host is null or { Disconnected: true })
                await ReconnectAsync([.. routes.Values], ct);
        }
        finally { gate.Release(); }
    }

    private async Task ReconnectAsync(Mapping[] maps, CancellationToken ct)
    {
        if (host is { } ended)
        {
            await ended.DisposeAsync();
            host = null;
        }
        host = await RelayHost.ConnectAsync(relay, maps, ct);
    }

    internal async Task ReleaseAsync(int? tunnelPort = null)
    {
        await gate.WaitAsync();
        try
        {
            if (tunnelPort.HasValue) routes.Remove(tunnelPort.Value);
            else routes.Clear();
            if (host is not { } current) return;
            if (tunnelPort is int port && routes.Count > 0)
            {
                await current.RemoveRouteAsync(port);
                return;
            }
            host = null;
            await current.DisposeAsync();
        }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (host is { } remaining) await remaining.DisposeAsync();
        gate.Dispose();
    }

    private sealed class Route(HostedTunnel tunnel, int tunnelPort) : ILiveTunnel
    {
        public string State => tunnel.host?.State ?? "Disconnected";
        public Task ConnectionLost => tunnel.host?.ConnectionLost ?? Task.CompletedTask;
        public Task ReconnectAsync(CancellationToken ct) => tunnel.RestoreRoutesAsync(ct);
        public ValueTask DisposeAsync() => new(tunnel.ReleaseAsync(tunnelPort));
    }
}
