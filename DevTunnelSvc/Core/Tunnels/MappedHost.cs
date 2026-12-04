using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.DevTunnels.Connections;
using Microsoft.DevTunnels.Contracts;
using Microsoft.DevTunnels.Management;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Tcp;
using Microsoft.DevTunnels.Ssh.Tcp.Events;

namespace DevTunnelSvc.Tunnels;

// The relay accepts one host connection per tunnel, so each host mapping of a tunnel is a route on that connection.
internal sealed class MappedHost : TunnelRelayTunnelHost
{
    private readonly Lock gate = new();
    // Serializes v2 forwards, so a reconnect and an added route never forward the same tunnel port twice.
    private readonly SemaphoreSlim forwardLock = new(1, 1);
    private readonly Dictionary<int, Route> routes = [];

    public MappedHost(ITunnelManagementClient management, TraceSource trace, IEnumerable<Mapping> maps) : base(management, trace)
    {
        ConnectionLost = RelayConnections.WhenDisconnected(this);
        foreach (var map in maps) routes.Add(map.TunnelPort, new(map.LocalPort, DisposeToken));
        ForwardedPortConnecting += BridgeClientChannel;
    }

    internal Task ConnectionLost { get; }

    // The relay picks the protocol and gates v2 hosting (microsoft/dev-tunnels#656). Its default v1 gives each client
    // a separate SSH session, to which the SDK forwards every port listed on the tunnel.
    private bool PerClient => ConnectionProtocol == WebSocketSubProtocol;

    internal static async Task ConfigurePortAsync(ITunnelManagementClient management, Tunnel tunnel, Mapping map, CancellationToken ct)
    {
        var existing = tunnel.Ports?.FirstOrDefault(p => p.PortNumber == map.TunnelPort);
        // The SDK updates non-null fields. Send only the protocol, not the port's ACLs or other settings.
        var port = new TunnelPort { PortNumber = (ushort)map.TunnelPort, Protocol = map.PortProtocol ?? TunnelProtocol.Auto };
        if (existing is null)
            await management.CreateTunnelPortAsync(tunnel, port, options: null, ct);
        else if (map.PortProtocol is not null && !string.Equals(existing.Protocol ?? TunnelProtocol.Auto, map.PortProtocol, StringComparison.OrdinalIgnoreCase))
            await management.UpdateTunnelPortAsync(tunnel, port, options: null, ct);
    }

    protected override void SubscribeSessionEvents(SshClientSession session)
    {
        base.SubscribeSessionEvents(session);
        // A v1 relay session has no port forwarding of its own; the SDK restricts each client session it carries.
        session.GetService<PortForwardingService>()?.AcceptRemoteConnectionsForNonForwardedPorts = false;
    }

    protected override async Task ConfigureSessionAsync(Stream stream, bool isReconnect, TunnelConnectionOptions? options, CancellationToken cancellation)
    {
        // The SDK forwards every listed port to localhost at the *same* port. With v1, list only the routed tunnel ports
        // and connect their client channels in BridgeClientChannel. With v2, list nothing and register each route's
        // explicitly authorized destination.
        ForwardConnectionsToLocalPorts = !PerClient;
        ListRoutes();
        await base.ConfigureSessionAsync(stream, isReconnect, options, cancellation);
        if (PerClient) return;
        foreach (var (tunnelPort, route) in Snapshot())
            await ForwardAsync(tunnelPort, route, cancellation);
    }

    // Adds a port without interrupting the others: v1 lists it for current and future client sessions; v2 forwards it.
    internal async Task AddRouteAsync(Mapping map, CancellationToken ct)
    {
        var route = new Route(map.LocalPort, DisposeToken);
        lock (gate) routes.Add(map.TunnelPort, route);
        try
        {
            if (PerClient) await ListForClientsAsync(ct);
            else await ForwardAsync(map.TunnelPort, route, ct);
        }
        catch
        {
            await RemoveRouteAsync(map.TunnelPort);
            throw;
        }
    }

    // Stops forwarding a port and closes its open connections without interrupting the others or waiting for the relay.
    internal async Task RemoveRouteAsync(int tunnelPort)
    {
        Route? route;
        RemotePortForwarder? forwarder;
        lock (gate)
        {
            if (!routes.Remove(tunnelPort, out route)) return;
            forwarder = route.Forwarder;
        }
        if (forwarder is not null) StopForwarding(forwarder);
        else WithdrawFromClients(tunnelPort);
        await route.CloseAsync();
    }

    private async Task ListForClientsAsync(CancellationToken ct)
    {
        try { await base.RefreshPortsAsync(ct); }
        // A client session that authenticates meanwhile forwards the new port itself; the SDK rejects the duplicate.
        catch (InvalidOperationException) { }
    }

    private void WithdrawFromClients(int tunnelPort)
    {
        ListRoutes();
        foreach (var (key, forwarder) in RemoteForwarders)
            if (key.Port == tunnelPort && RemoteForwarders.TryRemove(key, out _)) forwarder.Dispose();
    }

    // A port refresh reads this host's routes, never other ports listed by the management API.
    protected override async Task<bool> RefreshTunnelAsync(bool includePorts, CancellationToken cancellation)
    {
        var refreshed = includePorts || await base.RefreshTunnelAsync(includePorts, cancellation);
        ListRoutes();
        return refreshed;
    }

    private void ListRoutes()
    {
        if (Tunnel is not { } tunnel) return;
        lock (gate) tunnel.Ports = PerClient ? [.. routes.Keys.Select(port => new TunnelPort { PortNumber = (ushort)port })] : [];
    }

    private KeyValuePair<int, Route>[] Snapshot()
    {
        lock (gate) return [.. routes];
    }

    // Forwards a route once per v2 session, and only while it is routed. A route removed before or during its forward
    // keeps no forward, so its replacement can reuse the tunnel port and target.
    private async Task ForwardAsync(int tunnelPort, Route route, CancellationToken ct)
    {
        await forwardLock.WaitAsync(ct);
        try
        {
            var session = SshSession;
            if (!IsRouted(tunnelPort, route) || (session is not null && route.Forwarder?.Session == session)) return;
            var service = session?.GetService<PortForwardingService>() ?? throw new IOException("The host is reconnecting to the relay.");
            var forwarder = await service.ForwardFromRemotePortAsync(IPAddress.Loopback, tunnelPort, "127.0.0.1", route.TargetPort, ct)
                ?? throw new IOException($"The relay rejected tunnel port {tunnelPort}.");
            if (!Assign(tunnelPort, route, forwarder)) StopForwarding(forwarder);
        }
        finally { forwardLock.Release(); }
    }

    private bool IsRouted(int tunnelPort, Route route)
    {
        lock (gate) return routes.GetValueOrDefault(tunnelPort) == route;
    }

    private bool Assign(int tunnelPort, Route route, RemotePortForwarder forwarder)
    {
        lock (gate)
        {
            if (routes.GetValueOrDefault(tunnelPort) != route) return false;
            route.Forwarder = forwarder;
            return true;
        }
    }

    // Disposing a v2 forwarder stops only new relay connections to its port; close the open ones too.
    // An ended session has already closed its channels and released its services.
    private static void StopForwarding(RemotePortForwarder forwarder)
    {
        SshChannel[] open = [];
        if (forwarder.Session.GetService<PortForwardingService>() is { LocalForwardedPorts: var forwarded })
            open = [.. forwarded.Where(port => port.RemotePort == forwarder.RemotePort).SelectMany(port => ChannelsOf(forwarded, port))];
        forwarder.Dispose();
        foreach (var channel in open) channel.Dispose();
    }

    // A closing session removes its ports, and closes their channels, concurrently.
    private static SshChannel[] ChannelsOf(ForwardedPortsCollection forwarded, ForwardedPort port)
    {
        try { return [.. forwarded.GetChannels(port)]; }
        catch (InvalidOperationException) { return []; }
    }

    // Without local forwarding, the SDK leaves each v1 client channel to this event.
    // With v2, its own forwarder raises the event for a channel it is already connecting.
    private void BridgeClientChannel(object? sender, ForwardedPortConnectingEventArgs e)
    {
        if (ForwardConnectionsToLocalPorts) return;
        lock (gate)
        {
            if (routes.TryGetValue(e.Port, out var route))
            {
                route.Track(BridgeAsync(e.Stream, route.TargetPort, route.Closing));
                return;
            }
        }
        e.Stream.Dispose(); // The route was removed while this channel opened.
    }

    private static async Task BridgeAsync(Stream channel, int targetPort, CancellationToken ct)
    {
        await using (channel)
        {
            using var target = new TcpClient(AddressFamily.InterNetwork);
            try
            {
                await target.ConnectAsync(IPAddress.Loopback, targetPort, ct);
                target.Client.ConfigureSocketOptionsForSsh();
                await CopyUntilEitherEndsAsync(channel, target.GetStream(), ct);
            }
            catch (SocketException) { /* A refused target only closes this client's channel. */ }
        }
    }

    // Like the SDK's forwarder, close both directions when either side ends the connection.
    private static async Task CopyUntilEitherEndsAsync(Stream channel, Stream target, CancellationToken ct)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task[] copies = [channel.CopyToAsync(target, ending.Token), target.CopyToAsync(channel, ending.Token)];
        await Task.WhenAny(copies);
        await ending.CancelAsync();
        await Task.WhenAll(copies).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    protected override async Task DisposeConnectionAsync()
    {
        try { await base.DisposeConnectionAsync(); }
        finally
        {
            Route[] remaining;
            lock (gate)
            {
                remaining = [.. routes.Values];
                routes.Clear();
            }
            // Disposal cancelled DisposeToken first, so every route is already closing its connections.
            await Task.WhenAll(remaining.Select(route => route.CloseAsync()));
            // The SDK awaited any reconnect, and the hosted tunnel's gate keeps added routes out of disposal.
            forwardLock.Dispose();
        }
    }

    // Ports change only through this host's routes, never through a management-side or client-requested refresh.
    public override Task RefreshPortsAsync(CancellationToken cancellation) => Task.CompletedTask;

    // A tunnel port's target and the bridged connections to close when its mapping is removed.
    private sealed class Route(int targetPort, CancellationToken hostClosing)
    {
        private readonly CancellationTokenSource closing = CancellationTokenSource.CreateLinkedTokenSource(hostClosing);
        private readonly HashSet<Task> bridges = [];
        internal int TargetPort => targetPort;
        internal CancellationToken Closing => closing.Token;
        internal RemotePortForwarder? Forwarder { get; set; }

        internal void Track(Task bridge)
        {
            lock (bridges)
            {
                bridges.RemoveWhere(task => task.IsCompleted);
                bridges.Add(bridge);
            }
        }

        internal async Task CloseAsync()
        {
            await closing.CancelAsync();
            Task[] pending;
            lock (bridges) pending = [.. bridges];
            await Task.WhenAll(pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            closing.Dispose();
        }
    }
}
