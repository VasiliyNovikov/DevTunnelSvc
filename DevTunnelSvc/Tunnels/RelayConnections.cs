using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.DevTunnels.Connections;
using Microsoft.DevTunnels.Contracts;
using Microsoft.DevTunnels.Management;

namespace DevTunnelSvc.Tunnels;

// Each client mapping opens its own relay connection; each hosted tunnel has one that all its host mappings share.
internal sealed class RelayConnections(ITunnelManagementClient management, ITunnelRelayStreamFactory? transport, Action<string>? writeEvent)
    : IAsyncDisposable
{
    private readonly TraceSource trace = new("DevTunnelSvc.Relay", SourceLevels.Off);
    private readonly ConcurrentDictionary<TunnelKey, HostedTunnel> hosted = new();

    internal async Task<ILiveTunnel> OpenAsync(Mapping map, Tunnel tunnel, CancellationToken cancellation)
    {
        if (!map.Host)
            return new LiveClient(await ConnectAsync(new MappedClient(management, trace, map), tunnel, map.Role, cancellation));
        await MappedHost.ConfigurePortAsync(management, tunnel, map, cancellation);
        return await hosted.GetOrAdd(map.Tunnel, _ => new()).AddRouteAsync(map,
            (routes, ct) => ConnectAsync(new MappedHost(management, trace, routes), tunnel, map.Role, ct), cancellation);
    }

    private async Task<T> ConnectAsync<T>(T connection, Tunnel tunnel, string role, CancellationToken cancellation) where T : TunnelRelayConnection
    {
        ObserveRelay(connection, role);
        try
        {
            if (transport is not null)
                connection.StreamFactory = transport;
            await connection.ConnectAsync(tunnel, new TunnelConnectionOptions { EnableRetry = false }, cancellation);
            if (connection is MappedClient client)
                await client.WaitForMappingAsync(cancellation);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private void ObserveRelay(TunnelRelayConnection connection, string role)
    {
        if (writeEvent is null) return;
        connection.ConnectionStatusChanged += (_, change) =>
        {
            var error = change.DisconnectException is { } ex ? $": {AppLog.ErrorCode(ex)}" : "";
            writeEvent($"{role} relay: {change.PreviousStatus} -> {change.Status}{error}.");
        };
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var tunnel in hosted.Values)
            await tunnel.DisposeAsync();
        trace.Close();
    }

    private sealed class LiveClient(MappedClient client) : ILiveTunnel
    {
        public string State => client is { ConnectionStatus: ConnectionStatus.Connected, IsListening: false }
            ? "WaitingForPort" : client.ConnectionStatus.ToString();
        public ValueTask DisposeAsync() => client.DisposeAsync();
    }
}
