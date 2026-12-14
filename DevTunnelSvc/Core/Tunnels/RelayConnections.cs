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

    internal async Task<ILiveTunnel> OpenAsync(Mapping map, Func<CancellationToken, Task<Tunnel>> getTunnel, CancellationToken cancellation)
    {
        if (map.Host)
        {
            var group = hosted.GetOrAdd(map.Tunnel, _ => new(
                async (route, ct) => await ConfigurePortAsync(await getTunnel(ct), route, ct),
                (routes, recovering, ct) => ConnectHostAsync(routes, recovering, getTunnel, ct)));
            return await group.AddRouteAsync(map, cancellation);
        }
        var client = new LiveClient(async ct =>
        {
            var tunnel = await getTunnel(ct);
            return await ConnectAsync(new MappedClient(management, trace, map), tunnel, map.Role, ct);
        });
        await client.ReconnectAsync(cancellation);
        return client;
    }

    private async Task<IHostedConnection> ConnectHostAsync(Mapping[] routes, bool recovering, Func<CancellationToken, Task<Tunnel>> getTunnel, CancellationToken ct)
    {
        var tunnel = await getTunnel(ct);
        if (recovering && tunnel.Status?.HostConnectionCount?.Current > 0)
            throw new InvalidOperationException("A host is already connected to this tunnel.");
        foreach (var route in routes)
            await ConfigurePortAsync(tunnel, route, ct);
        return await ConnectAsync(new MappedHost(management, trace, routes), tunnel, "host", ct);
    }

    private async Task ConfigurePortAsync(Tunnel tunnel, Mapping map, CancellationToken ct)
    {
        var existing = tunnel.Ports?.FirstOrDefault(p => p.PortNumber == map.TunnelPort);
        // The SDK updates non-null fields. Send only the protocol, not the port's ACLs or other settings.
        var port = new TunnelPort { PortNumber = (ushort)map.TunnelPort, Protocol = map.PortProtocol ?? TunnelProtocol.Auto };
        if (existing is null)
            await management.CreateTunnelPortAsync(tunnel, port, options: null, ct);
        else if (map.PortProtocol is not null && !string.Equals(existing.Protocol ?? TunnelProtocol.Auto, map.PortProtocol, StringComparison.OrdinalIgnoreCase))
            await management.UpdateTunnelPortAsync(tunnel, port, options: null, ct);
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

    // Subscribe before ConnectAsync: even a connection that ends just as its forwards become ready must wake its owner.
    internal static Task WhenDisconnected(TunnelRelayConnection connection)
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.ConnectionStatusChanged += (_, change) => { if (change.Status == ConnectionStatus.Disconnected) ended.TrySetResult(); };
        return ended.Task;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var tunnel in hosted.Values)
            await tunnel.DisposeAsync();
        trace.Close();
    }

    private sealed class LiveClient(Func<CancellationToken, Task<MappedClient>> connect) : ILiveTunnel
    {
        private volatile MappedClient? client;
        public string State => client switch
        {
            { ConnectionStatus: ConnectionStatus.Connected, IsListening: false } => "WaitingForPort",
            { } live => live.ConnectionStatus.ToString(),
            null => nameof(ConnectionStatus.Disconnected)
        };
        public Task ConnectionLost => client?.ConnectionLost ?? Task.CompletedTask;
        public async Task ReconnectAsync(CancellationToken ct)
        {
            await DisposeAsync(); // Release the exact listen port before its replacement binds it.
            client = await connect(ct);
        }
        public async ValueTask DisposeAsync()
        {
            if (client is { } previous) await previous.DisposeAsync();
            client = null;
        }
    }
}
