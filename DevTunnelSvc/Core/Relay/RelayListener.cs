using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.RelayClient;

internal sealed class RelayListener : IAsyncDisposable
{
    private readonly CancellationTokenSource closing = new();
    public Task Lost { get; }

    private RelayListener(RelayTransport relay, TcpListener listener, WebSocket subscription, string path) =>
        Lost = RunAsync(relay, listener, subscription, path);

    internal static async Task<RelayListener> StartAsync(RelayTransport relay, Mapping map, CancellationToken ct)
    {
        var path = FormattableString.Invariant($"{RelayApi.Tunnels}/{map.Tunnel.Id}/ports/{map.TunnelPort}");
        var subscription = await relay.OpenAsync($"{path}/listen", ct);
        var listener = new TcpListener(IPAddress.Loopback, map.LocalPort) { ExclusiveAddressUse = true };
        try
        {
            listener.Start();
            return new RelayListener(relay, listener, subscription, $"{path}/connect");
        }
        catch
        {
            listener.Dispose();
            subscription.Dispose();
            throw;
        }
    }

    private async Task RunAsync(RelayTransport relay, TcpListener listener, WebSocket subscription, string path)
    {
        using (subscription)
        using (listener)
        {
            await using var streams = new RelayStreams(relay, closing.Token);
            await relay.MonitorAsync(closing, RelayWire.WatchAsync(subscription, closing.Token),
                ListenAsync(listener, path, streams, closing.Token));
        }
    }

    private static async Task ListenAsync(TcpListener listener, string path, RelayStreams streams, CancellationToken ct)
    {
        while (true) streams.Open(await listener.AcceptTcpClientAsync(ct), path);
    }

    public async ValueTask DisposeAsync()
    {
        await closing.CancelAsync();
        try { await Lost; }
        finally { closing.Dispose(); }
    }
}
