using System.Net.WebSockets;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Relay;

internal sealed class RelaySockets(TunnelRegistry registry, IHostApplicationLifetime app)
{
    private CancellationTokenSource Lifetime(HttpContext request, CancellationToken closed) =>
        CancellationTokenSource.CreateLinkedTokenSource(request.RequestAborted, request.Session().Ended, closed, app.ApplicationStopping);

    internal async Task HostAsync(HttpContext context, string name)
    {
        var host = registry.Claim(context.Session(), name);
        try
        {
            using var lifetime = Lifetime(context, host.Lifetime.Ended);
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var reading = RelayWire.WatchAsync(socket, lifetime.Token);
            var sending = SendNoticesAsync(host, socket, lifetime.Token);
            await Task.WhenAny(reading, sending);
            await lifetime.CancelAsync();
            await Task.WhenAll(reading, sending);
        }
        finally { registry.Release(host); }
    }

    private static async Task SendNoticesAsync(HostLease host, WebSocket control, CancellationToken ct)
    {
        await RelayWire.SendNoticeAsync(control, new(host.Id, 0), ct);
        await foreach (var notice in host.Notices.Reader.ReadAllAsync(ct))
            await RelayWire.SendNoticeAsync(control, notice, ct);
    }

    internal async Task WatchAsync(HttpContext context, string name, int port)
    {
        var user = context.Session().User;
        var withdrawn = registry.Watch(user, name, port);
        try
        {
            using var lifetime = Lifetime(context, withdrawn);
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await RelayWire.WatchAsync(socket, lifetime.Token);
        }
        finally { registry.Unwatch(user); }
    }

    internal async Task ConnectAsync(HttpContext context, string name, int port)
    {
        var pair = registry.Begin(context.Session().User, name, port);
        try
        {
            using var lifetime = Lifetime(context, pair.Withdrawn);
            using var client = await context.WebSockets.AcceptWebSocketAsync();
            if (!pair.Host.Notices.Writer.TryWrite(new(pair.Id, port))) throw RelayError.Full();
            var target = await pair.Target.Task.WaitAsync(RelayApi.HandshakeTimeout, lifetime.Token);
            await RelayWire.ForwardAsync(client, target, pair.Host.Tunnel.Count, lifetime.Token);
        }
        finally { registry.End(pair); }
    }

    internal async Task AcceptAsync(HttpContext context, Guid stream)
    {
        var pair = registry.Take(context.Session(), stream);
        using var host = await context.WebSockets.AcceptWebSocketAsync();
        pair.Target.SetResult(host);
        // The connecting request owns both pumps; the upgraded host request must remain alive until they finish.
        await pair.Finished.Task;
    }
}
