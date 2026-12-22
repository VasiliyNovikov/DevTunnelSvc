using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Views;
using Microsoft.Web.WebView2.Core;
using Bitmap = System.Drawing.Bitmap;

internal static partial class DemoCapture
{
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int PrintWindow(nint window, nint dc, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    private static partial int PostMessage(nint hwnd, uint message, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial nint GetFocus();

    [LibraryImport("user32.dll")]
    private static partial int IsChild(nint parent, nint child);

    internal static async Task CheckToolbarFocusAsync(Window window, Control viewer)
    {
        var copy = viewer.GetControl<Button>("Copy");
        var action = copy.IsEffectivelyVisible ? copy : viewer.GetControl<Button>("ZoomIn");
        DemoUI.Require(action.Focus(), "Could not focus the viewer tool.");
        DemoUI.Invoke(action);
        await WaitForViewerFocusAsync(window, viewer);
    }

    internal static Task WaitForViewerFocusAsync(Window window, Control viewer)
    {
        var surface = viewer.GetControl<ContentControl>("Surface");
        if (!surface.GetVisualDescendants().OfType<NativeWebView>().Any())
            return DemoUI.WaitFor(() => surface.IsKeyboardFocusWithin, "The toolbar kept keyboard focus instead of the terminal.");
        var owner = TrayWindowHost.Handle(window);
        return DemoUI.WaitFor(() => IsChild(owner, GetFocus()) != 0, "The toolbar did not return keyboard focus to WebView2.");
    }

    internal static async Task EscapePreviewAsync(Window window, NativeWebView browser)
    {
        browser.Focus();
        await browser.InvokeScript("document.getElementById('counter').focus()");
        var owner = TrayWindowHost.Handle(window);
        await DemoUI.WaitFor(() => IsChild(owner, GetFocus()) != 0, "The private WebView2 did not receive keyboard focus.");
        // Deliver only to this demo's focused child window, never the system input queue.
        var child = GetFocus();
        DemoUI.Require(IsChild(owner, child) != 0, "Focus left the demo window.");
        const uint keyDown = 0x100, keyUp = 0x101, escape = 0x1b;
        if (PostMessage(child, keyDown, escape, 0x00010001) == 0 || PostMessage(child, keyUp, escape, unchecked((int)0xc0010001)) == 0)
            throw new Win32Exception();
    }

    internal static async Task SaveManageAsync(Window window, NotificationArea icon, string output)
    {
        await SaveAsync(window, output);
        await SaveTrayAsync(icon, window, output);
        var tabs = window.GetControl<TabStrip>("Tabs");
        tabs.SelectedIndex = 1;
        await SaveAsync(window, Path.ChangeExtension(output, "servers.png"));
        tabs.SelectedIndex = 0;
    }

    internal static async Task SaveAsync(Window window, string output)
    {
        // Include this window's real DWM caption; never copy pixels from the desktop.
        await SettleAsync();
        var hwnd = TrayWindowHost.Handle(window);
        var rect = TrayFrame.Bounds(window);
        using var bitmap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var dc = graphics.GetHdc();
            try { if (PrintWindow(hwnd, dc, 2) == 0) throw new Win32Exception(); }
            finally { graphics.ReleaseHdc(dc); }
        }
        bitmap.Save(output, ImageFormat.Png);
        Console.WriteLine($"Captured {bitmap.Width}x{bitmap.Height}: {output}");
    }

    private static async Task SaveTrayAsync(NotificationArea tray, Window window, string output)
    {
        var corner = window.Position;
        ActivateTray(tray, corner.X + 280, corner.Y + 350, keyboard: false);
        try
        {
            var presenter = await PresenterAsync(tray.Flyout);
            await SettleAsync();
            var target = Path.ChangeExtension(Path.GetFullPath(output), "tray.png");
            using var bitmap = new RenderTargetBitmap(Avalonia.PixelSize.FromSize(presenter.Bounds.Size, 1));
            bitmap.Render(presenter);
            bitmap.Save(target, PngBitmapEncoderOptions.Default);
            Console.WriteLine($"Captured notification-area menu: {target}");
        }
        finally { tray.Flyout.Dismiss(); }
    }

    internal static void ActivateTray(NotificationArea tray, int x, int y, bool keyboard)
    {
        const int rightButtonUp = 0x0205, keySelect = 0x0401;
        var point = (uint)((ushort)x | ((ushort)y << 16));
        Notify(tray, point, keyboard ? keySelect : rightButtonUp);
    }

    internal static void DoubleClick(NotificationArea tray)
    {
        const int select = 0x0400, doubleClick = 0x0203;
        Notify(tray, 0, select);
        Notify(tray, 0, doubleClick);
        Notify(tray, 0, select);
    }

    private static void Notify(NotificationArea tray, uint point, int notification)
    {
        if (PostMessage(tray.Flyout.Handle, tray.CallbackMessage, point, notification) == 0)
            throw new Win32Exception();
    }

    internal static async Task<ContextMenu> PresenterAsync(TrayFlyout flyout)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!limit.IsCancellationRequested)
        {
            if (flyout.Current is { IsOpen: true, Bounds.Width: > 1, Bounds.Height: > 1 } menu) return menu;
            await Task.Delay(20);
        }
        throw new TimeoutException($"The tray menu had no visible presenter (open: {flyout.Current?.IsOpen}, items: {flyout.Current?.Items.Count}).");
    }

    private static async Task SettleAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await Task.Delay(500); // Capture the final frame, not list or popup entrance animations.
    }
}

internal static class DemoBrowserExit
{
    internal static string? Scenario { get; } = Environment.GetEnvironmentVariable("DEVTUNNELSVC_TEST_BROWSER_EXIT") switch
    {
        null or "" => null,
        "preview" => "preview",
        _ => throw new InvalidOperationException("Expected a preview browser exit exercise.")
    };

    internal static async Task CheckPreviewAsync(NativeWebView browser, Control viewer)
    {
        var folder = await ObserveAsync(browser);
        await DemoUI.WaitFor(() => !Directory.Exists(folder), "The stopped preview did not release its private profile.");
        DemoUI.Require(viewer.GetControl<TextBlock>("Status").Classes.Contains("error") &&
            viewer.GetControl<Button>("Reconnect").IsEffectivelyEnabled, "A stopped preview must offer Reconnect.");
    }

    private static async Task<string> ObserveAsync(NativeWebView browser)
    {
        var core = DemoPreview.BrowserCore(browser);
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(core.Environment.UserDataFolder));
        var parent = Path.GetDirectoryName(folder);
        var name = Path.GetFileName(folder);
        var isolated = core.Profile.IsInPrivateModeEnabled && name.StartsWith("dts-webview-", StringComparison.Ordinal) &&
            string.Equals(parent, Path.TrimEndingDirectorySeparator(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase);
        DemoUI.Require(isolated && new Uri(core.Source).IsLoopback, "The exit scenario requires an isolated loopback demo.");
        using var process = System.Diagnostics.Process.GetProcessById(checked((int)core.BrowserProcessId));
        DemoUI.Require(process.ProcessName == "msedgewebview2" && !process.HasExited, "Expected the running demo WebView2.");
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.ProcessTerminated += (_, _) => stopped.TrySetResult();
        Console.WriteLine($"Waiting 45 seconds for demo {Scenario} browser PID {process.Id} to exit (demo owner {Environment.ProcessId}).");
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(45));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        return folder;
    }
}

internal static class DemoViewerCapture
{
    internal static async Task<Control> TestShellAsync(Window window, UserControl page)
    {
        var native = page.GetControl<ContentControl>("Native");
        await CheckSetupAsync(window, native, ssh: false);
        DemoUI.Field<ComboBox>(native, "Protocol").SelectedIndex = 2;
        await CheckKeysAsync(window, page, native, output: null);
        DemoUI.Field<TextBox>(native, "Username").Text = "demo";
        DemoUI.Invoke(DemoUI.Field<Button>(native, "Connect"));
        await DemoUI.WaitFor(() => native.GetVisualDescendants().OfType<TextBlock>().Any(b => b.Name == "Status" && b.Text == "Connected"),
            "The native SSH tab did not start.");
        DemoUI.Require(!page.GetVisualDescendants().OfType<NativeWebView>().Any(), "SSH created a WebView2.");
        return (UserControl)native.Content!;
    }

    internal static async Task<Control> SaveViewerAsync(Window window, UserControl page, string output)
    {
        var native = page.GetControl<ContentControl>("Native");
        var ssh = output.EndsWith(".terminal.png", StringComparison.Ordinal);
        await CheckSetupAsync(window, native, ssh);
        if (ssh) await CheckKeysAsync(window, page, native, output);
        await CheckFieldAsync((UserControl)native.Content!, ssh,
            () => DemoCapture.SaveAsync(window, Path.ChangeExtension(output, "validation.png")));
        await DemoCapture.SaveAsync(window, Path.ChangeExtension(output, "connect.png"));
        DemoUI.Invoke(DemoUI.Field<Button>(native, "Connect"));
        if (ssh)
        {
            await DemoUI.WaitFor(() => native.GetVisualDescendants().OfType<Avalonia.Controls.Image>()
                .Any(image => image.Name == "Display" && image.Source is not null), "No native Ghostty display.");
        }
        else await DemoPreviewCapture.CheckAsync(native);
        await DemoCapture.SaveAsync(window, output);
        return (UserControl)native.Content!;
    }

    private static async Task CheckSetupAsync(Window window, ContentControl native, bool ssh)
    {
        await DemoUI.WaitFor(() => native.GetVisualDescendants().OfType<ComboBox>()
            .Any(field => field.Name == "Protocol" && field.IsEffectivelyVisible), "No native connection form.");
        var protocol = DemoUI.Field<ComboBox>(native, "Protocol");
        var expected = ssh ? "SSH terminal" : "Web browser (HTTP)";
        DemoUI.Require(Equals(protocol.SelectedItem, expected), "The viewer did not offer the expected protocol.");
        DemoUI.Require(!window.GetVisualDescendants().OfType<NativeWebView>().Any() &&
            !((UserControl)native.Content!).GetControl<Button>("Logout").IsVisible, "The viewer requires its own sign-in.");
        await CheckNavigationAsync(window, (UserControl)native.Content!);
    }

    private static async Task CheckKeysAsync(Window window, UserControl page, ContentControl native, string? output)
    {
        IEnumerable<Button> Buttons(string name) => native.GetVisualDescendants().OfType<Button>()
            .Where(b => b.Name == name && b.IsEffectivelyVisible);
        DemoUI.Invoke(Buttons("ManageKeys").Single());
        await DemoUI.WaitFor(() => Buttons("Forget").Count() == 2 && Buttons("Copy").Count() == 1,
            "The key manager did not show a public key and both trusted hosts.");
        DemoUI.Require(!page.GetVisualDescendants().OfType<NativeWebView>().Any(), "SSH key management created a browser.");
        if (output is not null) await DemoCapture.SaveAsync(window, Path.ChangeExtension(output, "keys.png"));
        DemoUI.Invoke(Buttons("Copy").Single());
        var status = ((UserControl)native.Content!).GetControl<TextBlock>("Status");
        await DemoUI.WaitFor(() => status.Text == "Public key copied to the demo clipboard.", "Could not copy the sample key.");

        DemoUI.Invoke(Buttons("Forget").Single(b => b.DataContext is PortalHost { Port: 22 }));
        await DemoUI.WaitFor(() => Buttons("Forget").Select(b => b.DataContext).ToArray() is [PortalHost { Port: 2222 }],
            "Forgetting one fingerprint should keep the other port on the same host.");
        await LinkKeyAsync(page, native);
    }

    private static async Task LinkKeyAsync(UserControl page, ContentControl native)
    {
        ComboBox? Selector(string name) => native.GetVisualDescendants().OfType<ComboBox>()
            .SingleOrDefault(c => c.Name == name && c.IsEffectivelyVisible);
        var source = Selector("Source");
        DemoUI.Require(source is { ItemCount: 2, SelectedIndex: 0 }, "No choice of generated or provisioned key.");
        source!.SelectedIndex = 1;
        DemoUI.Field<TextBox>(native, "Label").Text = "linked";
        DemoUI.Invoke(DemoUI.Field<Button>(native, "Add"));
        await DemoUI.WaitFor(() => Selector("Source") is { ItemCount: 1 } && native.GetVisualDescendants()
            .OfType<SelectableTextBlock>().Any(t => t.Text?.EndsWith(" linked", StringComparison.Ordinal) == true),
            "Linking a provisioned key should consume the assignment and display its public key.");
        DemoUI.Invoke(page.GetControl<Button>("Connect"));
        await DemoUI.WaitFor(() => Selector("Key")?.Items.Contains("linked") == true,
            "The linked key was not available on the connection form.");
    }

    internal static async Task CheckValidationAsync()
    {
        var page = new PortalPage("connect") { Port = 22, Preview = true, Terminal = true, Keys = [new("demo")] };
        var form = new Portal(page);
        form.Requested += _ => throw new InvalidOperationException("Invalid input was submitted.");
        form.ShowAccount(page);
        await CheckFieldAsync(form.Root, ssh: true);
        var connection = (ScrollViewer)form.Root.GetControl<ContentControl>("Content").Content!;
        connection.GetControl<ComboBox>("Protocol").SelectedIndex = 0;
        await CheckFieldAsync(form.Root, ssh: false);
        await CheckKeyNameAsync();
    }

    private static async Task CheckKeyNameAsync()
    {
        var page = new PortalPage("keys");
        var form = new Portal(page);
        var submitted = false;
        form.Requested += _ => submitted = true;
        form.ShowAccount(page);
        var keys = (ScrollViewer)form.Root.GetControl<ContentControl>("Content").Content!;
        var name = keys.GetControl<TextBox>("Label");
        name.Text = "Work Laptop";
        DemoUI.Invoke(keys.GetControl<Button>("Add"));
        await DemoUI.WaitFor(() => submitted || DataValidationErrors.GetHasErrors(name), "No key name feedback.");
        DemoUI.Require(!submitted && name.Text == "Work Laptop", "An invalid key name was submitted or lost.");
        name.Text = "work-laptop";
        DemoUI.Require(!DataValidationErrors.GetHasErrors(name), "Correcting the key name left an error.");
    }

    private static async Task CheckFieldAsync(UserControl form, bool ssh, Func<Task>? capture = null)
    {
        var connection = (ScrollViewer)form.GetControl<ContentControl>("Content").Content!;
        var field = connection.GetControl<TextBox>(ssh ? "Username" : "Address");
        field.Text = ssh ? "" : "http://localhost:8080";
        DemoUI.Invoke(connection.GetControl<Button>("Connect"));
        var banner = form.GetControl<SelectableTextBlock>("Error");
        await DemoUI.WaitFor(() => DataValidationErrors.GetHasErrors(field) || banner.IsVisible, "No validation feedback.");
        DemoUI.Require(!banner.IsVisible && DataValidationErrors.GetHasErrors(field), "The validation error belongs on the field.");
        if (capture is not null) await capture();
        field.Text = ssh ? "demo" : "localhost";
        DemoUI.Require(!DataValidationErrors.GetHasErrors(field), "Valid input did not clear the error.");
    }

    private static async Task CheckNavigationAsync(Window window, UserControl form)
    {
        var tabs = window.GetControl<TabStrip>("Tabs");
        var selected = tabs.SelectedItem;
        DemoUI.Invoke(form.GetControl<Button>("Tunnels"));
        await DemoUI.WaitFor(() => tabs.SelectedIndex == 0, "Tunnels opened a web dashboard instead of selecting the desktop tab.");
        tabs.SelectedItem = selected;
        await DemoUI.WaitFor(() => form.IsEffectivelyVisible, "Returning to the tab lost the native form.");
    }
}

internal static class DemoPreviewCapture
{
    internal static async Task CheckAsync(ContentControl native)
    {
        await DemoUI.WaitFor(() => native.GetVisualDescendants().OfType<NativeWebView>().Any(), "No private preview.");
        var page = native.GetVisualDescendants().OfType<NativeWebView>().Single();
        await WaitForAdapterAsync(page);
        await RetryPreviewAsync((UserControl)native.Content!, page);
        const string ready = "location.origin === 'http://localhost:8080' && document.body?.dataset.renderer === 'webview2' && !document.querySelector('canvas,iframe')";
        await WaitForPageAsync(native, page, ready);
        await CheckZoomAsync(native, page);
        await CheckHttpResponseAsync(native, page);
        await CheckHistoryAsync((UserControl)native.Content!, page);
        await page.InvokeScript("""
            (() => {
                const html = "<script>parent.postMessage('demo-frame', '*')</script>";
                const blob = URL.createObjectURL(new Blob([html], { type: 'text/html' }));
                const pending = new Map();
                addEventListener('message', function loaded(event) {
                    const frame = pending.get(event.source);
                    if (!frame || event.data !== 'demo-frame') return;
                    pending.delete(event.source);
                    frame.remove();
                    if (pending.size) return;
                    removeEventListener('message', loaded);
                    URL.revokeObjectURL(blob);
                    document.body.dataset.frames = 'ready';
                });
                for (const source of [{ srcdoc: html }, { src: blob }, { src: 'data:text/html,' + encodeURIComponent(html) }]) {
                    const frame = Object.assign(document.createElement('iframe'), source, { hidden: true });
                    document.body.append(frame);
                    pending.set(frame.contentWindow, frame);
                }
            })()
            """);
        await WaitForPageAsync(native, page, "document.body.dataset.frames === 'ready'");
    }

    // The preview now starts the first browser process, even when the connection form has been open for a while.
    private static async Task WaitForAdapterAsync(NativeWebView page)
    {
        if (page.TryGetPlatformHandle() is not null) return;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Created(object? sender, EventArgs args) => ready.TrySetResult();
        page.AdapterCreated += Created;
        try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { page.AdapterCreated -= Created; }
    }

    private static async Task CheckZoomAsync(ContentControl native, NativeWebView page)
    {
        var viewer = (UserControl)native.Content!;
        var reset = viewer.GetControl<Button>("Reset");
        await page.InvokeScript("window.demoScale = devicePixelRatio");
        DemoUI.Invoke(viewer.GetControl<Button>("ZoomIn"));
        await WaitForPageAsync(native, page, "Math.abs(devicePixelRatio / demoScale - 1.1) < .01");
        DemoUI.Require(reset.IsEnabled && Equals(reset.Content, "110%"), "The zoom control did not reflect the page scale.");
        DemoUI.Invoke(reset);
        await WaitForPageAsync(native, page, "devicePixelRatio === demoScale");
        DemoUI.Require(!reset.IsEnabled && Equals(reset.Content, "100%"), "Reset did not restore the original page scale.");
        DemoUI.Require(!DemoPreview.BrowserCore(page).Settings.IsZoomControlEnabled,
            "WebView2 can still change zoom independently of the viewer toolbar.");
    }

    private static async Task CheckHistoryAsync(UserControl viewer, NativeWebView page)
    {
        var address = viewer.GetControl<TextBox>("Address");
        await page.InvokeScript("history.pushState(null, '', '/details')");
        await DemoUI.WaitFor(() => address.Text == "http://localhost:8080/details", "The preview missed an in-app navigation.");
        await WaitForNavigationAsync(page, () => page.Navigate(new Uri("https://localhost:8080/")));
        DemoUI.Require(address.Text == "http://localhost:8080/details" && viewer.GetControl<TextBlock>("Status").Text == "Web preview",
            "A blocked link should leave the working preview and its status intact.");
        await page.InvokeScript("history.replaceState(null, '', '/details?item=2#info')");
        await DemoUI.WaitFor(() => address.Text == "http://localhost:8080/details?item=2#info", "The preview missed a replaced history entry.");
        var back = viewer.GetControl<Button>("Back");
        DemoUI.Require(back.Focus(), "Could not focus the preview Back button.");
        DemoUI.Invoke(back);
        await DemoUI.WaitFor(() => address.Text == "http://localhost:8080/", "Back did not restore the in-app address.");
        DemoUI.Require(await page.InvokeScript("document.hasFocus()") == "true", "Back did not restore page focus.");
    }

    private static async Task CheckInterruptedLoadsAsync(NativeWebView page, TextBox address, TextBlock status)
    {
        await WaitForNavigationAsync(page, () => page.Navigate(new Uri("http://localhost:8080/file")));
        var kept = status.Text == "Web preview" && address.Text == "http://localhost:8080/";
        await WaitForNavigationAsync(page, () => page.Navigate(new Uri("http://localhost:8080/stop")));
        var stopped = status.Text == "Web preview" && address.Text == "http://localhost:8080/stop" &&
            await page.InvokeScript("document.body?.dataset.stopped === 'true'") == "true";
        DemoUI.Require(kept && stopped, $"The preview lost a visible page (cancelled download: {kept}, window.stop: {stopped}).");
    }

    private static async Task CheckHttpResponseAsync(ContentControl native, NativeWebView page)
    {
        var viewer = (UserControl)native.Content!;
        var address = viewer.GetControl<TextBox>("Address");
        await page.InvokeScript("location.assign('/missing')");
        await WaitForPageAsync(native, page, """
            location.pathname === '/missing' && document.body?.dataset.renderer === 'webview2' &&
                performance.getEntriesByType('navigation')[0]?.responseStatus === 404
            """);
        await DemoUI.WaitFor(() => address.Text == "http://localhost:8080/missing",
            "The preview did not show the address of the application's 404 page.");
        await BackToApplicationAsync();
        await CheckInterruptedLoadsAsync(page, address, viewer.GetControl<TextBlock>("Status"));
        await BackToApplicationAsync();

        async Task BackToApplicationAsync()
        {
            DemoUI.Invoke(viewer.GetControl<Button>("Back"));
            await WaitForPageAsync(native, page, "location.pathname === '/' && document.body?.dataset.renderer === 'webview2'");
            await DemoUI.WaitFor(() => address.Text == "http://localhost:8080/", "Back did not restore the application address.");
        }
    }

    private static async Task WaitForPageAsync(ContentControl native, NativeWebView page, string ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        while (!timeout.IsCancellationRequested)
        {
            var status = ((UserControl)native.Content!).GetControl<TextBlock>("Status");
            if (status.Classes.Contains("error")) throw new InvalidOperationException(status.Text);
            if (page.TryGetPlatformHandle() is not null &&
                await page.InvokeScript(ready).WaitAsync(timeout.Token) == "true") return;
            await Task.Delay(100, timeout.Token);
        }
        throw new TimeoutException("The loopback viewer did not render.");
    }

    private static async Task RetryPreviewAsync(UserControl viewer, NativeWebView page)
    {
        var status = viewer.GetControl<TextBlock>("Status");
        async Task ExpectRetryAsync()
        {
            await DemoUI.WaitFor(() => status.Classes.Contains("error"), "The preview did not report a failed load.");
            DemoUI.Require(status.Text == "Unable to load the selected site.", status.Text ?? "No preview error.");
            await DemoUI.WaitFor(() => viewer.GetControl<Button>("ZoomIn").IsEffectivelyEnabled, "The failed load left the preview tools disabled.");
        }
        await ExpectRetryAsync();
        await WaitForNavigationAsync(page, () => DemoUI.Invoke(viewer.GetControl<Button>("Refresh")));
        await ExpectRetryAsync();
        DemoUI.Invoke(viewer.GetControl<Button>("Refresh"));
        await DemoUI.WaitFor(() => status.Text == "Web preview", "Refresh did not recover from the failed first load.");
    }

    private static async Task WaitForNavigationAsync(NativeWebView page, Action navigate)
    {
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Completed(object? sender, WebViewNavigationCompletedEventArgs e) => retried.TrySetResult();
        page.NavigationCompleted += Completed;
        try
        {
            navigate();
            await retried.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { page.NavigationCompleted -= Completed; }
    }
}

internal sealed class DemoPreview(bool initiallyOffline)
{
    internal static Task CheckStartupFailuresAsync() => Task.WhenAll(
        CheckFailureAsync(new NotImplementedException()), CheckFailureAsync(new SocketException((int)SocketError.AddressNotAvailable)));

    private static async Task CheckFailureAsync(Exception failure)
    {
        using var viewer = new NativePreview("Sample", new Uri("https://app.invalid"), new(() => { }, () => { }, _ => { }), () => false);
        await viewer.RunAsync(new Uri("https://relay.invalid"), new(Guid.NewGuid(), "demo-only"),
            (_, _, _, _) => Task.FromException(failure));
        DemoUI.Require(viewer.Root.GetControl<TextBlock>("Status").Classes.Contains("error"),
            "An unavailable WebView2 feature or proxy should only stop its preview.");
    }

    private static readonly byte[] Page = """
        <!doctype html><html lang="en"><title>Atlas</title>
        <style>body{background:#122339;color:#f4f8ff;margin:10%;font:20px system-ui}
        strong{color:#62e1cc}h1{font-size:52px}button{padding:12px 20px;background:#62e1cc;border:none;
        font-size:18px;border-radius:8px;color:#102035;cursor:pointer}</style>
        <body data-renderer="webview2"><strong>ATLAS-WEB &nbsp; / &nbsp; LOCAL DEMO</strong>
        <h1>WebView2 is running.</h1><p>This sample page runs directly in Microsoft Edge WebView2.</p>
        <button id="counter" onclick="this.textContent='Count: '+(++count)">Try the counter</button><script>let count=0;</script></body></html>
        """u8.ToArray();

    internal Task ConnectAsync(Uri origin, DesktopTicket ticket, NativePreview viewer, CancellationToken ct)
    {
        DemoUI.Require(origin.Host == "demo.invalid" && ticket.Proof == "demo-only", "The preview requires a demo connection.");
        // Supply synthetic HTTPS documents in memory, without changing certificate validation.
        viewer.Browser.AdapterCreated += (_, _) => ConfigureDemo(viewer);
        // The capture retries a blocked initial redirect, then an offline application.
        var attempt = initiallyOffline ? 0 : 2;
        viewer.Root.GetControl<Button>("Refresh").Click += (_, _) => Interlocked.Increment(ref attempt);
        return viewer.ServeAsync((stream, token) => Volatile.Read(ref attempt) switch
        {
            0 => RespondAsync(stream, redirect: true, token),
            1 => Task.CompletedTask,
            _ => RespondAsync(stream, redirect: false, token)
        }, ct);
    }

    internal static CoreWebView2 BrowserCore(NativeWebView page)
    {
        var handle = (Avalonia.Platform.IWindowsWebView2PlatformHandle)page.TryGetPlatformHandle()!;
        return CoreWebView2.CreateFromComICoreWebView2(handle.CoreWebView2);
    }

    private static void ConfigureDemo(NativePreview viewer)
    {
        var core = BrowserCore(viewer.Browser);
        core.Profile.DefaultDownloadFolderPath = Path.Combine(core.Environment.UserDataFolder, "downloads");
        if (viewer.Site.Scheme != "https") return;
        core.WebResourceRequested += (_, e) =>
        {
            if (PreviewSite.Allows(viewer.Site, new Uri(e.Request.Uri)))
                e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(Page), 200, "OK", "Content-Type: text/html");
        };
    }

    private static async Task RespondAsync(Stream stream, bool redirect, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var request = await reader.ReadLineAsync(ct);
        while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
        if (redirect)
        {
            await stream.WriteAsync("HTTP/1.1 302 Found\r\nLocation: https://localhost:8080/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
            return;
        }
        var status = request == "GET /missing HTTP/1.1" ? "404 Not Found" : "200 OK";
        var disposition = request == "GET /file HTTP/1.1" ? "Content-Disposition: attachment; filename=demo.html\r\n" : "";
        var body = request == "GET /stop HTTP/1.1"
            ? "<!doctype html><body><script>window.stop();document.body.dataset.stopped='true'</script>"u8.ToArray() : Page;
        var header = $"HTTP/1.1 {status}\r\n{disposition}Content-Length: {body.Length}\r\nContent-Type: text/html\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
        await stream.WriteAsync(body, ct);
    }
}
