using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Controls;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using DevTunnelSvc.SshViewer;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Views;
using Control = Avalonia.Controls.Control;

namespace DevTunnelSvc.Platform;

internal delegate Control ViewerFactory(ViewerAddress address, TrayTabs tabs);
internal delegate Task<DesktopReply> ViewerRequest(DesktopRequest action, CancellationToken ct);
internal delegate Task TerminalConnection(Uri origin, DesktopTicket ticket, IViewerTerminal terminal, CancellationToken ct);
internal delegate Task PreviewConnection(Uri origin, DesktopTicket ticket, NativePreview viewer, CancellationToken ct);

internal sealed record ViewerLinks(Action Reconnect, Action Licenses, Action<ViewerBar> ToggleFullscreen)
{
    internal bool Open(ViewerBar viewer, string action)
    {
        if (action == "Reconnect") Reconnect();
        else if (action == "Licenses") Licenses();
        else if (action == "Fullscreen") ToggleFullscreen(viewer);
        else return false;
        return true;
    }
}

internal sealed record ViewerClipboard(Func<string, Task> SetTextAsync, Func<Task<string?>> TryGetTextAsync, string Name = "clipboard")
{
    internal static bool IsUnavailable(Exception error) =>
        error is InvalidOperationException or IOException or UnauthorizedAccessException or COMException or TimeoutException;
}

internal sealed record ViewerAddress(LocalServerStatus Server, string Name, int Port)
{
    internal Uri Origin { get; } = RelayServer.RequireOrigin(Server.Origin);

    internal static ViewerAddress Select(LocalStatus local, PortChoice choice)
    {
        var key = TunnelKey.Parse(choice.Tunnel);
        var server = local.Servers.Single(s => s.Name == key.Server && s.SignedIn);
        return new(server, key.Id, choice.Number);
    }
}

internal sealed class TrayViewer(ViewerAddress address, TrayTabs tabs, ViewerRequest send, TerminalConnection connect,
    PreviewConnection preview, ViewerClipboard? clipboard)
{
    internal static ViewerFactory ForService(ControlPipe pipe, TraySend send) => (address, tabs) =>
    {
        if (address.Server.SignInId == Guid.Empty)
            return TrayEditor.Hint("Update and restart the service to use native viewers.");
        async Task<DesktopReply> SubmitAsync(DesktopRequest action, CancellationToken ct)
        {
            var request = Request.ForViewer(address.Server, action);
            var json = await Task.Run(() => send(request, pipe, ct), ct);
            return JsonSerializer.Deserialize(json, DesktopJson.Default.DesktopReply)
                ?? throw new InvalidDataException("Missing service viewer reply.");
        }
        return new TrayViewer(address, tabs, SubmitAsync, DesktopSsh.ConnectAsync, NativePreview.ConnectAsync, tabs.Clipboard).CreatePage();
    };

    internal UserControl CreatePage(string? protocol = null)
    {
        var page = Ui.Load<UserControl>("Tray/TrayViewer");
        var account = new TrayAccount(address, tabs, send, clipboard, page, (title, site, ticket) => StartViewer(page, title, site, ticket));
        account.Attach(protocol);
        return page;
    }

    private void StartViewer(UserControl page, string title, Uri? site, DesktopTicket ticket)
    {
        void Reconnect() => tabs.Add(title, CreatePage(site?.Scheme ?? "ssh"));
        void Licenses() => tabs.Add("Licenses", ViewerBar.Notices());
        var links = new ViewerLinks(Reconnect, Licenses, tabs.ToggleFullscreen);
        var native = page.GetControl<ContentControl>("Native");
        if (site is null)
        {
            var session = new NativeTerminal(title, links, clipboard);
            native.Content = session.Root;
            tabs.Track(session.RunAsync(address.Origin, ticket, connect));
        }
        else
        {
            var viewer = new NativePreview(title, site, links, tabs.Escape);
            native.Content = viewer.Root;
            tabs.Track(viewer.RunAsync(address.Origin, ticket, preview));
        }
        page.GetControl<Grid>("Setup").IsVisible = false;
    }
}
