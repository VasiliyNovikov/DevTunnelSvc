using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Platform;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Views;
using Control = Avalonia.Controls.Control;

namespace DevTunnelSvc.Platform;

internal delegate Control ViewerFactory(Uri address, Action<string, Control> show);

internal sealed class TrayViewer(Uri address, string dataDirectory, Action<string, Control> show)
{
    internal static Uri Address(LocalStatus local, PortChoice choice)
    {
        var key = TunnelKey.Parse(choice.Tunnel);
        var server = local.Servers.Single(s => s.Name == key.Server);
        var origin = RelayServer.RequireOrigin(server.Origin);
        return new Uri(origin, FormattableString.Invariant($"/connect?name={key.Id}&port={choice.Number}&desktop=1"));
    }

    internal static Control Create(Uri address, Action<string, Control> show)
    {
        if (!WebViewAdapterInfo.GetAdapterInfo(WebViewAdapterType.WebView2).IsInstalled)
            return TrayEditor.Hint("Install the Microsoft Edge WebView2 Runtime to use SSH and web previews.");
        return new TrayViewer(address, Path.Combine(InstanceLease.DefaultDirectory, "viewer"), show).CreatePage(address);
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
        var back = page.GetControl<Button>("Back");
        back.IsEnabled = false;
        back.Click += (_, _) => browser.GoBack();
        page.GetControl<Button>("Dashboard").Click += (_, _) => Navigate(browser, new Uri(address, "/"), "Dashboard");
        page.GetControl<Button>("Connect").Click += (_, _) => Navigate(browser, address, "Connection");
        browser.NavigationStarted += (_, e) => CheckNavigation(e, status);
        browser.NavigationCompleted += (_, e) =>
        {
            back.IsEnabled = browser.CanGoBack && !Viewing(browser);
            if (!e.IsSuccess) status.Text = "Could not load the viewer. Check the relay and WebView2 runtime.";
        };
        browser.NewWindowRequested += (_, e) => OpenInCurrentProfile(e);
        browser.ProcessTerminated += (_, _) => status.Text = "The viewer stopped. Close this tab and reconnect.";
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

    private void Navigate(NativeWebView browser, Uri target, string title)
    {
        if (Viewing(browser)) show(title, CreatePage(target));
        else browser.Navigate(target);
    }

    private void OpenInCurrentProfile(WebViewNewWindowRequestedEventArgs args)
    {
        // A viewer is a one-use POST. Replacing its document to show a link would
        // disconnect the session, and Back cannot redeem that launch code again.
        args.Handled = true;
        if (args.Request is { IsAbsoluteUri: true } target && CanNavigate(address, target))
            show(target.AbsolutePath == "/viewer/notices.txt" ? "Licenses" : target.Authority, CreatePage(target));
    }

    internal static bool CanNavigate(Uri origin, Uri next) =>
        origin.Scheme == Uri.UriSchemeHttps ? next.Scheme == Uri.UriSchemeHttps && next.UserInfo.Length == 0 :
        origin.IsLoopback && next.GetLeftPart(UriPartial.Authority) == origin.GetLeftPart(UriPartial.Authority);
}
