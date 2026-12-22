using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.Threading;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Views;
using Microsoft.Web.WebView2.Core;

namespace DevTunnelSvc.Platform;

internal sealed class NativePreview : IDisposable
{
    private readonly ContentControl content = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch
    };
    private readonly ViewerBar bar;
    private readonly Func<bool> escape;
    private readonly CancellationTokenSource closed = new();
    private PreviewBrowser? profile;
    private ulong? documentId;
    private bool displayingPage;
    internal NativeWebView Browser { get; } = new() { AdapterPreference = [WebViewAdapterType.WebView2] };
    internal UserControl Root => bar.Root;
    internal Uri Site { get; }

    internal NativePreview(string title, Uri site, ViewerLinks links, Func<bool> escape)
    {
        Site = site;
        this.escape = escape;
        bar = new(content, title, terminal: false, clipboard: false, (viewer, action) =>
        {
            if (!links.Open(viewer, action)) UseBrowser(() => Navigate(action));
        }, factor => UseBrowser(() => profile?.Zoom(factor)), keyboardTarget: Browser);
        EnableNavigation(enabled: false);
        Root.GetControl<TextBox>("Address").Text = site.AbsoluteUri;
        bar.Status("Connecting...");
    }

    private void Navigate(string action)
    {
        switch (action)
        {
            case "Back" when Browser.CanGoBack: Browser.GoBack(); break;
            case "Forward" when Browser.CanGoForward: Browser.GoForward(); break;
            case "Refresh": Refresh(); break;
        }
    }

    private void Refresh()
    {
        // A cancelled initial redirect can leave the probe as WebView2's current document.
        if (Browser.Source is { } current && PreviewSite.Allows(Site, current)) Browser.Refresh();
        else Browser.Navigate(Site);
    }

    internal static async Task ConnectAsync(Uri origin, DesktopTicket ticket, NativePreview viewer, CancellationToken ct)
    {
        using var transport = RelayTransport.CreateClient();
        await DesktopPreview.ConnectAsync(origin, ticket, viewer.Site, viewer.ServeAsync, transport, ct);
    }

    internal async Task RunAsync(Uri origin, DesktopTicket ticket, PreviewConnection connect)
    {
        Root.DetachedFromVisualTree += Close;
        try { await connect(origin, ticket, this, closed.Token); }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
        catch (Exception ex) when (Unavailable(ex))
        {
            bar.Status("Preview ended. Reconnect to try again.", failed: true);
        }
        finally
        {
            Root.DetachedFromVisualTree -= Close;
            Dispose();
        }
    }

    private void Close(object? sender, Avalonia.VisualTreeAttachmentEventArgs e) => closed.Cancel();

    private static bool RuntimeError(Exception ex) => ex is COMException or InvalidOperationException or NotImplementedException
        or NotSupportedException or InvalidCastException or ArgumentException;

    private static bool Unavailable(Exception ex) => RuntimeError(ex) || ex is WebSocketException or SocketException or IOException or
        InvalidDataException or OperationCanceledException or TimeoutException or UnauthorizedAccessException;

    private void UseBrowser(Action operation)
    {
        if (closed.IsCancellationRequested) return;
        try { operation(); }
        catch (Exception ex) when (Unavailable(ex)) { Fail("Web preview unavailable. Check the WebView2 runtime and reconnect."); }
    }

    internal async Task ServeAsync(Func<Stream, CancellationToken, Task> forward, CancellationToken ct)
    {
        await using var environment = new PreviewBrowser(Site);
        profile = environment;
        using var proxy = new PreviewProxy(Site, OwnsProcessAsync, forward);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var serving = proxy.RunAsync(stopping.Token);
        try
        {
            Bind(environment, proxy);
            content.Content = Browser;
            await serving;
        }
        finally
        {
            EnableNavigation(enabled: false);
            content.Content = null;
            profile = null;
            await stopping.CancelAsync();
            try { await serving; }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        }
    }

    private async Task<bool> OwnsProcessAsync(int pid)
    {
        try { return await Dispatcher.UIThread.InvokeAsync(() => profile?.Owns(pid) == true); }
        catch (Exception ex) when (RuntimeError(ex)) { return false; }
    }

    private void Bind(PreviewBrowser environment, PreviewProxy proxy)
    {
        Browser.EnvironmentRequested += (_, args) =>
        {
            if (args is WindowsWebView2EnvironmentRequestedEventArgs options) environment.Configure(options, proxy.Probe);
        };
        Browser.AdapterCreated += (_, _) => UseBrowser(() => Attach(environment, proxy));
        Browser.NewWindowRequested += (_, e) => e.Handled = true;
        Browser.NavigationStarted += (_, e) => e.Cancel = e.Request is not { IsAbsoluteUri: true } url || !environment.Allows(url);
        Browser.ProcessTerminated += (_, _) => Fail("WebView2 stopped. Reconnect to try again.");
    }

    private void Attach(PreviewBrowser environment, PreviewProxy proxy)
    {
        var core = environment.Attach(Browser, escape);
        core.ContentLoading += (_, e) => documentId = e.IsErrorPage ? null : e.NavigationId;
        core.NavigationCompleted += (_, e) => UseBrowser(() => Navigated(environment, proxy, core.Source, e));
        // History API changes do not complete another navigation or change load status.
        core.SourceChanged += (_, e) => UseBrowser(() =>
        {
            if (!e.IsNewDocument && Uri.TryCreate(core.Source, UriKind.Absolute, out var uri)) UpdateAddress(uri);
        });
        Browser.Source = proxy.Probe;
    }

    private void Navigated(PreviewBrowser environment, PreviewProxy proxy, string source, CoreWebView2NavigationCompletedEventArgs e)
    {
        Uri.TryCreate(source, UriKind.Absolute, out var uri);
        if (environment.IsProbe(uri))
        {
            OpenSite(environment, e.IsSuccess && proxy.Verified);
            return;
        }
        ShowPage(uri, e);
    }

    private async void OpenSite(PreviewBrowser environment, bool verified)
    {
        if (!verified)
        {
            Fail("WebView2 could not use the isolated tunnel route.");
            return;
        }
        try
        {
            await environment.OpenAsync(Browser);
            // The tunnel is ready even if the application isn't listening yet.
            if (!closed.IsCancellationRequested) EnableNavigation(enabled: true);
        }
        catch (Exception ex) when (Unavailable(ex)) { Fail("Could not open the selected site."); }
    }

    private void ShowPage(Uri? uri, CoreWebView2NavigationCompletedEventArgs navigation)
    {
        if (TryShowDocumentAddress(uri, navigation))
        {
            displayingPage = true;
            bar.Status("Web preview");
        }
        // A blocked link or download leaves an existing page intact, unlike a blocked first load.
        else if (!displayingPage || navigation.WebErrorStatus is not
            (CoreWebView2WebErrorStatus.OperationCanceled or CoreWebView2WebErrorStatus.ConnectionAborted))
        {
            displayingPage = false;
            bar.Status("Unable to load the selected site.", failed: true);
        }
    }

    private bool TryShowDocumentAddress(Uri? uri, CoreWebView2NavigationCompletedEventArgs navigation) =>
        uri is not null && Rendered(navigation) && UpdateAddress(uri);

    private bool Rendered(CoreWebView2NavigationCompletedEventArgs navigation)
    {
        // window.stop() can interrupt a committed document. A download can also return 200 but has no document.
        if (navigation.WebErrorStatus == CoreWebView2WebErrorStatus.ConnectionAborted)
            return navigation.NavigationId == documentId && navigation.HttpStatusCode is >= 200 and < 300;
        // WebView2 also reports IsSuccess=false for an application's rendered HTTP error page.
        return navigation.IsSuccess || navigation.HttpStatusCode is >= 400 and < 600;
    }

    private bool UpdateAddress(Uri uri)
    {
        if (profile?.IsSite(uri) != true) return false;
        Root.GetControl<TextBox>("Address").Text = uri.AbsoluteUri;
        return true;
    }

    private void EnableNavigation(bool enabled)
    {
        Root.GetControl<StackPanel>("Navigation").IsEnabled = enabled;
        if (enabled) bar.EnableZoom();
        else Root.GetControl<StackPanel>("Zoom").IsEnabled = false;
    }

    private void Fail(string message)
    {
        if (closed.IsCancellationRequested) return;
        bar.Status(message, failed: true);
        closed.Cancel();
    }

    public void Dispose()
    {
        if (!closed.IsCancellationRequested) closed.Cancel();
        closed.Dispose();
    }
}
