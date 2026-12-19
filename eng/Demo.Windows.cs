using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DevTunnelSvc.Platform;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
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
            using var tray = new DevTunnelSvc.Platform.TrayIcon(pipe, Console.WriteLine, queries, stopped.SetResult,
                "DevTunnelSvc Demo", StartUpdate, ShellIconData.TryShowToast, (_, _) => Task.FromResult(new DevTunnelSvc.Auth.GitHubCredential("demo-only")),
                new DemoViewer(args).Create, LayoutDirectory(args), (icon, actions, windows) =>
                {
                    if (args is not ["--test"]) icon.Show();
                    Dispatcher.UIThread.Post(async () =>
                    {
                        try { await DemoUI.OpenAsync(args, actions, windows, icon, firstReply, lifetime.Token); }
                        catch (Exception ex)
                        {
                            stopped.TrySetResult(ex);
                            await actions.SelectAsync(TrayMenu.Command.Exit, CancellationToken.None);
                        }
                    });
                });
            var failure = await stopped.Task;
            if (failure is not null) throw new InvalidOperationException("Demo tray failed.", failure);
            return 0;
        }
        finally { await lifetime.CancelAsync(); await server; }
    }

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
    private readonly Dictionary<string, (string Origin, bool SignedIn)> servers = empty ? [] : new() { ["demo"] = ("https://demo.invalid/", true) };
    private readonly List<LocalMappingStatus> mappings = empty ? [] : [new(true, Web, 8080, 3000, "Connected"),
        new(false, Api, 443, 5443, "Connected"), new(false, Tools, 22, 8422, "Restoring")];
    // The desktop query pipe reads a snapshot independently of the serialized control pipe.
    private volatile TunnelSummary[] cloud = empty ? [] : [Tunnel(Web, 2, 8080), Tunnel(Api, 1, 443, 8443),
        Tunnel(Tools, 0, 22, 3000), Tunnel("demo/sandbox", 0)];

    private static TunnelSummary Tunnel(string name, ulong clients, params int[] ports) => ports.Length == 0
        ? new(name, 0, 0, new DateTime(2027, 3, 15, 14, 30, 0, DateTimeKind.Utc), [])
        : new(name, 1, clients, null, ports);

    internal TunnelListing List() => new(cloud);

    internal string Execute(Request request) => request.Command switch
    {
        LocalStatus.Command => Status(),
        "relay-add" => Add(request),
        "relay-origin" => servers[request.Server!].Origin,
        "relay-login" => SignIn(request),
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
        var notice = new TrayDialogContent("DevTunnelSvc Demo Update", UpdateHandoff.Question("1.0.0", tag) + "\n\nDemo only: no files or services will be changed.");
        if (!await TrayDialog.PromptAsync(notice, "Install", CancellationToken.None)) return 0;
        var result = outcome == "update-error"
            ? new TrayDialogContent("DevTunnelSvc Demo Update Error", "Demo: install failed checksum verification.\nThe simulated service was restarted.", true)
            : new(notice.Title, $"Demo: installed {tag} and restarted the simulated service.");
        await TrayDialog.PromptAsync(result, null, CancellationToken.None);
        return 0;
    }

}

internal sealed class DemoViewer(string[] args)
{
    internal Window Create(Uri link, Action<Window> show)
    {
        if (args is ["--test"])
        {
            Require(link.AbsoluteUri == "https://demo.invalid/connect?name=atlas-web&port=8080&desktop=1",
                "The viewer must use the selected relay and published port, not the listener.");
            return new TrayDialog(new("Viewer", "Simulated connection")).Window;
        }
        if (args is ["--viewers", var origin, ..])
        {
            var page = new Uri(new Uri(origin), link.PathAndQuery);
            var session = args.Length == 6 ? args[3] : Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var profile = Path.Combine(AppContext.BaseDirectory, "demo-viewer", session);
            return new TrayViewer(page, profile, show).CreateWindow(page);
        }
        return new TrayDialog(new("DevTunnelSvc Demo", "Run dotnet eng\\demo-browser.cs --windows for interactive viewer samples.")).Window;
    }

    internal static async Task CheckLicensesAsync(Window window, TrayWindows windows)
    {
        var web = (NativeWebView)window.GetControl<ContentControl>("Page").Content!;
        await web.InvokeScript("document.querySelector('#licenses').click()");
        await WaitFor(() => windows.Viewers.Count == 2, "Licenses did not open in a separate viewer window.");
        windows.Viewers.Single(w => w != window).Close();
        Require(await web.InvokeScript("document.body.hasAttribute('data-ready')") == "true", "Licenses replaced the live viewer.");
    }
}

internal static class DemoUI
{
    internal static async Task OpenAsync(string[] args, TrayMenu menu, TrayWindows windows, NotificationArea icon, TaskCompletionSource? firstReply, CancellationToken ct)
    {
        if (firstReply is not null) await OpenFromTrayMenu(menu, windows, icon, firstReply);
        else await menu.SelectAsync(TrayMenu.Command.Manage, ct);
        var view = windows.Manage ?? throw new InvalidOperationException("No Manage window.");
        view.Window.Title = "DevTunnelSvc Demo - synthetic tunnels";
        if (args is [] or ["--scenario", _] or ["--viewers", _]) return;
        if (args is [.., "--capture", var path])
        {
            if (args is not ["--viewers", _, "terminal", ..])
            {
                await DemoCapture.SaveAsync(view.Window, path);
                await DemoCapture.SaveTrayAsync(icon, view.Window, path);
            }
            if (args is ["--viewers", _, var viewer, _, ..]) await new DemoManage(view, menu, windows).CaptureViewerAsync(path, viewer);
        }
        else
        {
            await DemoTheme.CheckAsync(view.Window, icon);
            view.Refresh(new LocalStatus(SignedIn: false, []));
            Require(!view.Catalog.CreateTunnel.IsEnabled, "Signed-out Manage must not offer to reserve a tunnel.");
            await menu.SelectAsync(TrayMenu.Command.Manage, ct);
            Require(view.Catalog.CreateTunnel.IsEnabled, "Refreshing the signed-in server list did not enable creation.");
            var manage = new DemoManage(view, menu, windows);
            await manage.CheckMappingsAsync();
            await manage.CheckHostingAsync();
            await manage.CheckRemovalAsync();
            await CheckReopenAsync(view, menu, windows, icon);
            DemoPlacement.CheckConstrainedWindow();
            await CheckMenu(menu, icon, ct);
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
        var viewer = windows.Viewers.Single();
        Require(viewer.IsVisible, "Manage closed an independent viewer.");
        viewer.Close();
        await WaitFor(() => windows.Viewers.Count == 0, "The tray retained a closed viewer.");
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

    private static async Task CheckMenu(TrayMenu menu, NotificationArea icon, CancellationToken ct)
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
    }

    internal static void Invoke(Button button) => new ButtonAutomationPeer(button).Invoke();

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

internal sealed class DemoManage(TrayManageDialog view, TrayMenu menu, TrayWindows windows)
{
    private ItemsControl Cloud => view.Catalog.Tunnels;
    private ItemsControl Mappings => view.Mappings;
    private LocalMappingStatus MappingAt(int index) => ((MappingRow)Mappings.Items[index]!).Mapping;

    internal async Task CheckMappingsAsync()
    {
        await WaitFor(() => HasLabel(DemoCatalog.Web, "This PC") && HasLabel("demo/demo-api", "Remote") && HasLabel("demo/sandbox", "Offline"),
            "Host ownership should distinguish a local host from a client and an offline allocation.");
        CheckIcon(DisconnectButton(0), "Disconnect Host demo/atlas-web:8080");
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
        Invoke(PortButton(DemoCatalog.Web, 8080, "View"));
        await WaitFor(() => windows.Viewers.Count == 1, "The viewer was not available beside the local connection.");
        await ChangeAsync(DisconnectButton(0));
        Require(Mappings.Items.Count == 3 && MappingAt(2) is
            { Host: false, Tunnel: DemoCatalog.Web, TunnelPort: 8080 }, "Removing the host must leave its client mapping alone.");
        Require(FindTunnel(DemoCatalog.Web).Ports.Length == 0, "Unhost left the port published.");
        await ChangeAsync(DisconnectButton(2));
        Require(Mappings.Items.Count == 2, "Disconnect did not refresh the table.");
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
        var (name, port) = viewer == "gecko" ? (DemoCatalog.Web, 8080) : ("demo/lab-tools", 22);
        await WaitFor(() => Elements(Cloud).OfType<Button>().Any(b => b.Name == "View" && b.IsEffectivelyVisible &&
            b.DataContext is PortChoice p && p.Tunnel == name && p.Number == port), "Viewer action was not ready.");
        var button = PortButton(name, port, "View");
        button.BringIntoView();
        Invoke(button);
        await WaitFor(() => windows.Viewers.Count == 1, "Viewer did not open.");
        var window = windows.Viewers.Single();
        try
        {
            await DemoCapture.SaveViewerAsync(window, Path.ChangeExtension(path, viewer + ".png"));
            await DemoViewer.CheckLicensesAsync(window, windows);
            view.Window.Close();
            Require(window.IsVisible, "Closing Manage ended the active viewer.");
            Require(window.ShowInTaskbar && window.CanMinimize, "The independent viewer is not reachable from the taskbar.");
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    internal async Task CheckHostingAsync()
    {
        var add = await OpenEditorAsync(view.Servers);
        Field<TextBox>(add, "Alias").Text = "lab";
        var address = Field<TextBox>(add, "Origin");
        address.Text = "http://example.invalid";
        Invoke(Primary(add));
        await WaitFor(() => Field<TextBlock>(add, "Error").IsVisible, "Accepted an insecure server.");
        address.Text = "https://example.invalid";
        await ChangeAsync(Primary(add));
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
        var servers = await OpenEditorAsync(view.Servers);
        Button Remove(string alias) => Elements(servers).OfType<Button>().Single(b => Equals(b.Tag, alias));
        Require(!Remove("demo").IsEnabled, "A server with local mappings can be removed.");
        var remove = Remove("lab");
        CheckIcon(remove, "Remove server lab");
        Invoke(remove);
        var flyout = (Flyout)remove.Flyout!;
        await WaitFor(() => flyout.IsOpen, "Removing a server did not ask for confirmation.");
        var confirm = ((StackPanel)flyout.Content!).Children.OfType<Button>().Single();
        await ChangeAsync(confirm);
        Require(Cloud.Items.Cast<TunnelRow>().All(row => row.Name.StartsWith("demo/", StringComparison.Ordinal))
            && Mappings.Items.Count == 2, "Removing a server left stale tunnels or affected another server.");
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
    private static T Field<T>(Window dialog, string name) where T : Control =>
        Elements(dialog).OfType<T>().Single(element => element.Name == name);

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
