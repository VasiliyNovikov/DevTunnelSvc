using System.Text.Encodings.Web;
using Avalonia.Controls;
using Avalonia.Platform;
using Microsoft.Web.WebView2.Core;

namespace DevTunnelSvc.Platform;

// Preview content never shares cookies, browser processes or navigation history
// with the dashboard, or even with a second preview of the same hostname.
internal sealed class PreviewBrowser(Uri site) : IAsyncDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("dts-webview-");
    private readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CoreWebView2Environment? environment;
    private PreviewController? controller;
    private Uri? probe;

    internal static void RequireRuntime()
    {
        if (!WebViewAdapterInfo.GetAdapterInfo(WebViewAdapterType.WebView2).IsInstalled)
            throw new InvalidOperationException("Install the Microsoft Edge WebView2 Runtime to use web previews.");
    }

    internal void Configure(WindowsWebView2EnvironmentRequestedEventArgs options, Uri check)
    {
        probe = check;
        options.UserDataFolder = folder.FullName;
        options.IsInPrivateModeEnabled = true;
        options.EnableDevTools = false;
        options.AdditionalBrowserArguments = $"--proxy-server=socks5://{check.Authority} --proxy-bypass-list=<-loopback> " +
            "--disable-background-networking --disable-quic --force-webrtc-ip-handling-policy=disable_non_proxied_udp";
    }

    internal CoreWebView2 Attach(NativeWebView browser, Func<bool> escape)
    {
        if (browser.TryGetPlatformHandle() is not IWindowsWebView2PlatformHandle handle || probe is null)
            throw new InvalidOperationException("A private WebView2 environment is required.");
        var core = CoreWebView2.CreateFromComICoreWebView2(handle.CoreWebView2);
        RequirePrivateProfile(core);
        controller = new(handle.CoreWebView2Controller, escape);
        browser.AdapterDestroyed += (_, _) => controller = null;
        Restrict(core);
        return core;
    }

    private void RequirePrivateProfile(CoreWebView2 core)
    {
        var created = core.Environment;
        created.BrowserProcessExited += (_, _) => exited.TrySetResult();
        environment = created;
        if (!core.Profile.IsInPrivateModeEnabled || !Path.GetFullPath(environment.UserDataFolder).Equals(folder.FullName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The preview requires a separate browser profile.");
    }

    private void Restrict(CoreWebView2 core)
    {
        var settings = core.Settings;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        // Ctrl+wheel otherwise changes page zoom behind the toolbar's percentage and reset control.
        settings.IsZoomControlEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        // Answer without a client certificate. Cancel would also abort sites that make it optional.
        core.ClientCertificateRequested += (_, e) => e.Handled = true;
        core.BasicAuthenticationRequested += (_, e) => e.Cancel = true;
        core.ServerCertificateErrorDetected += (_, e) => e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, e) =>
        {
            if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var url) || !Allows(url))
                e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
        };
        core.FrameNavigationStarting += (_, e) => e.Cancel = !AllowsFrame(e.Uri);
    }

    private bool AllowsFrame(string address) =>
        probe is null && Uri.TryCreate(address, UriKind.Absolute, out var frame) && PreviewSite.AllowsFrame(site, frame);

    internal bool IsProbe(Uri? url) => probe is not null && url == probe;

    internal bool IsSite(Uri url) => probe is null && PreviewSite.Allows(site, url);

    internal bool Allows(Uri url) => IsProbe(url) || IsSite(url);

    internal bool Owns(int process) => environment?.GetProcessInfos().Any(info => info.ProcessId == process) == true;

    internal Task OpenAsync(NativeWebView browser)
    {
        probe = null;
        // The routing check is not a history entry the Back button can revisit.
        var destination = JavaScriptEncoder.Default.Encode(site.AbsoluteUri);
        return browser.InvokeScript($"location.replace(\"{destination}\")");
    }

    internal void Zoom(double factor) => controller?.Zoom(factor);

    public async ValueTask DisposeAsync()
    {
        controller?.Detach();
        if (environment is not null) await exited.Task.WaitAsync(TimeSpan.FromSeconds(15));
        environment = null;
        folder.Delete(recursive: true);
    }
}
