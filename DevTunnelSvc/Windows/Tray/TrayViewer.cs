using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using DevTunnelSvc.SshViewer;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Views;
using Control = Avalonia.Controls.Control;

namespace DevTunnelSvc.Platform;

internal delegate Control ViewerFactory(Uri address, TrayTabs tabs);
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

internal sealed class TrayViewer(Uri address, string dataDirectory, TrayTabs tabs, TerminalConnection connect,
    PreviewConnection preview, ViewerClipboard? clipboard)
{
    internal static Uri Address(LocalStatus local, PortChoice choice)
    {
        var key = TunnelKey.Parse(choice.Tunnel);
        var server = local.Servers.Single(s => s.Name == key.Server);
        var origin = RelayServer.RequireOrigin(server.Origin);
        return new Uri(origin, FormattableString.Invariant($"/connect?name={key.Id}&port={choice.Number}&desktop=1"));
    }

    internal static Control Create(Uri address, TrayTabs tabs)
    {
        if (!WebViewAdapterInfo.GetAdapterInfo(WebViewAdapterType.WebView2).IsInstalled)
            return TrayEditor.Hint("Install the Microsoft Edge WebView2 Runtime to use SSH and web previews.");
        return new TrayViewer(address, Path.Combine(InstanceLease.DefaultDirectory, "viewer"), tabs,
            DesktopSsh.ConnectAsync, NativePreview.ConnectAsync, tabs.Clipboard).CreatePage(address);
    }

    internal UserControl CreatePage(Uri target)
    {
        var page = Ui.Load<UserControl>("Tray/TrayViewer");
        var status = page.GetControl<TextBlock>("Origin");
        status.Text = $"Opening {target.Authority} using a separate dashboard sign-in...";
        var browser = TrayAccount.CreateBrowser(address, dataDirectory);
        BindNavigation(page, browser, status);
        page.GetControl<ContentControl>("Page").Content = browser;
        browser.Source = target;
        return page;
    }

    private void BindNavigation(UserControl page, NativeWebView browser, TextBlock status)
    {
        var account = new TrayAccount(address, page, browser, clipboard, tabs.ShowTunnels,
            (title, site, ticket) => StartViewer(page, title, site, ticket));
        var back = page.GetControl<Button>("Back");
        back.IsEnabled = false;
        back.Click += (_, _) => browser.GoBack();
        page.GetControl<Button>("Connect").Click += (_, _) => browser.Navigate(address);
        browser.NavigationStarted += (_, e) =>
        {
            if (CheckNavigation(e, page, status)) account.Navigating();
        };
        browser.NavigationCompleted += async (_, e) =>
        {
            back.IsEnabled = browser.CanGoBack;
            if (!e.IsSuccess) status.Text = "Could not load the viewer. Check the relay and WebView2 runtime.";
            await account.ShowAsync();
        };
        browser.NewWindowRequested += (_, e) => OpenInCurrentProfile(e);
        browser.ProcessTerminated += (_, _) => account.Terminated();
    }

    private void StartViewer(UserControl page, string title, Uri? site, DesktopTicket ticket)
    {
        void Reconnect()
        {
            var target = new UriBuilder(address) { Query = address.Query + "&protocol=" + (site?.Scheme ?? "ssh") };
            tabs.Add(title, CreatePage(target.Uri));
        }
        void Licenses() => tabs.Add("Licenses", CreatePage(new Uri(address, "/viewer/notices.txt")));
        var links = new ViewerLinks(Reconnect, Licenses, tabs.ToggleFullscreen);
        page.GetControl<Grid>("Setup").IsVisible = false;
        page.GetControl<ContentControl>("Page").Content = null;
        var native = page.GetControl<ContentControl>("Native");
        native.IsVisible = true;
        if (site is null)
        {
            var session = new NativeTerminal(title, links, clipboard);
            native.Content = session.Root;
            tabs.Track(session.RunAsync(address, ticket, connect));
        }
        else
        {
            var viewer = new NativePreview(title, site, links, tabs.Escape);
            native.Content = viewer.Root;
            tabs.Track(viewer.RunAsync(address, ticket, preview));
        }
    }

    private bool CheckNavigation(WebViewNavigationStartingEventArgs request, UserControl page, TextBlock status)
    {
        if (request.Request is { IsAbsoluteUri: true } next && CanNavigate(address, next))
        {
            status.Text = next.GetLeftPart(UriPartial.Authority);
            return true;
        }
        request.Cancel = true;
        if (request.Request == new Uri(address, "/"))
            Dispatcher.UIThread.Post(() => tabs.CloseAccount(page));
        else status.Text = "Navigation blocked.";
        return false;
    }

    private void OpenInCurrentProfile(WebViewNewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (args.Request is { IsAbsoluteUri: true } target && CanNavigate(address, target))
            tabs.Add(target.AbsolutePath == "/viewer/notices.txt" ? "Licenses" : target.Authority, CreatePage(target));
    }

    internal static bool CanNavigate(Uri origin, Uri next)
    {
        if (!ValidOrigin(origin, next)) return false;
        if (next.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority)) return true;
        return next.AbsolutePath is "/connect" or "/keys" or "/auth/github/callback" or "/viewer/notices.txt" ||
            next.PathAndQuery == "/?handler=Logout";
    }

    private static bool ValidOrigin(Uri origin, Uri next) =>
        origin.Scheme == Uri.UriSchemeHttps ? next.Scheme == Uri.UriSchemeHttps && next.UserInfo.Length == 0 :
        origin.IsLoopback && next.GetLeftPart(UriPartial.Authority) == origin.GetLeftPart(UriPartial.Authority);
}
