using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Updates;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

if (args is ["--update-demo", var version, var outcome])
    return await TrayApplication.RunAsync(() => DemoUpdate.ShowUpdate(version, outcome));
if (!DemoOptions.Valid(args)) { Console.Error.WriteLine(DemoOptions.Usage); return 2; }
if (args is ["--test"] && WindowsBundle.IsPublished(Environment.ProcessPath!))
    throw new InvalidOperationException("A loose apphost must not be allowed to self-update.");
return await new DemoState(args is ["--scenario", var scenario] ? scenario : "normal").RunAsync(args);

internal sealed class DemoState(string scenario)
{
    internal const string Web = "relay/demo/atlas-web";
    private const string Api = "relay/demo/demo-api", Tools = "relay/demo/lab-tools";
    private readonly string pipe = $"DevTunnelSvc-demo-{Guid.NewGuid():N}";
    private readonly List<LocalMappingStatus> mappings = [new(true, Web, 8080, 3000, "Connected"), new(false, Api, 443, 5443, "Connected"),
        new(false, Tools, 22, 8422, "Restoring")];
    private static readonly TunnelSummary[] Cloud = [Tunnel(Web, 2, 443, 8080), Tunnel(Api, 1, 443, 8443), Tunnel(Tools, 0, 22, 3000)];
    private volatile bool autoUpdate;

    private static TunnelSummary Tunnel(string name, ulong clients, params int[] ports) =>
        new(name, 1, clients, new DateTime(2027, 3, 15, 14, 30, 0, DateTimeKind.Utc), ports);

    internal async Task<int> RunAsync(string[] args)
    {
        using var lifetime = new CancellationTokenSource();
        var local = new TrayQueries(() => autoUpdate, new ReleaseDiscovery(_ => Task.FromResult<ReleaseInfo?>(scenario == "current" ? null : new("v99.0.0", []))),
            _ => scenario == "offline" ? throw new IOException("Demo cloud is offline.") : Task.FromResult(new TunnelListing(Cloud)));
        var controls = ControlServer.RunAsync(pipe, Dispatch, TextWriter.Null, _ => { }, lifetime.Token);
        var server = DesktopQueries.ServeAsync(pipe, local, controls, TextWriter.Null, _ => { }, lifetime);
        var firstReply = args is ["--test"] ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var queries = await MenuQueriesAsync(firstReply, local.Releases, lifetime.Token);
            using var tray = new DevTunnelSvc.Platform.TrayIcon(pipe, Console.WriteLine, queries, stopped.SetResult,
                "DevTunnelSvc Demo", StartUpdate, ShellIconData.TryShowToast, (icon, actions, windows) =>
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
            case LocalStatus.Command:
                var signedIn = scenario != "signed-out";
                return Task.FromResult(JsonSerializer.Serialize(new LocalStatus(signedIn, signedIn ? [.. mappings] : []), StatusJson.Default.LocalStatus));
            case AutoUpdateConsent.Status: break;
            case AutoUpdateConsent.Enable: autoUpdate = true; break;
            case AutoUpdateConsent.Disable: autoUpdate = false; break;
            default: return Task.FromResult(ChangeMapping(request));
        }
        return Task.FromResult(autoUpdate ? AutoUpdateConsent.Enabled : AutoUpdateConsent.Disabled);
    }

    private string ChangeMapping(Request request)
    {
        if (request.Command == "connect")
        {
            if (mappings.Any(m => m.LocalPort == request.LocalPort)) throw new InvalidOperationException("Demo: local port is already in use.");
            mappings.Add(new(false, request.Tunnel!, request.TunnelPort, request.LocalPort, "Connected"));
            return "Demo connection added.";
        }
        if (request.Command == "disconnect-tunnel-port" && mappings.RemoveAll(m => !m.Host && m.Name == request.Tunnel) == 1)
            return "Demo connection removed.";
        throw new InvalidOperationException("Not a demo mapping operation.");
    }

    private Process StartUpdate(string tag) => Process.Start(new ProcessStartInfo(Environment.ProcessPath!, new[] { "--update-demo", tag, scenario })
    { CreateNoWindow = true }) ?? throw new InvalidOperationException("Demo updater did not start.");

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
        var root = (FrameworkElement)view.Content;
        var tunnels = (ListView)root.FindName("Tunnels");
        if (tunnels.Items.Count != 0)
        {
            tunnels.SelectedIndex = 0;
            ((ComboBox)root.FindName("Ports")).SelectedItem = 8080;
            ((TextBox)root.FindName("Listener")).Text = "5000";
        }
        if (args is [] or ["--scenario", _]) return;
        if (args is ["--capture", var path])
        {
            await DemoCapture.SaveAsync(view, path);
            await DemoCapture.SaveTrayAsync(icon, view, path);
        }
        else
        {
            await DemoTheme.CheckAsync(view, icon);
            await CheckMappings(root, menu);
            await CheckMenu(menu, icon, ct);
            Console.WriteLine("Isolated WinUI tray passed.");
        }
        await menu.SelectAsync(TrayMenu.Command.Exit, ct);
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

    private static async Task CheckMappings(FrameworkElement root, TrayMenu menu)
    {
        var mappingsList = (ListView)root.FindName("Mappings");
        var listener = (TextBox)root.FindName("Listener");
        var connect = (Button)root.FindName("ConnectButton");
        var disconnect = (Button)root.FindName("Disconnect");
        listener.Text = "65536";
        await WaitFor(() => !connect.IsEnabled, "Invalid local listener accepted.");
        listener.Text = "5000";
        await ChangeMappingAsync(connect, menu);
        Require(mappingsList.Items.Count == 4 && ((ListViewItem)mappingsList.Items[3]).Tag is LocalMappingStatus
            { Host: false, Tunnel: DemoState.Web, TunnelPort: 8080, LocalPort: 5000 }, "Wrong client mapping.");
        mappingsList.SelectedIndex = 0;
        Require(!disconnect.IsEnabled, "Host can be disconnected as a client.");
        mappingsList.SelectedIndex = 3;
        await ChangeMappingAsync(disconnect, menu);
        Require(mappingsList.Items.Count == 3, "Disconnect did not refresh the table.");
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

    private static void Invoke(AutomationPeer peer) => ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();

    private static async Task ChangeMappingAsync(Button button, TrayMenu menu)
    {
        // Refresh updates the list before the command finishes. Don't race the next click
        // against the previous operation, which the tray deliberately coalesces.
        await WaitFor(() => button.IsEnabled && menu.CanOpenManage, "Expected an enabled " + button.Content);
        var previous = menu.PendingMappingChange;
        Invoke(new ButtonAutomationPeer(button));
        await WaitFor(() => menu.PendingMappingChange != previous, "The tray did not submit " + button.Name);
        await menu.PendingMappingChange.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task WaitFor(Func<bool> ready, string error)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready() && !limit.IsCancellationRequested) await Task.Delay(20);
        Require(ready(), error);
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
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
