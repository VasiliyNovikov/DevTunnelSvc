using Microsoft.DevTunnels.Connections;

namespace DevTunnelSvc.Tunnels;

// The relay accepts one host connection per tunnel. The first host mapping opens it, later ones add routes to it,
// and removing the last route closes it. A mapping added after the connection ended reconnects every route.
// Each tunnel has its own gate, so an offline tunnel never blocks another.
internal sealed class HostedTunnel : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<int, Mapping> routes = [];
    private MappedHost? host;

    private string State => (host?.ConnectionStatus ?? ConnectionStatus.Disconnected).ToString();

    internal async Task<ILiveTunnel> AddRouteAsync(Mapping map,
        Func<IReadOnlyCollection<Mapping>, CancellationToken, Task<MappedHost>> connect, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            // The SDK does not reconnect a host the relay disconnected, for example after another host connected.
            if (host is { ConnectionStatus: not ConnectionStatus.Disconnected } live) await live.AddRouteAsync(map, ct);
            else await ReconnectAsync([.. routes.Values, map], connect, ct);
            routes.Add(map.TunnelPort, map);
            return new Route(this, map.TunnelPort);
        }
        finally { gate.Release(); }
    }

    // Every host in this process registers the same relay endpoint, and disposing one deletes it.
    // Dispose an ended host before its replacement registers.
    private async Task ReconnectAsync(Mapping[] maps, Func<IReadOnlyCollection<Mapping>, CancellationToken, Task<MappedHost>> connect,
        CancellationToken ct)
    {
        if (host is { } ended)
        {
            host = null;
            await ended.DisposeAsync();
        }
        host = await connect(maps, ct);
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
        public ValueTask DisposeAsync() => new(tunnel.RemoveRouteAsync(tunnelPort));
    }
}
