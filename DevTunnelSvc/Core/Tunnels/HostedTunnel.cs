using Microsoft.DevTunnels.Connections;

namespace DevTunnelSvc.Tunnels;

// The relay accepts one host connection per tunnel. The first host mapping opens it, later ones add routes to it,
// and removing the last route closes it. A mapping added after the connection ended reconnects every route.
// Each tunnel has its own gate, so an offline tunnel never blocks another.
internal sealed class HostedTunnel(Func<Mapping, CancellationToken, Task> configure, Func<Mapping[], bool, CancellationToken, Task<MappedHost>> connect)
    : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<int, Mapping> routes = [];
    private volatile MappedHost? host;

    private string State => (host?.ConnectionStatus ?? ConnectionStatus.Disconnected).ToString();

    internal async Task<ILiveTunnel> AddRouteAsync(Mapping map, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            // The SDK does not reconnect a host the relay disconnected, for example after another host connected.
            if (host is { ConnectionStatus: not ConnectionStatus.Disconnected } live)
            {
                await configure(map, ct);
                await live.AddRouteAsync(map, ct);
            }
            else await ReconnectAsync([.. routes.Values, map], recovering: false, ct);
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
            if (host is null or { ConnectionStatus: ConnectionStatus.Disconnected })
                await ReconnectAsync([.. routes.Values], recovering: true, ct);
        }
        finally { gate.Release(); }
    }

    // Every host in this process registers the same relay endpoint, and disposing one deletes it.
    private async Task ReconnectAsync(Mapping[] maps, bool recovering, CancellationToken ct)
    {
        if (host is { } ended)
        {
            await ended.DisposeAsync();
            host = null;
        }
        host = await connect(maps, recovering, ct);
    }

    private async Task RemoveRouteAsync(int tunnelPort)
    {
        await gate.WaitAsync();
        try
        {
            routes.Remove(tunnelPort);
            if (host is not { } current) return;
            if (routes.Count > 0)
            {
                await current.RemoveRouteAsync(tunnelPort);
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
        public string State => tunnel.State;
        public Task ConnectionLost => tunnel.host?.ConnectionLost ?? Task.CompletedTask;
        public Task ReconnectAsync(CancellationToken ct) => tunnel.RestoreRoutesAsync(ct);
        public ValueTask DisposeAsync() => new(tunnel.RemoveRouteAsync(tunnelPort));
    }
}
