using System.Net.WebSockets;

namespace DevTunnelSvc.Relay;

internal sealed class BrowserSockets(WebSocket client, TunnelRegistry registry, ViewerGrant grant, CancellationToken token) : IDisposable
{
    private readonly SemaphoreSlim writer = new(1, 1);
    internal WebSocket Client => client;
    internal ViewerGrant Grant => grant;
    internal CancellationToken Token => token;

    internal static async Task OpenAsync(Guid id, HttpContext context, BrowserAccess access, TunnelRegistry tunnels, IHostApplicationLifetime app)
    {
        if (!context.WebSockets.IsWebSocketRequest) throw new RelayError(400, "A WebSocket is required.");
        var viewer = access.Activate(context, id);
        try
        {
            using var closing = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, viewer.Ended,
                viewer.Route.Withdrawn, app.ApplicationStopping);
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var session = new BrowserSockets(socket, tunnels, viewer, closing.Token);
            if (viewer.Target.Protocol == "ssh")
            {
                var terminal = new SshTerminal(session, context.RequestServices.GetRequiredService<SshKeys>(),
                    context.RequestServices.GetRequiredService<BrowserProfiles>());
                await session.ConnectAsync(terminal.RunAsync, closing.Token);
            }
            else await new WispViewer(session).RunAsync();
        }
        finally { access.End(id); }
    }

    internal async Task ConnectAsync(Func<WebSocket, Action<int>, CancellationToken, Task> forward, CancellationToken ct)
    {
        var route = grant.Route;
        ct.ThrowIfCancellationRequested();
        var pair = registry.Begin(route.User, route.Name, route.Port, route.Withdrawn);
        try
        {
            var target = await pair.ConnectAsync(route.Port, ct);
            await forward(target, pair.Host.Tunnel.Count, ct);
        }
        finally { registry.End(pair); }
    }

    internal async Task SendAsync(ReadOnlyMemory<byte> bytes, WebSocketMessageType type, CancellationToken ct)
    {
        await writer.WaitAsync(ct);
        try { await client.SendAsync(bytes, type, true, ct); }
        finally { writer.Release(); }
    }

    public void Dispose() => writer.Dispose();
}
