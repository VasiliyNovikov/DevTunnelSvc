using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DevTunnelSvc.Demo;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using DevTunnelSvc.SshViewer;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Updates;
using DevTunnelSvc.Views;
using static DemoUI;
using Control = Avalonia.Controls.Control;

if (args is ["--update-demo", var version, var outcome])
    return await TrayApplication.RunAsync(() => DemoUpdate.ShowUpdate(version, outcome));
if (!DemoOptions.Valid(args)) { Console.Error.WriteLine(DemoOptions.Usage); return 2; }
if (args is ["--test"] && WindowsBundle.IsPublished(Environment.ProcessPath!))
    throw new InvalidOperationException("A loose apphost must not be allowed to self-update.");
return await new DemoState(args is ["--scenario", var scenario] ? scenario : "normal").RunAsync(args);

internal sealed class DemoState(string scenario)
{
    private readonly string pipe = $"DevTunnelSvc-demo-{Guid.NewGuid():N}";
    private readonly DemoCatalog catalog = new(empty: scenario == "signed-out");
    private volatile bool autoUpdate;

    private TrayQueries LocalQueries() => new(() => autoUpdate,
        new ReleaseDiscovery(_ => Task.FromResult<ReleaseInfo?>(scenario == "current" ? null : new("v99.0.0", []))),
        _ => scenario == "offline" ? throw new IOException("Demo cloud is offline.") : Task.FromResult(catalog.List()));

    private static string? LayoutDirectory(string[] args) => args is [] or ["--scenario", _]
        ? Path.Combine(Path.GetDirectoryName(Environment.ProcessPath!)!, "demo-layout") : null;

    internal async Task<int> RunAsync(string[] args)
    {
        using var lifetime = new CancellationTokenSource();
        var local = LocalQueries();
        var controls = ControlServer.RunAsync(pipe, Dispatch, TextWriter.Null, _ => { }, lifetime.Token);
        var server = DesktopQueries.ServeAsync(pipe, local, controls, TextWriter.Null, _ => { }, lifetime);
        var firstReply = args is ["--test"] ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var queries = await MenuQueriesAsync(firstReply, local.Releases, lifetime.Token);
            using var tray = OpenTray(args, queries, firstReply, stopped, lifetime.Token);
            var failure = await stopped.Task;
            if (failure is not null) throw new InvalidOperationException("Demo tray failed.", failure);
            return 0;
        }
        finally { await lifetime.CancelAsync(); await server; }
    }

    private DevTunnelSvc.Platform.TrayIcon OpenTray(string[] args, TrayQueries queries, TaskCompletionSource? firstReply,
        TaskCompletionSource<Exception?> stopped, CancellationToken ct) =>
        new(pipe, DevTunnelSvc.Service.Control.SendAsync, Console.WriteLine, queries, stopped.SetResult,
            "DevTunnelSvc Demo", StartUpdate, ShellIconData.TryShowToast, (_, _) => Task.FromResult(new DevTunnelSvc.Auth.GitHubCredential("demo-only")),
            new DemoViewer(args).Create, LayoutDirectory(args), (icon, actions, windows) =>
            {
                if (args is not ["--test"]) icon.Show();
                Dispatcher.UIThread.Post(async () =>
                {
                    try { await DemoUI.OpenAsync(args, actions, windows, icon, firstReply, ct); }
                    catch (Exception ex)
                    {
                        stopped.TrySetResult(ex);
                        await actions.SelectAsync(TrayMenu.Command.Exit, CancellationToken.None);
                    }
                });
            });

    private async Task<TrayQueries> MenuQueriesAsync(TaskCompletionSource? firstReply, ITrayReleases releases, CancellationToken ct)
    {
        var remote = new DesktopQueries(pipe);
        if (firstReply is null) return remote.Queries;
        await releases.CheckAsync(ct);
        return remote.Queries with { Refresh = async token => { await firstReply.Task.WaitAsync(token); await remote.RefreshAsync(token); } };
    }

    private Task<string> Dispatch(Request request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        switch (request.Command)
        {
            case AutoUpdateConsent.Status: break;
            case AutoUpdateConsent.Enable: autoUpdate = true; break;
            case AutoUpdateConsent.Disable: autoUpdate = false; break;
            default: return Task.FromResult(catalog.Execute(request));
        }
        return Task.FromResult(autoUpdate ? AutoUpdateConsent.Enabled : AutoUpdateConsent.Disabled);
    }

    private Process StartUpdate(string tag) => Process.Start(new ProcessStartInfo(Environment.ProcessPath!, new[] { "--update-demo", tag, scenario })
    { CreateNoWindow = true }) ?? throw new InvalidOperationException("Demo updater did not start.");

}

internal sealed class DemoCatalog(bool empty)
{
    internal const string Web = "demo/atlas-web";
    private const string Api = "demo/demo-api", Tools = "demo/lab-tools";
    private readonly Lock gate = new();
    private readonly Dictionary<string, (string Origin, bool SignedIn)> servers = empty ? [] : new() { ["demo"] = ("https://demo.invalid/", true) };
    private readonly List<LocalMappingStatus> mappings = empty ? [] : [new(true, Web, 8080, 3000, "Connected"),
        new(false, Api, 443, 5443, "Connected"), new(false, Tools, 22, 8422, "Restoring")];
    private TunnelSummary[] cloud = empty ? [] : [Tunnel(Web, 2, 8080), Tunnel(Api, 1, 443, 8443),
        Tunnel(Tools, 3, 22, 2222, 3000), Tunnel("demo/sandbox", 0) with { PortTraffic = new Dictionary<int, long> { [12345] = 0 } }];

    private static TunnelSummary Tunnel(string name, ulong clients, params int[] ports)
    {
        var counts = ports.ToDictionary(port => port, port => port switch
        {
            22 => 202_630_000L, 8080 => 4_130L, 443 => 825_000L, 8443 => 10_000_000L, _ => 0L
        });
        return ports.Length == 0
            ? new(name, 0, 0, new DateTime(2027, 3, 15, 14, 30, 0, DateTimeKind.Utc), [], 0)
            : new(name, 1, clients, null, ports, counts.Values.Sum(), counts);
    }

    internal TunnelListing List()
    {
        // The desktop query pipe reads a snapshot independently of the serialized control pipe.
        lock (gate)
        {
            var accounts = servers.Where(s => s.Value.SignedIn).ToDictionary(s => s.Key, s => $"{s.Key}-user");
            return new([.. cloud.Where(t => accounts.ContainsKey(TunnelKey.Parse(t.Tunnel).Server))]) { Accounts = accounts };
        }
    }

    internal string Execute(Request request)
    {
        lock (gate) return Dispatch(request);
    }

    private string Dispatch(Request request) => request.Command switch
    {
        LocalStatus.Command => Status(),
        "relay-add" => Add(request),
        "relay-origin" => servers[request.Server!].Origin,
        "relay-login" => SignIn(request),
        "logout" => SignOut(),
        "server-remove" => RemoveServer(request),
        "relay-create" => Create(request),
        "connect" or "host" or "host-app" or "host-ssh" => Open(request.OpenMapping()),
        "unhost" or "disconnect-tunnel-port" => Remove(request),
        _ => throw new InvalidOperationException("Not a demo operation.")
    };

    private string Status()
    {
        var local = new LocalStatus(servers.Values.Any(s => s.SignedIn), [.. mappings], servers.Count != 0)
        {
            Servers = [.. servers.Select(s => new LocalServerStatus(s.Key, s.Value.SignedIn, s.Value.Origin))]
        };
        return JsonSerializer.Serialize(local, StatusJson.Default.LocalStatus);
    }

    private string Add(Request request)
    {
        var name = request.Server ?? RelayServers.InitialAlias;
        var origin = RelayServer.RequireOrigin(request.RelayOrigin);
        if (!servers.TryAdd(name, (origin.AbsoluteUri, false))) throw new InvalidOperationException("Demo: server already exists.");
        return "Demo server added.";
    }

    private string SignIn(Request request)
    {
        var alias = request.Server!;
        var origin = servers[alias].Origin;
        if (request.RelayOrigin != origin || request.SignIn?.AccessToken != "demo-only")
            throw new InvalidOperationException("Expected a synthetic demo sign-in.");
        servers[alias] = (origin, true);
        return "Demo sign-in complete.";
    }

    private string SignOut()
    {
        foreach (var mapping in mappings.Where(m => m.Host)) Publish(mapping.Tunnel, mapping.TunnelPort, add: false);
        mappings.Clear();
        foreach (var alias in servers.Keys.ToArray()) servers[alias] = (servers[alias].Origin, false);
        return "Signed out of all demo servers.";
    }

    private string RemoveServer(Request request)
    {
        var alias = request.Server!;
        if (request.RelayOrigin != servers[alias].Origin) throw new InvalidOperationException("Demo: server changed.");
        if (mappings.Any(m => TunnelKey.Parse(m.Tunnel).Server == alias))
            throw new InvalidOperationException("Demo: disconnect local mappings first.");
        servers.Remove(alias);
        cloud = [.. cloud.Where(t => TunnelKey.Parse(t.Tunnel).Server != alias)];
        return "Demo server removed.";
    }

    private string Create(Request request)
    {
        var alias = request.Server!;
        if (!servers[alias].SignedIn) throw new InvalidOperationException("Demo: sign in first.");
        var tunnel = TunnelKey.Relay(alias, request.Tunnel ?? $"tunnel-{cloud.Length + 1}").ToString();
        if (cloud.Any(t => t.Tunnel == tunnel)) throw new InvalidOperationException("Demo: tunnel already exists.");
        cloud = [.. cloud, Tunnel(tunnel, 0)];
        return tunnel;
    }

    private string Open(Mapping map)
    {
        if (!servers[map.Tunnel.Server].SignedIn) throw new InvalidOperationException("Demo: sign in first.");
        if (mappings.Any(m => m.Name == map.Name)) throw new InvalidOperationException("Demo: mapping already exists.");
        if ((!map.Host || map.HasSshEndpoint) && mappings.Any(m => m.LocalPort == map.LocalPort))
            throw new InvalidOperationException("Demo: local port is already in use.");
        var tunnel = map.Tunnel.ToString();
        if (map.Host) Publish(tunnel, map.TunnelPort, add: true);
        mappings.Add(new(map.Host, tunnel, map.TunnelPort, map.LocalPort, "Connected") { Kind = map.HasSshEndpoint ? map.Kind : null });
        return "Demo mapping added.";
    }

    private string Remove(Request request)
    {
        var host = request.Command == "unhost";
        var mapping = mappings.Single(m => m.Host == host && m.Name == request.RemovalName);
        if (host) Publish(mapping.Tunnel, mapping.TunnelPort, add: false);
        mappings.Remove(mapping);
        return "Demo mapping removed.";
    }

    private void Publish(string name, int port, bool add)
    {
        var previous = cloud.SingleOrDefault(t => t.Tunnel == name);
        var ports = previous?.TunnelPorts ?? [];
        if (add && ports.Contains(port)) throw new InvalidOperationException("Demo: port already published.");
        var changed = add ? ports.Append(port) : ports.Where(p => p != port);
        cloud = [.. cloud.Where(t => t.Tunnel != name), Tunnel(name, previous?.ClientConnections ?? 0, [.. changed])];
    }
}

internal static class DemoUpdate
{
    internal static async Task<int> ShowUpdate(string tag, string outcome)
    {
        var notice = new TrayDialogContent("DevTunnelSvc Demo Update", UpdateHandoff.Question("1.0.0", new(tag, [])) + "\n\nDemo only: no files or services will be changed.");
        if (!await TrayDialog.PromptAsync(notice, "Install", CancellationToken.None)) return 0;
        var result = outcome == "update-error"
            ? new TrayDialogContent("DevTunnelSvc Demo Update Error", "Demo: install failed checksum verification.\nThe simulated service was restarted.", true)
            : new(notice.Title, $"Demo: installed {tag} and restarted the simulated service.");
        await TrayDialog.PromptAsync(result, null, CancellationToken.None);
        return 0;
    }

    internal static async Task CheckMenuAsync(TrayMenu menu, NotificationArea icon, CancellationToken ct)
    {
        await menu.ConfigureAutoUpdateAsync(true, (question, _) => Task.FromResult(question == AutoUpdateConsent.Question), ct);
        DemoCapture.ActivateTray(icon, 100, 100, keyboard: true);
        await DemoCapture.PresenterAsync(icon.Flyout);
        var automatic = icon.Flyout.Menu.GetControl<MenuItem>("Automatic");
        await WaitFor(() => automatic.IsEnabled && automatic.IsChecked, "Menu consent state missing on reopen.");
        icon.Flyout.Dismiss();
        await menu.ConfigureAutoUpdateAsync(false, (_, _) => throw new InvalidOperationException("Opt-out prompted."), ct);
        await menu.RefreshAsync(ct);
        await menu.SelectAsync(TrayMenu.Command.About, ct);
        DemoPlacement.CheckButtons(new TrayDialog(new("Demo notice", "Settings saved.")).Window, "Dismiss");
        var dialog = new TrayDialog(new("Demo confirmation", "Keep current settings?"), "Enable").Window;
        var cancel = dialog.GetControl<Button>("Dismiss");
        Require(Equals(cancel.Content, "Cancel") && !menu.AutoUpdateEnabled, "Incorrect default dismissal.");
        DemoPlacement.CheckButtons(dialog, "Accept", "Dismiss");
        using var stop = new CancellationTokenSource();
        var consent = TrayDialog.PromptAsync(new("Demo Auto-update", AutoUpdateConsent.Question), "Enable", stop.Token);
        await stop.CancelAsync();
        Require(!await consent, "Closing a consent prompt must not opt in.");
        await CheckNoticeDismissalAsync();
    }

    private static async Task CheckNoticeDismissalAsync()
    {
        var dismissed = 0;
        await using (var windows = new TrayWindows("Demo", (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), allowApps: false, new(null, message => throw new InvalidOperationException(message))))
        {
            const string notice = "Breaking changes: rename a flag.";
            var window = windows.ShowUpdate(notice, () => dismissed++);
            Require(window.Topmost, "An unattended update notice could be hidden behind the foreground app.");
            Invoke(window.GetControl<Button>("Dismiss"));
            await WaitFor(() => !window.IsVisible, "The update notice did not close.");
            Require(dismissed == 1, "Dismissing the update did not clear its notice.");
            Require(!windows.Show(new("Demo about", "Version information")).Topmost, "An ordinary tray dialog became topmost.");
            windows.ShowUpdate(notice, () => dismissed++);
        }
        Require(dismissed == 1, "Exiting the tray cleared an unread notice.");
    }
}

internal sealed class DemoViewer(string[] args)
{
    private string? copied;
    private readonly DemoKeys keys = new();

    private Task CopyAsync(string text)
    {
        copied = text;
        return Task.CompletedTask;
    }

    internal Control Create(ViewerAddress address, TrayTabs tabs)
    {
        if (args is ["--test"])
            Require(address is { Name: "atlas-web", Port: 8080, Server.Name: "demo", Origin.Host: "demo.invalid" },
                "The viewer must use the selected relay and published port, not the listener.");
        if (address.Origin.Host != "demo.invalid") return TrayEditor.Hint("Only the sample server offers demo viewers.");
        var preview = new DemoPreview(initiallyOffline: args is ["--viewers", "webview2", ..]);
        var clipboard = new ViewerClipboard(CopyAsync, () => Task.FromResult(copied), Name: "demo clipboard");
        return new TrayViewer(address, tabs, SubmitAsync, DemoShell.ConnectAsync, preview.ConnectAsync, clipboard).CreatePage();
    }

    private async Task<DesktopReply> SubmitAsync(DesktopRequest action, CancellationToken ct)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        if (action.Action == DesktopAction.Connect)
        {
            Require(action.Protocol != "ssh" || keys.Contains(action.Key), "The selected key was not sent.");
            return new(Ticket: new(Guid.NewGuid(), "demo-only"));
        }
        var success = action.Action switch
        {
            DesktopAction.Add => keys.Add(action.Value, action.Import),
            DesktopAction.Revoke => keys.Revoke(action.Key),
            DesktopAction.Forget => keys.Forget(action.Name, action.Port),
            DesktopAction.Keys or DesktopAction.Open => true,
            _ => false
        };
        if (!success) throw new InvalidOperationException("Invalid demo key or host.");
        var form = new PortalPage(action.Action == DesktopAction.Open ? "connect" : "keys")
        {
            Name = action.Name, Port = action.Port, Protocol = action.Protocol, Demo = true, User = "demo-user", Terminal = true, Preview = true
        };
        return new(Document: keys.Read(form));
    }
}

internal static class DemoViewerTabs
{
    internal static Button CloseButton(TabStrip tabs) => ((TabStripItem)tabs.SelectedItem!).GetControl<Button>("CloseTab");

    internal static async Task CheckHideAsync(TrayManageDialog view, TrayWindows windows, NotificationArea icon)
    {
        var app = view.Window;
        var tabs = app.GetControl<TabStrip>("Tabs");
        tabs.SelectedIndex = 2;
        var page = (UserControl)((TabStripItem)tabs.SelectedItem!).Tag!;
        var viewer = await DemoViewerCapture.TestShellAsync(app, page);
        await CheckLinkedTabAsync(tabs, viewer, "Licenses");
        await CheckLinkedTabAsync(tabs, viewer, "Reconnect", "ssh");
        var detached = false;
        viewer.DetachedFromVisualTree += (_, _) => detached = true;
        app.Close();
        Require(!app.IsVisible && windows.Manage == view, "Closing Manage with a viewer should hide it to the tray.");
        await DemoShell.CheckHiddenStartupAsync();
        DemoCapture.DoubleClick(icon);
        await WaitFor(() => app.IsVisible && viewer.IsEffectivelyVisible, "The tray did not restore the selected viewer.");
        Require(!detached && app.ShowInTaskbar && app.CanMinimize, "The live tab was recreated or not reachable from the taskbar.");
        Invoke(CloseButton(tabs));
        await WaitFor(() => detached && tabs.ItemCount == 2 && view.Catalog.Root.IsEffectivelyVisible, "Only the viewer should close.");
    }

    internal static async Task CheckSessionAsync(Window window, TabStrip tabs, Control viewer, string output)
    {
        Require(!window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Name == "Origin" && t.IsEffectivelyVisible),
            "The live viewer has a second navigation row.");
        await DemoFullscreen.CheckAsync(window, tabs, viewer, Path.ChangeExtension(output, "fullscreen.png"));
        await DemoCapture.CheckToolbarFocusAsync(window, viewer);
        var closed = false;
        var web = viewer.GetVisualDescendants().OfType<NativeWebView>().SingleOrDefault();
        if (web is not null)
        {
            web.AdapterDestroyed += (_, _) => closed = true;
            await web.InvokeScript("document.getElementById('counter').click()");
        }
        else
        {
            Require(!window.GetVisualDescendants().OfType<NativeWebView>().Any(), "The SSH terminal still contains WebView2.");
            viewer.DetachedFromVisualTree += (_, _) => closed = true;
        }
        await CheckLinkedTabAsync(tabs, viewer, "Licenses");
        await CheckLinkedTabAsync(tabs, viewer, "Reconnect", web is null ? "ssh" : "http");
        window.Close();
        Require(!window.IsVisible && !closed, "Hiding Manage ended the active viewer.");
        TrayWindowHost.Present(window);
        if (web is not null)
            Require(await web.InvokeScript("document.getElementById('counter').textContent === 'Count: 1'") == "true",
                "The WebView2 application was replaced or not interactive.");
        if (web is not null && DemoBrowserExit.Scenario == "preview")
            await DemoBrowserExit.CheckPreviewAsync(web, viewer);
        Invoke(CloseButton(tabs));
        await WaitFor(() => closed && tabs.SelectedIndex == 0, "Closing the viewer did not release its surface and return to Tunnels.");
    }

    private static async Task CheckLinkedTabAsync(TabStrip tabs, Control viewer, string action, string? protocol = null)
    {
        var title = protocol is null ? action : viewer.GetControl<TextBlock>("Label").Text;
        Invoke(viewer.GetControl<Button>(action));
        await WaitFor(() => tabs.ItemCount == 4 && tabs.SelectedItem is TabStripItem tab &&
            AutomationProperties.GetName(tab) == title && !viewer.IsEffectivelyVisible, $"{title} did not open in another tab.");
        var next = (Control)((TabStripItem)tabs.SelectedItem!).Tag!;
        await CheckContentAsync(next, protocol);
        Require(!next.GetVisualDescendants().OfType<NativeWebView>().Any(), $"{action} opened a browser.");
        Invoke(CloseButton(tabs));
        await WaitFor(() => tabs.ItemCount == 3 && viewer.IsEffectivelyVisible, $"Closing {title} did not return to the viewer.");
    }

    private static async Task CheckContentAsync(Control next, string? protocol)
    {
        if (protocol is null)
        {
            Require(next is ScrollViewer { Content: SelectableTextBlock text } &&
                text.Text?.Contains("libghostty-vt", StringComparison.Ordinal) == true, "Missing native license notices.");
        }
        else
        {
            var expected = protocol == "ssh" ? "SSH terminal" : "Web browser (HTTP)";
            await WaitFor(() => next.GetVisualDescendants().OfType<ComboBox>().Any(box => box.Name == "Protocol" && Equals(box.SelectedItem, expected)),
                "Reconnect lost the selected protocol.");
        }
    }
}

internal static class DemoFullscreen
{
    internal static async Task CheckAsync(Window window, TabStrip tabs, Control viewer, string output)
    {
        var previous = window.WindowState;
        var display = (window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary!).Bounds;
        var button = viewer.GetControl<Button>("Fullscreen");
        Require(button.IsEffectivelyVisible && window.GetVisualDescendants().OfType<Button>()
            .Count(b => b.Name == "Fullscreen" && b.IsEffectivelyVisible) == 1, "Full screen belongs in the shared viewer toolbar.");
        Require(button.Focus(), "Could not focus the full-screen button.");
        Invoke(button);
        await WaitFor(() => window.WindowState == WindowState.FullScreen && !tabs.IsEffectivelyVisible && TrayFrame.Bounds(window).Contains(display),
            "The viewer did not cover the display and hide the tabs.");
        Require(button.IsEffectivelyVisible && AutomationProperties.GetName(button) == "Exit full screen", "No way to exit fullscreen.");
        await DemoCapture.WaitForViewerFocusAsync(window, viewer);
        await DemoCapture.SaveAsync(window, output);
        Invoke(button);
        await WaitFor(() => window.WindowState == previous && tabs.IsEffectivelyVisible, "Leaving full screen did not restore the window state.");
        Invoke(button);
        await WaitFor(() => window.WindowState == WindowState.FullScreen, "Could not reenter full screen.");
        await MinimizeAndRestoreAsync(window, button);
        await EscapeAsync(window, viewer);
        await WaitFor(() => window.WindowState == previous && tabs.IsEffectivelyVisible,
            "Escape did not exit full screen and restore the tabs.");
    }

    private static async Task EscapeAsync(Window window, Control viewer)
    {
        if (viewer.GetVisualDescendants().OfType<NativeWebView>().SingleOrDefault() is { } web)
            await DemoCapture.EscapePreviewAsync(window, web);
        else
        {
            var escape = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape };
            var surface = viewer.GetControl<ContentControl>("Surface");
            ((Control)surface.Content!).RaiseEvent(escape);
            Require(escape.Handled, "The full-screen terminal did not handle Escape.");
        }
    }

    private static async Task MinimizeAndRestoreAsync(Window window, Button button)
    {
        window.WindowState = WindowState.Minimized;
        await WaitFor(() => window.WindowState == WindowState.Minimized, "Could not minimize the viewer.");
        window.WindowState = WindowState.FullScreen;
        window.Activate();
        await WaitFor(() => window.WindowState == WindowState.FullScreen && AutomationProperties.GetName(button) == "Exit full screen",
            "Restoring a minimized viewer lost the full-screen controls.");
    }
}

internal static class DemoTerminalInput
{
    internal static async Task CheckAsync()
    {
        const int cannotOpenClipboard = unchecked((int)0x800401D0);
        var busy = Marshal.GetExceptionForHR(cannotOpenClipboard, -1)!;
        var read = Task.FromException<string?>(busy);
        var clipboard = new ViewerClipboard(_ => throw new NotSupportedException(), () => read);
        using var viewer = new NativeTerminal("Demo", new(() => { }, () => { }, _ => { }), clipboard);
        var sent = new List<byte>();
        viewer.Ready(sent.AddRange, (_, _) => { });
        Invoke(viewer.Root.GetControl<Button>("Paste"));
        await WaitFor(() => viewer.Root.GetControl<TextBlock>("Status").Text == "Clipboard unavailable.",
            "A busy clipboard should report a viewer error without stopping the tray.");
        Require(sent.Count == 0, "A failed paste sent input.");
        var surface = (Control)viewer.Root.GetControl<ContentControl>("Surface").Content!;
        await CheckQueuedOutputAsync(viewer, surface, sent);
        sent.Clear();
        CheckWheel(viewer, surface, sent);
        read = Task.FromResult<string?>("sample");
        viewer.Write("\u001b[?2004h"u8.ToArray());
        await CheckPasteAsync(surface, sent, KeyModifiers.Control);
        await CheckCompositionAsync(viewer, surface, sent);
        await CheckPasteAsync(surface, sent, KeyModifiers.Control | KeyModifiers.Shift);
    }

    private static async Task CheckQueuedOutputAsync(NativeTerminal viewer, Control surface, List<byte> sent)
    {
        void Up() => surface.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent, Key = Key.Up, PhysicalKey = PhysicalKey.ArrowUp
        });

        // Queue a cursor-mode change behind a busy UI thread. Pending input must run before the next SSH packet.
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var dispatcher = Dispatcher.UIThread;
        var output = Task.Run(() => viewer.Write("\u001b[?1h"u8.ToArray()));
        var queued = SpinWait.SpinUntil(() => dispatcher.HasJobsWithPriority(DispatcherPriority.Background), TimeSpan.FromSeconds(5));
        await dispatcher.InvokeAsync(Up, DispatcherPriority.Input);
        await output;
        Up();
        Require(queued && Encoding.ASCII.GetString([.. sent]) == "\u001b[A\u001bOA",
            "Terminal output blocked queued input or returned before applying the cursor mode.");
    }

    private static async Task CheckPasteAsync(Control surface, List<byte> sent, KeyModifiers modifiers)
    {
        sent.Clear();
        var paste = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent, PhysicalKey = PhysicalKey.V, Key = Key.V, KeyModifiers = modifiers
        };
        surface.RaiseEvent(paste);
        await WaitFor(() => sent.Count != 0, "The paste shortcut did not send input.");
        Require(paste.Handled && Encoding.ASCII.GetString([.. sent]) == "\u001b[200~sample\u001b[201~",
            $"{modifiers}+V should paste the clipboard using the terminal's bracketed paste mode.");
    }

    private static async Task CheckCompositionAsync(NativeTerminal viewer, Control surface, List<byte> sent)
    {
        var request = new TextInputMethodClientRequestedEventArgs { RoutedEvent = InputElement.TextInputMethodClientRequestedEvent };
        surface.RaiseEvent(request);
        var client = request.Client ?? throw new InvalidOperationException("The SSH terminal did not offer an input method client.");
        Require(client.TextViewVisual == surface && !client.SupportsSurroundingText, "Do not expose terminal output to the input method.");
        viewer.Write("\u001b[2;4H"u8.ToArray());
        await WaitFor(() => client.CursorRectangle is { X: > 0, Y: > 0, Height: > 0 }, "The composition window did not follow the cursor.");
        sent.Clear();
        surface.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.ImeProcessed, PhysicalKey = PhysicalKey.Enter });
        surface.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "\u6f22" });
        Require(Encoding.UTF8.GetString([.. sent]) == "\u6f22", "Only the committed IME text should reach the shell.");
    }

    private static void CheckWheel(NativeTerminal viewer, Control surface, List<byte> sent)
    {
        using var pointer = new Pointer(1, PointerType.Mouse, isPrimary: true);
        void Wheel(Vector delta) => surface.RaiseEvent(new PointerWheelEventArgs(surface, pointer, surface,
            default, 0, new PointerPointProperties(), KeyModifiers.None, delta));
        viewer.Write("\u001b[?1049h\u001b[?1l"u8.ToArray());
        Wheel(new(1, 0));
        Wheel(new(0, 0.125));
        Wheel(new(0, 0.125));
        Require(sent.Count == 0, "Sub-line wheel motion must not send a cursor key per message.");
        Wheel(new(0, 0.75));
        viewer.Write("\u001b[?1h"u8.ToArray());
        Wheel(new(-1, 0));
        Wheel(new(0, -1));
        Require(Encoding.ASCII.GetString([.. sent]) == "\u001b[A\u001b[A\u001b[A\u001bOB\u001bOB\u001bOB",
            "One notch should move three lines using the active cursor-key mode.");
        sent.Clear();
        Wheel(new(0, 20));
        Require(sent.Count == 15, "Large wheel events should be capped at five cursor keys.");
    }
}

internal sealed class DemoShell(IViewerTerminal terminal)
{
    private const string Prompt = "\u001b[38;5;80mdemo@lab-tools\u001b[0m:\u001b[94m~\u001b[0m$ ";
    private const string Usage = "Try: help, status, size, clear. This demo never executes commands.";
    private readonly StringBuilder line = new();

    internal static async Task CheckHiddenStartupAsync()
    {
        using var viewer = new NativeTerminal("Hidden", new(() => { }, () => { }, _ => { }), clipboard: null);
        var connected = new TaskCompletionSource<(int Rows, int Columns)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resized = new TaskCompletionSource<(int Rows, int Columns)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ticket = new DesktopTicket(Guid.NewGuid(), "demo-only");
        var session = viewer.RunAsync(new Uri("https://demo.invalid"), ticket, (_, _, shell, ct) =>
        {
            connected.SetResult((shell.Rows, shell.Columns));
            shell.Ready(_ => { }, (rows, columns) => resized.TrySetResult((rows, columns)));
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });
        try
        {
            Require(await connected.Task.WaitAsync(TimeSpan.FromSeconds(5)) == (24, 80),
                "A hidden SSH tab needs a usable initial terminal before its first layout.");
            var surface = (Control)viewer.Root.GetControl<ContentControl>("Surface").Content!;
            surface.Measure(new Size(620, 350));
            surface.Arrange(new Rect(0, 0, 620, 350));
            var size = await resized.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Require(size == (viewer.Rows, viewer.Columns) && size != (24, 80) && size is { Rows: > 0, Columns: > 0 },
                "The first visible layout did not resize the hidden SSH session.");
        }
        finally
        {
            viewer.Dispose();
            await session;
        }
    }

    internal static Task ConnectAsync(Uri origin, DesktopTicket ticket, IViewerTerminal terminal, CancellationToken ct)
    {
        Require(origin.Host == "demo.invalid" && ticket.Proof == "demo-only", "The simulator only accepts a demo connection.");
        var shell = new DemoShell(terminal);
        terminal.Ready(shell.Read, (_, _) => { });
        shell.Write($"\u001b[1;96mDevTunnelSvc  /  Ghostty terminal\u001b[0m\r\n{Usage}\r\n\r\n{Prompt}status\r\n");
        shell.Write($"{shell.Reply("status")}\r\n\r\nWide characters: \u6f22\u5b57 \U0001f680\U0001f642\r\n\r\n{Prompt}");
        return Task.Delay(Timeout.InfiniteTimeSpan, ct);
    }

    private void Read(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        if (text is "\r" or "\n")
        {
            Write($"\r\n{Reply(line.ToString().Trim())}\r\n{Prompt}");
            line.Clear();
        }
        else if (text == "\u007f" && line.Length != 0)
        {
            line.Length--;
            Write("\b \b");
        }
        else if (line.Length + text.Length <= 256 && !text.Any(char.IsControl))
        {
            line.Append(text);
            Write(text);
        }
    }

    private void Write(string text) => terminal.Write(Encoding.UTF8.GetBytes(text));

    private string Reply(string text) => text switch
    {
        "help" => Usage,
        "status" => "atlas-web:8080    \u001b[92monline\u001b[0m\r\nlab-tools:22      \u001b[92monline\u001b[0m",
        "size" => $"{terminal.Columns} columns, {terminal.Rows} rows",
        "clear" => "\u001b[2J\u001b[H",
        "" => "",
        _ => "Unknown demo command. Type help."
    };
}

internal static class DemoUI
{
    internal static async Task OpenAsync(string[] args, TrayMenu menu, TrayWindows windows, NotificationArea icon, TaskCompletionSource? firstReply, CancellationToken ct)
    {
        if (firstReply is not null) await OpenFromTrayMenu(menu, windows, icon, firstReply);
        else await menu.SelectAsync(TrayMenu.Command.Manage, ct);
        var view = windows.Manage ?? throw new InvalidOperationException("No Manage window.");
        view.Window.Title = "DevTunnelSvc Demo - synthetic tunnels";
        if (args is [] or ["--scenario", _] or ["--viewers"]) return;
        if (args is [.., "--capture", var path])
        {
            if (args is not ["--viewers", "terminal", ..])
                await DemoCapture.SaveManageAsync(view.Window, icon, path);
            if (args is ["--viewers", var viewer, ..]) await new DemoManage(view, menu).CaptureViewerAsync(path, viewer);
        }
        else
        {
            await DemoTheme.CheckAsync(view.Window, icon);
            view.Refresh(new LocalStatus(SignedIn: false, []));
            Require(!view.Catalog.CreateTunnel.IsEnabled, "Signed-out Manage must not offer to reserve a tunnel.");
            await menu.SelectAsync(TrayMenu.Command.Manage, ct);
            Require(view.Catalog.CreateTunnel.IsEnabled, "Refreshing the signed-in server list did not enable creation.");
            var manage = new DemoManage(view, menu);
            await manage.CheckMappingsAsync();
            await manage.CheckHostingAsync();
            await manage.CheckRemovalAsync();
            await DemoViewerTabs.CheckHideAsync(view, windows, icon);
            await manage.CheckLogoutAsync();
            await Task.WhenAll(DemoTerminalInput.CheckAsync(), DemoViewerCapture.CheckValidationAsync(), DemoPreview.CheckStartupFailuresAsync());
            await CheckReopenAsync(view, menu, windows, icon);
            DemoPlacement.CheckConstrainedWindow();
            await DemoUpdate.CheckMenuAsync(menu, icon, ct);
            Console.WriteLine("Isolated Avalonia tray passed.");
        }
        await menu.SelectAsync(TrayMenu.Command.Exit, ct);
    }

    private static async Task CheckReopenAsync(TrayManageDialog view, TrayMenu menu, TrayWindows windows, NotificationArea icon)
    {
        var app = view.Window;
        var position = app.Position;
        var size = app.ClientSize;
        app.Position = new(position.X + 12, position.Y + 12);
        app.Width = size.Width - 24;
        app.Height = size.Height - 24;
        await WaitFor(() => app.ClientSize.Width != size.Width && app.ClientSize.Height != size.Height, "Manage did not resize.");
        var saved = (app.Position, app.ClientSize);
        app.Close();
        await WaitFor(() => windows.Manage is null, "Manage did not close.");
        DemoCapture.DoubleClick(icon);
        await WaitFor(() => windows.Manage is not null && menu.CanOpenManage, "Double-click did not open Manage.");
        var reopened = windows.Manage!;
        Require(reopened.Window.Title!.Contains("Demo", StringComparison.Ordinal) && icon.Flyout.Current is null, "Double-click opened the wrong UI.");
        var restored = (reopened.Window.Position, reopened.Window.ClientSize);
        Require(saved.Equals(restored), $"Manage forgot its window bounds: {saved} became {restored}.");
    }

    private static async Task OpenFromTrayMenu(TrayMenu menu, TrayWindows windows, NotificationArea icon, TaskCompletionSource firstReply)
    {
        var flyout = icon.Flyout;
        await CheckDelayedMenuAsync(icon, firstReply);
        var popup = flyout.Current!;
        Require(popup.Theme is null, "The tray menu overrides the platform's default theme.");
        var commands = popup.Items.OfType<MenuItem>().ToArray();
        Require(commands.All(item => item.Icon is not null || item.ToggleType == MenuItemToggleType.CheckBox), "Missing tray icon or check mark.");
        var manage = commands.Single(item => Equals(item.Header, "_Manage"));
        new MenuItemAutomationPeer(manage).Invoke();
        await WaitFor(() => windows.Manage is not null && menu.PendingManage.IsCompleted && flyout.Current is null,
            "The tray menu did not open Manage and dismiss.");
    }

    private static async Task CheckDelayedMenuAsync(NotificationArea icon, TaskCompletionSource firstReply)
    {
        var flyout = icon.Flyout;
        var firstClick = Stopwatch.StartNew();
        DemoCapture.ActivateTray(icon, 100, 100, keyboard: false);
        await DemoCapture.PresenterAsync(flyout);
        Console.WriteLine($"First notification-area menu visible in {firstClick.ElapsedMilliseconds} ms.");
        var popup = flyout.Current!;
        var commands = popup.Items.OfType<MenuItem>().ToArray();
        var automatic = commands.Single(item => item.ToggleType == MenuItemToggleType.CheckBox);
        var update = commands.Single(item => item.Name == "Update");
        Require(commands.Count(item => item.Name is "Manage" or "About" or "Exit" && item.IsEnabled) == 3 && !automatic.IsEnabled && !update.IsEnabled,
            "The menu must allow local actions without guessing the service's auto-update setting.");
        flyout.Dismiss();
        await WaitFor(() => flyout.Current is null, "A pending refresh prevented dismissal.");
        DemoCapture.ActivateTray(icon, 100, 100, keyboard: true);
        await DemoCapture.PresenterAsync(flyout);
        firstReply.SetResult();
        await WaitFor(() => automatic.IsEnabled && update.IsEnabled && Equals(update.Header, "_Update to v99.0.0"),
            "The open menu did not reflect the service reply.");
    }

    internal static void Invoke(Button button) => new ButtonAutomationPeer(button).Invoke();

    internal static T Field<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(element => element.Name == name);

    internal static async Task WaitFor(Func<bool> ready, string error)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready() && !limit.IsCancellationRequested) await Task.Delay(20);
        Require(ready(), error);
    }

    internal static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}

internal static class DemoPlacement
{
    internal static void CheckButtons(Window dialog, params string[] names)
    {
        try
        {
            dialog.Show();
            foreach (var name in names)
            {
                var button = dialog.GetControl<Button>(name);
                var label = button.GetVisualDescendants().OfType<TextBlock>().Single(t => Equals(t.Text, button.Content));
                var line = label.TextLayout.TextLines.Single();
                var center = label.TranslatePoint(new Point(line.Start + line.Width / 2, 0), button);
                Require(center is { } p && Math.Abs(p.X - button.Bounds.Width / 2) <= 1,
                    $"The {button.Content} label is not centered: {center?.X} in a button of width {button.Bounds.Width}.");
            }
        }
        finally { dialog.Close(); }
    }

    internal static void CheckConstrainedWindow()
    {
        var layout = new TrayLayoutFile(null, Console.WriteLine);
        CheckFrame(layout, restore: false);
        CheckFrame(layout, restore: true);
    }

    private static void CheckFrame(TrayLayoutFile layout, bool restore)
    {
        var window = Ui.Load<Window>("Tray/TrayManageDialog");
        try
        {
            var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary!;
            var area = screen.WorkingArea;
            // Exercise the small-display case without changing the user's desktop resolution.
            TrayWindowHost.Prepare(window, area.Width * 2, area.Height * 2, resizable: true);
            if (restore) layout.Save(new(area.X, area.Y, area.Width, area.Height, Maximized: false, Split: 0.5));
            new TrayPlacement(layout, window).Attach();
            window.Show();
            var frame = TrayFrame.Bounds(window);
            Require(area.Contains(frame), $"Manage frame {frame} exceeds {area} (restored: {restore}).");
        }
        finally { window.Close(); }
    }
}

internal sealed class DemoManage(TrayManageDialog view, TrayMenu menu)
{
    private TabStrip Tabs => view.Window.GetControl<TabStrip>("Tabs");
    private ItemsControl Cloud => view.Catalog.Tunnels;
    private ItemsControl Mappings => view.Mappings;
    private LocalMappingStatus MappingAt(int index) => ((MappingRow)Mappings.Items[index]!).Mapping;

    private async Task CheckCatalogAsync()
    {
        Require(view.Window.GetControl<TextBlock>("SignIn").Text == "Signed in as demo-user", "Missing the signed-in relay account.");
        Require(Tabs is { ItemCount: 2, SelectedIndex: 0 } && !Elements(Tabs).OfType<Button>().Any(b => b.Name == "CloseTab"),
            "Tunnels and Servers must be fixed tabs.");
        Require(!Elements(view.Catalog.Root).OfType<Expander>().Any(), "Browser CLI helpers must not appear in Manage.");
        await WaitFor(() => HasLabel(DemoCatalog.Web, "This PC") && HasLabel("demo/demo-api", "Remote") &&
            HasLabel("demo/sandbox", "Offline - last known ports"),
            "Host ownership should distinguish a local host from a client and an offline allocation.");
        Require(Elements(Cloud).OfType<TextBlock>().Any(t => t is { DataContext: PortChoice { Number: 22 }, IsEffectivelyVisible: true }
            && t.Text?.EndsWith(" MB", StringComparison.Ordinal) == true), "Missing per-port desktop traffic.");
        Require(!PortButton("demo/sandbox", 12345).IsEnabled && !PortButton("demo/sandbox", 12345, "View").IsVisible,
            "A historical traffic counter offered an offline connection.");
        CheckIcon(DisconnectButton(0), "Disconnect Host demo/atlas-web:8080");
    }

    internal async Task CheckMappingsAsync()
    {
        await CheckCatalogAsync();
        var dialog = await OpenEditorAsync(PortButton(DemoCatalog.Web, 8080));
        var listener = Field<TextBox>(dialog, "LocalPort");
        Require(listener.Text == "8080", "A connection should default to the published port.");
        listener.Text = "65536";
        await WaitFor(() => !Primary(dialog).IsEnabled, "Invalid local listener accepted.");
        listener.Text = "5000";
        await ChangeAsync(Primary(dialog));
        Require(Mappings.Items.Count == 4 && MappingAt(3) is
            { Host: false, Tunnel: DemoCatalog.Web, TunnelPort: 8080, LocalPort: 5000 }, "Wrong client mapping.");
        Require(!PortButton(DemoCatalog.Web, 8080).IsEnabled, "A second client can map the same port.");
        await CheckTabsAsync();
        await ChangeAsync(DisconnectButton(0));
        Require(Mappings.Items.Count == 3 && MappingAt(2) is
            { Host: false, Tunnel: DemoCatalog.Web, TunnelPort: 8080 }, "Removing the host must leave its client mapping alone.");
        Require(FindTunnel(DemoCatalog.Web).Ports.Length == 0, "Unhost left the port published.");
        await ChangeAsync(DisconnectButton(2));
        Require(Mappings.Items.Count == 2, "Disconnect did not refresh the table.");
    }

    private async Task CheckTabsAsync()
    {
        var open = PortButton(DemoCatalog.Web, 8080, "View");
        Invoke(open);
        await WaitFor(() => Tabs.SelectedIndex == 2 && !Cloud.IsEffectivelyVisible, "The viewer did not open beside the local connection.");
        var close = DemoViewerTabs.CloseButton(Tabs);
        CheckIcon(close, "Close demo/atlas-web:8080");
        Tabs.SelectedIndex = 0;
        Invoke(open);
        await WaitFor(() => Tabs.SelectedIndex == 3, "Opening the same port replaced an existing viewer.");
        var other = Tabs.SelectedItem;
        Invoke(close);
        await WaitFor(() => Tabs.ItemCount == 3 && Tabs.SelectedItem == other, "Closing a background tab changed the active viewer.");
        Tabs.SelectedIndex = 0;
    }

    private static void CheckIcon(Button button, string label)
    {
        Require(button.Content is PathIcon { Data: not null } && AutomationProperties.GetName(button) == label && Equals(ToolTip.GetTip(button), label),
            $"Expected a labeled icon and tooltip for {label}.");
    }

    private TunnelRow FindTunnel(string name) => Cloud.Items.Cast<TunnelRow>().Single(row => row.Name == name);

    private bool HasLabel(string name, string text) => Elements(Cloud).OfType<TextBlock>()
        .Any(t => t.DataContext is TunnelRow row && row.Name == name && t.Text == text);

    private Button PortButton(string name, int port, string action = "Port") => Elements(Cloud).OfType<Button>()
        .Single(button => button.Name == action && button.DataContext is PortChoice p && p.Tunnel == name && p.Number == port);

    private Button DisconnectButton(int index) => Elements(Mappings).OfType<Button>()
        .Single(b => b.Name == "Disconnect" && b.DataContext == Mappings.Items[index]);

    internal async Task CaptureViewerAsync(string path, string viewer)
    {
        var (name, port) = viewer == "webview2" ? (DemoCatalog.Web, 8080) : ("demo/lab-tools", 22);
        await WaitFor(() => Elements(Cloud).OfType<Button>().Any(b => b.Name == "View" && b.IsEffectivelyVisible &&
            b.DataContext is PortChoice p && p.Tunnel == name && p.Number == port), "Viewer action was not ready.");
        var button = PortButton(name, port, "View");
        button.BringIntoView();
        Invoke(button);
        await WaitFor(() => Tabs.SelectedIndex == 2, "Viewer tab did not open.");
        var page = (UserControl)((TabStripItem)Tabs.SelectedItem!).Tag!;
        var output = Path.ChangeExtension(path, viewer + ".png");
        var surface = await DemoViewerCapture.SaveViewerAsync(view.Window, page, output);
        await DemoViewerTabs.CheckSessionAsync(view.Window, Tabs, surface, output);
    }

    internal async Task CheckHostingAsync()
    {
        await RegisterLabAsync();
        var create = await OpenEditorAsync(view.Catalog.CreateTunnel);
        Field<ComboBox>(create, "Server").SelectedItem = "lab";
        Field<TextBox>(create, "TunnelName").Text = "work";
        await ChangeAsync(Primary(create));
        var reserved = FindTunnel("lab/work");
        Require(reserved is { Online: false, Ports.Length: 0 }, "Create published a port.");
        foreach (var mode in new[] { "Port", "App", "SSH" })
            await StartHostAsync(mode);
        var updated = FindTunnel("lab/work");
        Require(updated.Ports.Select(p => p.Number).ToArray() is [8022, 8080, 9022], "Adding a host lost another port.");
    }

    private async Task RegisterLabAsync()
    {
        Tabs.SelectedIndex = 1;
        var add = await OpenEditorAsync(view.Window.GetControl<Button>("AddServer"));
        Field<TextBox>(add, "Alias").Text = "lab";
        var address = Field<TextBox>(add, "Origin");
        address.Text = "http://example.invalid";
        Invoke(Primary(add));
        await WaitFor(() => Field<TextBlock>(add, "Error").IsVisible, "Accepted an insecure server.");
        address.Text = "https://example.invalid";
        await ChangeAsync(Primary(add));
        var servers = view.Window.GetControl<StackPanel>("Registered");
        foreach (var account in new[] { "lab-user", "demo-user" })
            Require(Elements(servers).OfType<TextBlock>().Any(text => text.Text?.EndsWith(account, StringComparison.Ordinal) == true),
                $"Missing the account for {account}.");
        Tabs.SelectedIndex = 0;
    }

    private async Task StartHostAsync(string mode)
    {
        var host = await HostEditorAsync();
        await SelectModeAsync(host, mode);
        var port = Field<TextBox>(host, "TunnelPort");
        port.Text = "0";
        await WaitFor(() => !Primary(host).IsEnabled, "Zero tunnel port permitted.");
        port.Text = mode switch { "Port" => "8080", "App" => "8022", _ => "9022" };
        if (mode == "Port") Field<TextBox>(host, "LocalPort").Text = "3000";
        if (mode == "App") await SpecifyProgramAsync(host);
        await ChangeAsync(Primary(host));
        var result = MappingAt(Mappings.Items.Count - 1);
        Require(result.Host && result.Tunnel == "lab/work" && result.LocalPort == (mode == "Port" ? 3000 : result.TunnelPort),
            "Wrong host name or local port.");
        Require(result.Kind == (mode switch { "App" => "host-app", "SSH" => "host-ssh", _ => null }), "Wrong host kind.");
    }

    private async Task<Window> HostEditorAsync()
    {
        var plus = Elements(Cloud).OfType<Button>().Single(b => b.Name == "Host" && Equals(b.DataContext, FindTunnel("lab/work")));
        CheckIcon(plus, "Host a port on lab/work");
        plus.BringIntoView();
        await WaitFor(() => plus.IsEffectivelyVisible, "Missing add-port action on this tunnel.");
        var prefilled = await OpenEditorAsync(plus);
        Require(Equals(Field<ComboBox>(prefilled, "Server").SelectedItem, "lab") && Field<TextBox>(prefilled, "TunnelName").Text == "work",
            "The inline plus lost the selected server or tunnel.");
        return prefilled;
    }

    internal async Task CheckRemovalAsync()
    {
        while (Mappings.Items.Count > 2) await ChangeAsync(DisconnectButton(2));
        Tabs.SelectedIndex = 1;
        var servers = view.Window.GetControl<Border>("ServerPanel");
        Require(servers.IsEffectivelyVisible && !Cloud.IsEffectivelyVisible, "Servers did not replace Tunnels.");
        Button Remove(string alias) => Elements(servers).OfType<Button>().Single(b => Equals(b.Tag, alias));
        Require(!Remove("demo").IsEnabled, "A server with local mappings can be removed.");
        var remove = Remove("lab");
        CheckIcon(remove, "Remove server lab");
        Invoke(remove);
        var flyout = (Flyout)remove.Flyout!;
        await WaitFor(() => flyout.IsOpen, "Removing a server did not ask for confirmation.");
        var confirm = ((StackPanel)flyout.Content!).Children.OfType<Button>().Single();
        await ChangeAsync(confirm);
        Tabs.SelectedIndex = 0;
        Require(Cloud.Items.Cast<TunnelRow>().All(row => row.Name.StartsWith("demo/", StringComparison.Ordinal))
            && Mappings.Items.Count == 2, "Removing a server left stale tunnels or affected another server.");
    }

    internal async Task CheckLogoutAsync()
    {
        await RegisterLabAsync();
        var logout = view.Window.GetControl<Button>("Logout");
        var confirmation = await OpenEditorAsync(logout);
        Invoke(Field<Button>(confirmation, "Cancel"));
        await WaitFor(() => view.Editor is null, "Sign-out confirmation did not close.");
        Require(logout.IsEffectivelyVisible && Mappings.Items.Count == 2 && Cloud.Items.Count > 0, "Cancel signed the user out.");
        await ChangeAsync(Primary(await OpenEditorAsync(logout)));
        Require(!logout.IsVisible && Mappings.Items.Count == 0 && Cloud.Items.Count == 0 && !view.Catalog.CreateTunnel.IsEnabled,
            "Sign out did not clear local mappings and signed-in catalog actions.");
        Tabs.SelectedIndex = 1;
        var servers = view.Window.GetControl<StackPanel>("Registered");
        var signIns = Elements(servers).OfType<Button>().Where(b => Equals(b.Content, "Sign in")).ToArray();
        Require(signIns.Length == 2, "Sign out must forget both grants but keep both registrations.");
        await ChangeAsync(signIns[0]);
        Require(view.Window.GetControl<TextBlock>("SignIn").Text == "Signed in as demo-user" && Mappings.Items.Count == 0,
            "Signing back in restored a forgotten mapping or the wrong account.");
        Tabs.SelectedIndex = 0;
    }

    private static async Task SelectModeAsync(Window host, string mode)
    {
        var selector = Field<ComboBox>(host, "HostType");
        void Select(string text) => selector.SelectedItem = selector.Items.Cast<ComboBoxItem>().Single(item => Equals(item.Content, text));
        if (mode == "SSH") Select("App");
        Select(mode);
        var local = Field<TextBox>(host, "LocalPort");
        var expected = mode == "Port" ? "Local target port" : "Local SSH port";
        await WaitFor(() => AutomationProperties.GetName(local) == expected, $"Wrong local port role for {mode}.");
        if (mode == "SSH")
        {
            var fields = Elements(host).OfType<TextBox>();
            Require(!fields.Any(box => box.Name == "Executable" && box.IsEffectivelyVisible), "App fields stayed visible for SSH.");
            Require(Elements(host).OfType<TextBlock>().Any(block => block.Text?.Contains("full shell", StringComparison.Ordinal) == true),
                "SSH access warning missing after switching from App.");
        }
    }

    private static async Task SpecifyProgramAsync(Window host)
    {
        var program = Field<TextBox>(host, "Executable");
        await WaitFor(() => program.IsEffectivelyVisible && !Primary(host).IsEnabled, "Missing app accepted.");
        program.Text = @"C:\Demo Tools\sample.exe";
        Field<TextBox>(host, "Arguments").Text = "--label \"two words\"";
    }

    private async Task<Window> OpenEditorAsync(Button button)
    {
        await WaitFor(() => button.IsEnabled && view.Editor is null, "Editor unavailable: " + button.Name);
        Invoke(button);
        await WaitFor(() => view.Editor is { IsVisible: true } dialog && Elements(dialog).OfType<Button>().Any(b => b.Name == "PrimaryButton"),
            "Expected a connection or management dialog.");
        return view.Editor!;
    }

    private static Button Primary(Window dialog) => Field<Button>(dialog, "PrimaryButton");

    private static IEnumerable<Visual> Elements(Visual root) => root.GetVisualDescendants();

    private async Task ChangeAsync(Button button)
    {
        // Refresh updates the list before the command finishes. Don't race the next click
        // against the previous operation, which the tray deliberately coalesces.
        await WaitFor(() => button.IsEnabled && menu.CanOpenManage, "Expected an enabled " + button.Content);
        var previous = menu.PendingChange;
        Invoke(button);
        await WaitFor(() => menu.PendingChange != previous, "The tray did not submit " + button.Name);
        Require(await menu.PendingChange.WaitAsync(TimeSpan.FromSeconds(10)), "Demo action failed.");
        await WaitFor(() => menu.CanOpenManage, "The updated catalog did not load.");
        await Dispatcher.UIThread.InvokeAsync(() => view.Window.UpdateLayout(), DispatcherPriority.Loaded);
    }

}

internal static partial class DemoTheme
{
    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);

    internal static async Task CheckAsync(Window window, NotificationArea icon)
    {
        var app = Application.Current!;
        var contrast = app.PlatformSettings!.GetColorValues().ContrastPreference == ColorContrastPreference.High;
        var hwnd = TrayWindowHost.Handle(window);
        var corner = window.Position;
        var flyout = icon.Flyout;
        DemoCapture.ActivateTray(icon, corner.X + 100, corner.Y + 100, keyboard: true);
        var presenter = await DemoCapture.PresenterAsync(flyout);
        try
        {
            foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                app.RequestedThemeVariant = theme;
                await ExpectThemeAsync(hwnd, window, presenter, theme, contrast);
            }
        }
        finally { app.RequestedThemeVariant = ThemeVariant.Default; flyout.Dismiss(); }
    }

    private static async Task ExpectThemeAsync(nint hwnd, Window root, ContextMenu presenter, ThemeVariant theme, bool contrast)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        int dark;
        do
        {
            var supported = TrayWindowHost.CheckCaptionResult(DwmGetWindowAttribute(hwnd, 20, out dark, sizeof(int)));
            if ((!supported || (dark != 0) == (!contrast && theme == ThemeVariant.Dark)) &&
                (contrast || (root.ActualThemeVariant == theme && presenter.ActualThemeVariant == theme))) return;
            await Task.Delay(20);
        } while (!limit.IsCancellationRequested);
        throw new InvalidOperationException($"Expected {theme}: window={root.ActualThemeVariant}, DWM dark={dark}, menu={presenter.ActualThemeVariant}, high contrast={contrast}.");
    }
}
