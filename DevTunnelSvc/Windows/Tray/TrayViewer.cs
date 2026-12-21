using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Platform;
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

internal sealed record ViewerClipboard(Func<string, Task> SetTextAsync, Func<Task<string?>> TryGetTextAsync)
{
    internal static bool IsUnavailable(Exception error) =>
        error is InvalidOperationException or IOException or UnauthorizedAccessException or COMException or TimeoutException;
}

internal sealed class TrayViewer(Uri address, string dataDirectory, TrayTabs tabs, TerminalConnection connect, ViewerClipboard? clipboard)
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
        return new TrayViewer(address, Path.Combine(InstanceLease.DefaultDirectory, "viewer"), tabs, DesktopSsh.ConnectAsync, tabs.Clipboard).CreatePage(address);
    }

    internal UserControl CreatePage(Uri target)
    {
        var page = Ui.Load<UserControl>("Tray/TrayViewer");
        var status = page.GetControl<TextBlock>("Origin");
        status.Text = $"Opening {target.Authority} using a separate dashboard sign-in...";
        var browser = new NativeWebView { AdapterPreference = [WebViewAdapterType.WebView2] };
        // Never inject the service's bearer or expose a native messaging bridge to a relay.
        browser.EnvironmentRequested += (_, args) =>
        {
            if (args is not WindowsWebView2EnvironmentRequestedEventArgs options) return;
            options.UserDataFolder = dataDirectory;
            // Reuse the relay's expiring cookie across restarts. InPrivate loses the
            // cookie without revoking its login, eventually exhausting the account's slots.
            options.ProfileName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address.GetLeftPart(UriPartial.Authority))));
        };
        BindNavigation(page, browser, status);
        page.GetControl<ContentControl>("Page").Content = browser;
        browser.Source = target;
        return page;
    }

    private void BindNavigation(UserControl page, NativeWebView browser, TextBlock status)
    {
        var account = new TrayAccount(address, page, browser, clipboard, (title, ticket) => StartTerminal(page, title, ticket));
        var setup = page.GetControl<Grid>("Setup");
        var back = page.GetControl<Button>("Back");
        back.IsEnabled = false;
        back.Click += (_, _) => browser.GoBack();
        page.GetControl<Button>("Connect").Click += (_, _) => browser.Navigate(address);
        browser.NavigationStarted += (_, e) =>
        {
            account.Navigating();
            setup.IsVisible = true;
            CheckNavigation(e, status);
        };
        browser.NavigationCompleted += async (_, e) =>
        {
            var viewing = e.IsSuccess && Viewing(browser);
            setup.IsVisible = !viewing;
            back.IsEnabled = browser.CanGoBack;
            if (!e.IsSuccess) status.Text = "Could not load the viewer. Check the relay and WebView2 runtime.";
            if (!viewing) await account.ShowAsync();
        };
        browser.NewWindowRequested += (_, e) => OpenInCurrentProfile(e);
        browser.ProcessTerminated += (_, _) => account.Terminated();
    }

    private void StartTerminal(UserControl page, string title, DesktopTicket ticket)
    {
        void Open(string caption, Uri uri) => tabs.Add(caption, CreatePage(uri));
        var session = new NativeTerminal(title, () => Open(title, address),
            () => Open("Licenses", new Uri(address, "/viewer/notices.txt")), clipboard);
        page.GetControl<Grid>("Setup").IsVisible = false;
        page.GetControl<ContentControl>("Page").Content = null;
        var native = page.GetControl<ContentControl>("Native");
        native.Content = session.Root;
        native.IsVisible = true;
        tabs.Track(session.RunAsync(address, ticket, connect));
    }

    private void CheckNavigation(WebViewNavigationStartingEventArgs request, TextBlock status)
    {
        if (request.Request is not { IsAbsoluteUri: true } next || !CanNavigate(address, next))
        {
            request.Cancel = true;
            status.Text = "Navigation blocked.";
        }
        else status.Text = next.GetLeftPart(UriPartial.Authority);
    }

    private static bool Viewing(NativeWebView browser) =>
        string.Equals(browser.Source?.AbsolutePath, "/Viewer", StringComparison.OrdinalIgnoreCase);

    private void OpenInCurrentProfile(WebViewNewWindowRequestedEventArgs args)
    {
        // A viewer is a one-use POST. Replacing its document to show a link would
        // disconnect the session, and Back cannot redeem that launch code again.
        args.Handled = true;
        if (args.Request is { IsAbsoluteUri: true } target && CanNavigate(address, target))
            tabs.Add(target.AbsolutePath == "/viewer/notices.txt" ? "Licenses" : target.Authority, CreatePage(target));
    }

    internal static bool CanNavigate(Uri origin, Uri next) =>
        origin.Scheme == Uri.UriSchemeHttps ? next.Scheme == Uri.UriSchemeHttps && next.UserInfo.Length == 0 :
        origin.IsLoopback && next.GetLeftPart(UriPartial.Authority) == origin.GetLeftPart(UriPartial.Authority);
}
