using System.Net.WebSockets;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.SshViewer;

namespace DevTunnelSvc.RelayClient;

internal static class DesktopSsh
{
    internal static async Task ConnectAsync(Uri origin, DesktopTicket ticket, IViewerTerminal terminal, CancellationToken ct)
    {
        using var transport = RelayTransport.CreateClient();
        await ConnectAsync(origin, ticket, terminal, transport, ct);
    }

    internal static async Task ConnectAsync(Uri origin, DesktopTicket ticket, IViewerTerminal terminal,
        HttpMessageInvoker transport, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        await DesktopSocket.OpenAsync(socket, origin, ticket, transport, ct);
        await ViewerSession.RunAsync(socket, terminal, ct);
    }
}

internal static class DesktopSocket
{
    internal static void Validate(Uri origin, DesktopTicket ticket)
    {
        if (origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 || ticket.Id == Guid.Empty ||
            ticket.Proof.Length != 64 || !ticket.Proof.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid desktop viewer ticket.");
    }

    internal static async Task OpenAsync(ClientWebSocket socket, Uri origin, DesktopTicket ticket,
        HttpMessageInvoker transport, CancellationToken ct)
    {
        Validate(origin, ticket);
        var relay = new UriBuilder(origin) { Scheme = "wss", Path = $"/view-socket/{ticket.Id}", Query = "", Fragment = "" };
        socket.Options.SetRequestHeader("Authorization", "Viewer " + ticket.Proof);
        socket.Options.KeepAliveInterval = socket.Options.KeepAliveTimeout = RelayApi.Heartbeat;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RelayApi.HandshakeTimeout);
        await socket.ConnectAsync(relay.Uri, transport, timeout.Token);
    }
}
