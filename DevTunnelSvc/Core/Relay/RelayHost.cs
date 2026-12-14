using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.RelayClient;

internal sealed class RelayHost : IHostedConnection
{
    private readonly RelayTransport relay;
    private readonly string hostPath;
    private readonly CancellationTokenSource closing = new();
    private readonly ConcurrentDictionary<int, (int Target, RelayStreams Streams)> routes = new();
    public Task ConnectionLost { get; }
    public bool Disconnected => closing.IsCancellationRequested;
    public string State => Disconnected ? "Disconnected" : "Connected";

    private RelayHost(RelayTransport relay, WebSocket control, Guid lease)
    {
        this.relay = relay;
        hostPath = $"{RelayApi.Root}/hosts/{lease:D}";
        ConnectionLost = RunAsync(control);
    }

    internal static async Task<IHostedConnection> ConnectAsync(RelayTransport transport, Mapping[] maps, CancellationToken ct)
    {
        var path = $"{RelayApi.Tunnels}/{maps[0].Tunnel.Id}";
        await transport.ChangeAsync(HttpMethod.Put, path, ct);
        var socket = await transport.OpenAsync($"{path}/host", ct);
        RelayHost? host = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(RelayApi.HandshakeTimeout);
            var lease = await RelayWire.ReadNoticeAsync(socket, deadline.Token);
            if (lease.Port != 0) throw new InvalidDataException("Missing relay host lease.");
            host = new(transport, socket, lease.Id);
            foreach (var map in maps) await host.AddRouteAsync(map, ct);
            return host;
        }
        catch
        {
            if (host is not null) await host.DisposeAsync();
            else socket.Dispose();
            throw;
        }
    }

    private async Task RunAsync(WebSocket control)
    {
        using (control) await relay.MonitorAsync(closing, DispatchAsync(control, closing.Token));
    }

    private async Task DispatchAsync(WebSocket control, CancellationToken ct)
    {
        while (true)
        {
            var notice = await RelayWire.ReadNoticeAsync(control, ct);
            if (routes.TryGetValue(notice.Port, out var route))
                route.Streams.Open(new TcpClient(AddressFamily.InterNetwork), $"{RelayApi.Root}/streams/{notice.Id:D}", route.Target);
        }
    }

    private string PortPath(int port) => FormattableString.Invariant($"{hostPath}/ports/{port}");

    public async Task AddRouteAsync(Mapping map, CancellationToken ct)
    {
        if (routes.Count >= RelayApi.PortLimit) throw new InvalidOperationException("Relay tunnel port limit reached.");
        var streams = new RelayStreams(relay, closing.Token);
        if (!routes.TryAdd(map.TunnelPort, (map.LocalPort, streams)))
        {
            await streams.DisposeAsync();
            throw new InvalidOperationException("Tunnel port already hosted.");
        }
        try
        {
            await relay.ChangeAsync(HttpMethod.Put, PortPath(map.TunnelPort), ct);
            if (Disconnected) throw new IOException("Relay host disconnected while publishing a port.");
        }
        catch (Exception error)
        {
            // An explicit rejection leaves other ports intact. A lost reply can leave an orphaned route.
            if (error is not RelayRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.BadRequest })
                await closing.CancelAsync();
            routes.TryRemove(map.TunnelPort, out _);
            await streams.DisposeAsync();
            throw;
        }
    }

    public async Task RemoveRouteAsync(int tunnelPort)
    {
        if (!routes.TryRemove(tunnelPort, out var route)) return;
        await route.Streams.DisposeAsync();
        await WithdrawAsync(PortPath(tunnelPort));
    }

    private async Task WithdrawAsync(string path)
    {
        if (Disconnected) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await relay.ChangeAsync(HttpMethod.Delete, path, limit.Token); }
        catch (Exception ex) when (RelayTransport.IsConnectionError(ex))
        {
            relay.Report(ex);
            await closing.CancelAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await WithdrawAsync(hostPath);
        await closing.CancelAsync();
        await ConnectionLost;
        await Task.WhenAll(routes.Values.Select(route => route.Streams.DisposeAsync().AsTask()));
        closing.Dispose();
    }
}
