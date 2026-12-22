using System.Net.WebSockets;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Relay.Pages;

namespace DevTunnelSvc.Relay;

internal static class DesktopViewer
{
    internal static async Task OpenAsync(HttpContext context, BrowserSites sites, BrowserAccess access, TunnelRegistry registry,
        IHostApplicationLifetime app)
    {
        sites.RequireDashboard(context.Request);
        if (context.Request.Headers.ContainsKey("Origin")) throw RelayError.Missing();
        var session = context.Session();
        registry.ReserveViewerControl(session.User);
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, session.Ended, app.ApplicationStopping);
            await ServeAsync(context, sites, access, session, lifetime);
        }
        finally { registry.ReleaseViewerControl(session.User); }
    }

    private static async Task ServeAsync(HttpContext context, BrowserSites sites, BrowserAccess access, RelaySession session,
        CancellationTokenSource lifetime)
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        lifetime.CancelAfter(RelayApi.HandshakeTimeout);
        var request = await DesktopWire.ReadAsync(socket, RelayWire.BlockSize, DesktopJson.Default.DesktopRequest, lifetime.Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            if (request.Action == DesktopAction.Connect)
            {
                var grant = access.IssueDesktop(session, request.Name, request.Port, Target(request));
                await AuthorizeAsync(socket, access, grant, lifetime);
                return;
            }
            var form = await FormAsync(context.RequestServices, session.User, sites, request, lifetime.Token);
            await DesktopWire.SendAsync(socket, new DesktopReply(Document: form), DesktopJson.Default.DesktopReply, lifetime.Token);
        }
        catch (RelayError error)
        {
            await DesktopWire.SendAsync(socket, new DesktopReply(Error: error.Message), DesktopJson.Default.DesktopReply, lifetime.Token);
        }
    }

    private static ViewerTarget Target(DesktopRequest request) => new ConnectionInput
    {
        Name = request.Name,
        Port = request.Port,
        Protocol = request.Protocol,
        Address = request.Value,
        Username = request.Value,
        Key = request.Key
    }.Validate();

    // The service keeps this subscription alive while the tray uses a separate, one-use data socket.
    // Losing either side releases the other, including on service logout and key revocation.
    private static async Task AuthorizeAsync(WebSocket socket, BrowserAccess access, ViewerGrant grant, CancellationTokenSource lifetime)
    {
        try
        {
            var reply = new DesktopReply(Ticket: new(grant.Id, grant.Proof!));
            await DesktopWire.SendAsync(socket, reply, DesktopJson.Default.DesktopReply, lifetime.Token);
            lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
            using var watch = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, grant.Ended);
            await RelayWire.WatchAsync(socket, watch.Token);
        }
        finally { access.End(grant.Id); }
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, lifetime.Token);
    }

    private static async Task<PortalDocument> FormAsync(IServiceProvider services, long user, BrowserSites sites, DesktopRequest request,
        CancellationToken ct)
    {
        if (request.Action == DesktopAction.Open)
        {
            services.GetRequiredService<TunnelRegistry>().Capture(user, request.Name, request.Port);
            if (request.Protocol is not null) sites.Site(request.Protocol);
            var input = new ConnectionInput { Name = request.Name, Port = request.Port, Protocol = request.Protocol };
            return input.Document(sites, services.GetRequiredService<BrowserProfiles>().Read(user));
        }

        var keys = services.GetService<SshKeys>() ?? throw RelayError.Missing();
        switch (request.Action)
        {
            case DesktopAction.Keys: break;
            case DesktopAction.Add: await keys.AddAsync(user, request.Value, request.Import, ct); break;
            case DesktopAction.Revoke: keys.Revoke(user, request.Key); break;
            case DesktopAction.Forget: keys.Forget(user, request.Name, request.Port); break;
            default: throw RelayError.Missing();
        }
        return keys.Document(user);
    }
}
