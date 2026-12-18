using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using DevTunnelSvc.Platform;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Updates;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static DemoUI;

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
                LayoutDirectory(args), (icon, actions, windows) =>
                {
                    if (args is not ["--test"]) icon.Show();
                    DispatcherQueue.GetForCurrentThread().TryEnqueue(async () =>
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

internal static class DemoUI
{
    internal static async Task OpenAsync(string[] args, TrayMenu menu, TrayWindows windows, NotificationArea icon, TaskCompletionSource? firstReply, CancellationToken ct)
    {
        if (firstReply is not null) await OpenFromTrayMenu(menu, windows, icon, firstReply);
        else await menu.SelectAsync(TrayMenu.Command.Manage, ct);
        var view = windows.Manage ?? throw new InvalidOperationException("No Manage window.");
        view.Title = "DevTunnelSvc Demo - synthetic tunnels";
        if (args is [] or ["--scenario", _]) return;
        if (args is ["--capture", var path])
        {
            await DemoCapture.SaveAsync(view, path);
            await DemoCapture.SaveTrayAsync(icon, view, path);
        }
        else
        {
            await DemoTheme.CheckAsync(view, icon);
            var manage = new DemoManage(view, menu);
            await manage.CheckMappingsAsync();
            await manage.CheckHostingAsync();
            await manage.CheckRemovalAsync();
            await CheckReopenAsync(view, menu, windows, icon);
            await CheckMenu(menu, icon, ct);
            Console.WriteLine("Isolated WinUI tray passed.");
        }
        await menu.SelectAsync(TrayMenu.Command.Exit, ct);
    }

    private static async Task CheckReopenAsync(TrayManageDialog view, TrayMenu menu, TrayWindows windows, NotificationArea icon)
    {
        var app = view.AppWindow;
        var position = app.Position;
        var size = app.Size;
        app.MoveAndResize(new(position.X + 12, position.Y + 12, size.Width - 24, size.Height - 24));
        await WaitFor(() => app.Size.Width != size.Width, "Manage did not resize.");
        var saved = (app.Position, app.Size);
        view.Close();
        await WaitFor(() => windows.Manage is null, "Manage did not close.");
        DemoCapture.DoubleClick(icon);
        await WaitFor(() => windows.Manage is not null && menu.CanOpenManage, "Double-click did not open Manage.");
        var reopened = windows.Manage!;
        Require(reopened.Title.Contains("Demo", StringComparison.Ordinal) && icon.Flyout.Current is null, "Double-click opened the wrong UI.");
        Require(saved.Equals((reopened.AppWindow.Position, reopened.AppWindow.Size)), "Manage forgot its window bounds.");
    }

    private static async Task OpenFromTrayMenu(TrayMenu menu, TrayWindows windows, NotificationArea icon, TaskCompletionSource firstReply)
    {
        var flyout = icon.Flyout;
        await CheckDelayedMenuAsync(icon, firstReply);
        var popup = flyout.Current!;
        Require(popup.ReadLocalValue(MenuFlyout.MenuFlyoutPresenterStyleProperty) == DependencyProperty.UnsetValue,
            "The tray menu overrides WinUI's default presenter style.");
        var commands = popup.Items.OfType<MenuFlyoutItem>().ToArray();
        Require(commands.All(item => item.Icon is not null), "A tray command is missing its icon.");
        var manage = commands.Single(item => item.Text == "Manage");
        Invoke(new MenuFlyoutItemAutomationPeer(manage));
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
        var commands = popup.Items.OfType<MenuFlyoutItem>().ToArray();
        var automatic = popup.Items.OfType<ToggleMenuFlyoutItem>().Single();
        var update = commands.Single(item => item.AccessKey == "U");
        Require(commands.Where(item => item.Text is "Manage" or "About" or "Exit").All(item => item.IsEnabled) && !automatic.IsEnabled && !update.IsEnabled,
            "The menu must allow local actions without guessing the service's auto-update setting.");
        flyout.Dismiss();
        await WaitFor(() => flyout.Current is null, "A pending refresh prevented dismissal.");
        DemoCapture.ActivateTray(icon, 100, 100, keyboard: true);
        await DemoCapture.PresenterAsync(flyout);
        firstReply.SetResult();
        await WaitFor(() => automatic.IsEnabled && update.IsEnabled && update.Text == "Update to v99.0.0",
            "The open menu did not reflect the service reply.");
    }

    private static async Task CheckMenu(TrayMenu menu, NotificationArea icon, CancellationToken ct)
    {
        await menu.ConfigureAutoUpdateAsync(true, (question, _) => Task.FromResult(question == AutoUpdateConsent.Question), ct);
        DemoCapture.ActivateTray(icon, 100, 100, keyboard: true);
        await DemoCapture.PresenterAsync(icon.Flyout);
        var automatic = icon.Flyout.Menu.Items.OfType<ToggleMenuFlyoutItem>().Single();
        await WaitFor(() => automatic.IsEnabled && automatic.IsChecked, "Menu consent state missing on reopen.");
        icon.Flyout.Dismiss();
        await menu.ConfigureAutoUpdateAsync(false, (_, _) => throw new InvalidOperationException("Opt-out prompted."), ct);
        await menu.RefreshAsync(ct);
        await menu.SelectAsync(TrayMenu.Command.About, ct);
        var dialog = new TrayDialog(new("Demo confirmation", "Keep current settings?"), "Enable");
        var cancel = (Button)((FrameworkElement)dialog.Content).FindName("Dismiss");
        Require((string)cancel.Content == "Cancel" && !menu.AutoUpdateEnabled, "Incorrect default dismissal.");
        dialog.Close();
        using var stop = new CancellationTokenSource();
        var consent = TrayDialog.PromptAsync(new("Demo Auto-update", AutoUpdateConsent.Question), "Enable", stop.Token);
        await stop.CancelAsync();
        Require(!await consent, "Closing a consent prompt must not opt in.");
    }

    internal static void Invoke(AutomationPeer peer) => ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();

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

internal sealed class DemoManage(TrayManageDialog view, TrayMenu menu)
{
    private FrameworkElement Root => (FrameworkElement)view.Content;
    private ListView Cloud => (ListView)Root.FindName("Tunnels");
    private ListView Mappings => (ListView)Root.FindName("Mappings");

    internal async Task CheckMappingsAsync()
    {
        Require(HasLabel(DemoCatalog.Web, "This PC") && HasLabel("demo/demo-api", "Remote") && HasLabel("demo/sandbox", "Offline"),
            "Host ownership should distinguish a local host from a client and an offline allocation.");
        var dialog = await OpenEditorAsync(PortButton(DemoCatalog.Web, 8080));
        var listener = Field<TextBox>(dialog, "LocalPort");
        Require(listener.Text == "8080", "A connection should default to the published port.");
        listener.Text = "65536";
        await WaitFor(() => !dialog.IsPrimaryButtonEnabled, "Invalid local listener accepted.");
        listener.Text = "5000";
        await ChangeAsync(Primary(dialog));
        Require(Mappings.Items.Count == 4 && ((ListViewItem)Mappings.Items[3]).Tag is LocalMappingStatus
            { Host: false, Tunnel: DemoCatalog.Web, TunnelPort: 8080, LocalPort: 5000 }, "Wrong client mapping.");
        Require(!PortButton(DemoCatalog.Web, 8080).IsEnabled, "A second client can map the same port.");
        await ChangeAsync(DisconnectButton(0));
        Require(Mappings.Items.Count == 3 && ((ListViewItem)Mappings.Items[2]).Tag is LocalMappingStatus
            { Host: false, Tunnel: DemoCatalog.Web, TunnelPort: 8080 }, "Removing the host must leave its client mapping alone.");
        Require(FindTunnel(DemoCatalog.Web).Tag is TunnelSummary { TunnelPorts.Count: 0 }, "Unhost left the port published.");
        await ChangeAsync(DisconnectButton(2));
        Require(Mappings.Items.Count == 2, "Disconnect did not refresh the table.");
    }

    private ListViewItem FindTunnel(string name) => Cloud.Items.Cast<ListViewItem>().Single(row => ((TunnelSummary)row.Tag).Tunnel == name);

    private bool HasLabel(string name, string text) => ((Grid)FindTunnel(name).Content).Children.OfType<TextBlock>().Any(t => t.Text == text);

    private Button PortButton(string name, int? port) =>
        ((Grid)FindTunnel(name).Content).Children.OfType<VariableSizedWrapGrid>().Single()
            .Children.OfType<Button>().Single(button => Equals(button.Tag, port));

    private Button DisconnectButton(int index) =>
        ((Grid)((ListViewItem)Mappings.Items[index]).Content).Children.OfType<Button>().SingleOrDefault()
        ?? throw new InvalidOperationException("Missing inline disconnect action.");

    internal async Task CheckHostingAsync()
    {
        var add = await OpenEditorAsync((Button)Root.FindName("Servers"));
        Field<TextBox>(add, "Alias").Text = "lab";
        var address = Field<TextBox>(add, "Origin");
        address.Text = "http://example.invalid";
        Invoke(new ButtonAutomationPeer(Primary(add)));
        await WaitFor(() => Elements(add).OfType<InfoBar>().Any(e => e.IsOpen), "Accepted an insecure server.");
        address.Text = "https://example.invalid";
        await ChangeAsync(Primary(add));
        var create = await OpenEditorAsync((Button)Root.FindName("CreateTunnel"));
        Field<ComboBox>(create, "Server").SelectedItem = "lab";
        Field<TextBox>(create, "TunnelName").Text = "work";
        await ChangeAsync(Primary(create));
        var reserved = FindTunnel("lab/work");
        Require(reserved.Tag is TunnelSummary { HostConnections: 0, TunnelPorts.Count: 0 }, "Create published a port.");
        foreach (var mode in new[] { "Port", "App", "SSH" })
            await StartHostAsync(mode);
        var updated = (TunnelSummary)FindTunnel("lab/work").Tag;
        Require(updated.TunnelPorts.Order().ToArray() is [8022, 8080, 9022], "Adding a host lost another port.");
    }

    private async Task StartHostAsync(string mode)
    {
        var host = await HostEditorAsync(mode);
        await SelectModeAsync(host, mode);
        var port = Field<TextBox>(host, "TunnelPort");
        port.Text = "0";
        await WaitFor(() => !host.IsPrimaryButtonEnabled, "Zero tunnel port permitted.");
        port.Text = mode switch { "Port" => "8080", "App" => "8022", _ => "9022" };
        if (mode == "Port") Field<TextBox>(host, "LocalPort").Text = "3000";
        if (mode == "App") await SpecifyProgramAsync(host);
        await ChangeAsync(Primary(host));
        var result = (LocalMappingStatus)Mappings.Items.Cast<ListViewItem>().Last().Tag;
        Require(result.Host && result.Tunnel == "lab/work" && result.LocalPort == (mode == "Port" ? 3000 : result.TunnelPort),
            "Wrong host name or local port.");
        Require(result.Kind == (mode switch { "App" => "host-app", "SSH" => "host-ssh", _ => null }), "Wrong host kind.");
    }

    private async Task<ContentDialog> HostEditorAsync(string mode)
    {
        if (mode == "Port")
        {
            var host = await OpenEditorAsync((Button)Root.FindName("NewHost"));
            Field<ComboBox>(host, "Server").SelectedItem = "lab";
            Field<TextBox>(host, "TunnelName").Text = "work";
            return host;
        }
        Cloud.ScrollIntoView(FindTunnel("lab/work"));
        var plus = PortButton("lab/work", null);
        await WaitFor(() => plus.IsLoaded, "Missing add-port action on an already hosted tunnel.");
        var prefilled = await OpenEditorAsync(plus);
        Require(Equals(Field<ComboBox>(prefilled, "Server").SelectedItem, "lab") && Field<TextBox>(prefilled, "TunnelName").Text == "work",
            "The inline plus lost the selected server or tunnel.");
        return prefilled;
    }

    internal async Task CheckRemovalAsync()
    {
        while (Mappings.Items.Count > 2) await ChangeAsync(DisconnectButton(2));
        var servers = await OpenEditorAsync((Button)Root.FindName("Servers"));
        Button Remove(string alias) => Elements(servers).OfType<Button>().Single(b => Equals(b.Tag, alias));
        Require(!Remove("demo").IsEnabled, "A server with local mappings can be removed.");
        var remove = Remove("lab");
        Invoke(new ButtonAutomationPeer(remove));
        var flyout = (Flyout)remove.Flyout;
        await WaitFor(() => flyout.IsOpen, "Removing a server did not ask for confirmation.");
        var confirm = ((StackPanel)flyout.Content).Children.OfType<Button>().Single();
        await ChangeAsync(confirm);
        Require(Cloud.Items.Cast<ListViewItem>().All(row => ((TunnelSummary)row.Tag).Tunnel.StartsWith("demo/", StringComparison.Ordinal))
            && Mappings.Items.Count == 2, "Removing a server left stale tunnels or affected another server.");
    }

    private static async Task SelectModeAsync(ContentDialog host, string mode)
    {
        var selector = Field<SelectorBar>(host, "HostType");
        void Select(string text) => selector.SelectedItem = selector.Items.Single(item => item.Text == text);
        if (mode == "SSH") Select("App");
        Select(mode);
        var local = Field<TextBox>(host, "LocalPort");
        var expected = mode == "Port" ? "Local target port" : "Local SSH port";
        await WaitFor(() => Equals(local.Header, expected), $"Wrong local port role for {mode}.");
        if (mode == "SSH")
        {
            var fields = Elements(host).OfType<TextBox>();
            Require(!fields.Any(box => box.Name == "Executable" && box.Visibility == Visibility.Visible), "App fields stayed visible for SSH.");
            Require(Elements(host).OfType<TextBlock>().Any(block => block.Text.Contains("full shell", StringComparison.Ordinal)),
                "SSH access warning missing after switching from App.");
        }
    }

    private static async Task SpecifyProgramAsync(ContentDialog host)
    {
        var program = Field<TextBox>(host, "Executable");
        await WaitFor(() => program.Visibility == Visibility.Visible && !host.IsPrimaryButtonEnabled, "Missing app accepted.");
        program.Text = @"C:\Demo Tools\sample.exe";
        Field<TextBox>(host, "Arguments").Text = "--label \"two words\"";
    }

    private async Task<ContentDialog> OpenEditorAsync(Button button)
    {
        await WaitFor(() => button.IsEnabled && view.Editor is null, "Editor unavailable: " + button.Name);
        Invoke(new ButtonAutomationPeer(button));
        await WaitFor(() => view.Editor is { IsLoaded: true } dialog && Elements(dialog).OfType<Button>().Any(b => b.Name == "PrimaryButton"),
            "Expected a connection or management dialog.");
        return view.Editor!;
    }

    private static Button Primary(ContentDialog dialog) => Field<Button>(dialog, "PrimaryButton");
    private static T Field<T>(ContentDialog dialog, string name) where T : FrameworkElement =>
        Elements(dialog).OfType<T>().Single(element => element.Name == name);

    private static IEnumerable<DependencyObject> Elements(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var item in Elements(child)) yield return item;
        }
    }

    private async Task ChangeAsync(Button button)
    {
        // Refresh updates the list before the command finishes. Don't race the next click
        // against the previous operation, which the tray deliberately coalesces.
        await WaitFor(() => button.IsEnabled && menu.CanOpenManage, "Expected an enabled " + button.Content);
        var previous = menu.PendingChange;
        Invoke(new ButtonAutomationPeer(button));
        await WaitFor(() => menu.PendingChange != previous, "The tray did not submit " + button.Name);
        Require(await menu.PendingChange.WaitAsync(TimeSpan.FromSeconds(10)), "Demo action failed.");
        await WaitFor(() => menu.CanOpenManage, "The updated catalog did not load.");
    }

}

internal static partial class DemoTheme
{
    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);

    internal static async Task CheckAsync(Window window, NotificationArea icon)
    {
        var root = (FrameworkElement)window.Content;
        var contrast = Microsoft.UI.System.ThemeSettings.CreateForWindowId(window.AppWindow.Id).HighContrast;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var corner = window.AppWindow.Position;
        var flyout = icon.Flyout;
        DemoCapture.ActivateTray(icon, corner.X + 100, corner.Y + 100, keyboard: true);
        var presenter = await DemoCapture.PresenterAsync(flyout);
        var anchor = flyout.Current!.Target;
        try
        {
            foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
            {
                root.RequestedTheme = anchor.RequestedTheme = theme;
                await ExpectThemeAsync(hwnd, root, presenter, theme, contrast);
            }
        }
        finally { root.RequestedTheme = anchor.RequestedTheme = ElementTheme.Default; flyout.Dismiss(); }
    }

    private static async Task ExpectThemeAsync(nint hwnd, FrameworkElement root, MenuFlyoutPresenter presenter, ElementTheme theme, bool contrast)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        int dark;
        do
        {
            var supported = TrayWindowHost.CheckCaptionResult(DwmGetWindowAttribute(hwnd, 20, out dark, sizeof(int)));
            if ((!supported || (dark != 0) == (!contrast && theme == ElementTheme.Dark)) &&
                (contrast || (root.ActualTheme == theme && presenter.ActualTheme == theme))) return;
            await Task.Delay(20);
        } while (!limit.IsCancellationRequested);
        throw new InvalidOperationException($"Expected {theme}: window={root.ActualTheme}, DWM dark={dark}, menu={presenter.ActualTheme}, high contrast={contrast}.");
    }
}
