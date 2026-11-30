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

internal sealed class MappedHost : TunnelRelayTunnelHost
{
    private readonly Mapping map;
    private readonly HashSet<Task> bridges = [];

    public MappedHost(ITunnelManagementClient management, TraceSource trace, Mapping map) : base(management, trace)
    {
        this.map = map;
        ForwardedPortConnecting += BridgeClientChannel;
    }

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
        // The SDK forwards every listed port to localhost at the *same* port. The relay picks the protocol and gates v2
        // hosting (microsoft/dev-tunnels#656). Its default v1 gives each client a separate SSH session: list only the
        // mapped tunnel port there and connect those channels in BridgeClientChannel. With v2, list nothing and
        // register only the explicitly authorized destination.
        var perClient = ConnectionProtocol == WebSocketSubProtocol;
        ForwardConnectionsToLocalPorts = !perClient;
        Tunnel!.Ports = perClient ? [new TunnelPort { PortNumber = (ushort)map.TunnelPort }] : [];
        await base.ConfigureSessionAsync(stream, isReconnect, options, cancellation);
        if (perClient) return;
        var accepted = await SshSession!.GetService<PortForwardingService>()!.ForwardFromRemotePortAsync(
            IPAddress.Loopback, map.TunnelPort, "127.0.0.1", map.LocalPort, cancellation);
        if (accepted is null)
            throw new IOException($"The relay rejected tunnel port {map.TunnelPort}.");
    }

    // Without local forwarding, the SDK leaves each v1 client channel to this event.
    // With v2, its own forwarder raises the event for a channel it is already connecting.
    private void BridgeClientChannel(object? sender, ForwardedPortConnectingEventArgs e)
    {
        if (ForwardConnectionsToLocalPorts) return;
        var bridge = BridgeAsync(e.Stream, DisposeToken);
        lock (bridges)
        {
            bridges.RemoveWhere(task => task.IsCompleted);
            bridges.Add(bridge);
        }
    }

    private async Task BridgeAsync(Stream channel, CancellationToken ct)
    {
        await using (channel)
        {
            using var target = new TcpClient(AddressFamily.InterNetwork);
            try
            {
                await target.ConnectAsync(IPAddress.Loopback, map.LocalPort, ct);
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
            Task[] pending;
            lock (bridges) pending = [.. bridges];
            // Disposal cancelled DisposeToken first, so the remaining bridges are already closing.
            await Task.WhenAll(pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // A management-side port change must not implicitly expose another local application.
    public override Task RefreshPortsAsync(CancellationToken cancellation) => Task.CompletedTask;
}
