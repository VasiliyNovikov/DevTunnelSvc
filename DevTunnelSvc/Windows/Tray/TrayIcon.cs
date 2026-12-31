using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;
using Point = System.Drawing.Point;

namespace DevTunnelSvc.Platform;

internal delegate Task<GitHubCredential> TrayLogin(TextWriter instructions, CancellationToken ct);

internal sealed class TrayIcon : IDisposable
{
    private readonly CancellationTokenSource shutdown = new();
    private readonly Task<int> pump;
    private int disposed;

    internal TrayIcon(string pipe, Action<string> log, TrayQueries queries, Action<Exception?> stopped, Action requirePublished)
        : this(pipe, Service.Control.SendAsync, log, queries, stopped, "DevTunnelSvc", tag =>
        {
            requirePublished();
            return TrayMenu.StartWorker(ServiceLifetime.ApplicationExecutable(), Environment.ProcessId, tag, Process.Start);
        }, ShellIconData.TryShowToast, WindowsPlatform.SignInFromTrayAsync, TrayViewer.ForService(pipe, Service.Control.SendAsync),
            InstanceLease.DefaultDirectory, (icon, _, windows) => Show(icon, windows, InstanceLease.DefaultDirectory, log))
    { }

    internal static void Show(NotificationArea icon, TrayWindows windows, string directory, Action<string> log)
    {
        icon.Show();
        new PendingChanges(directory, log).Present((text, dismiss) => windows.ShowUpdate(text, dismiss));
    }

    internal TrayIcon(ControlPipe pipe, TraySend send, Action<string> log, TrayQueries queries, Action<Exception?> stopped,
        string title, Func<string, Process> launchUpdate, Func<ShellIconData, string, string, bool> tryShowToast,
        TrayLogin login, ViewerFactory createViewer, string? layoutDirectory, Action<NotificationArea, TrayMenu, TrayWindows> initialize)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pump = TrayApplication.RunAsync(async () =>
        {
            await using var windows = new TrayWindows(title, login, createViewer, allowApps: pipe is not ManagedPipe, new TrayLayoutFile(layoutDirectory, log));
            using var flyout = new TrayFlyout();
            using var icon = new NotificationArea(flyout, title, tryShowToast, shutdown.Token);
            using var actions = new TrayMenu(pipe, send, shutdown.Cancel, queries, launchUpdate, windows.Open, content => windows.Show(content), icon.NotifyUpToDate, log);
            var popup = new TrayPopup(flyout, windows, actions, shutdown.Token);
            icon.MenuRequested += popup.Show;
            icon.ManageRequested += popup.OpenManage;
            initialize(icon, actions, windows);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stop = shutdown.Token.Register(() => Dispatcher.UIThread.Post(() => { flyout.Dismiss(); finished.TrySetResult(); }));
            ready.SetResult();
            await finished.Task;
            await Task.WhenAll(actions.PendingManage, actions.PendingChange, actions.PendingConfiguration, actions.PendingUpdate, actions.PendingRefresh);
            return 0;
        });
        try { Task.WhenAny(ready.Task, pump).GetAwaiter().GetResult().GetAwaiter().GetResult(); }
        catch { shutdown.Dispose(); throw; }
        _ = NotifyStoppedAsync(stopped);
    }

    private async Task NotifyStoppedAsync(Action<Exception?> stopped)
    {
        Exception? failure = null;
        try { await pump.ConfigureAwait(false); }
        catch (Exception ex) { failure = ex; }
        stopped(failure);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        shutdown.Cancel();
        try { pump.GetAwaiter().GetResult(); }
        finally { shutdown.Dispose(); }
    }
}

internal sealed class TrayPopup
{
    private readonly TrayFlyout flyout;
    private readonly TrayWindows windows;
    private readonly TrayMenu actions;
    private readonly CancellationToken token;
    private readonly MenuItem manage, update, automatic;
    private string? selectedTag;
    private bool autoEnabled;
    private long opening;

    internal TrayPopup(TrayFlyout flyout, TrayWindows windows, TrayMenu actions, CancellationToken token)
    {
        this.flyout = flyout;
        this.windows = windows;
        this.actions = actions;
        this.token = token;
        manage = Item("Manage", () => actions.SelectAsync(TrayMenu.Command.Manage, token));
        update = Item("Update", () => actions.SelectUpdateAsync(selectedTag, token));
        automatic = Item("Automatic", () => actions.ConfigureAutoUpdateAsync(!autoEnabled,
            (text, ct) => TrayDialog.PromptAsync(new("DevTunnelSvc Auto-update", text), "Enable", ct), token));
        Item("About", () => actions.SelectAsync(TrayMenu.Command.About, token));
        Item("Exit", () => actions.SelectAsync(TrayMenu.Command.Exit, token));
        if (actions.NeedsRefresh) flyout.Menu.Opened += async (_, _) => await RefreshOpenMenuAsync();
    }

    private MenuItem Item(string name, Func<Task> click)
    {
        var item = flyout.Menu.GetControl<MenuItem>(name);
        item.Click += async (_, _) => await click();
        return item;
    }

    internal async void OpenManage()
    {
        flyout.Dismiss();
        if (windows.Manage is { } active) TrayWindowHost.Present(active.Window);
        else await actions.SelectAsync(TrayMenu.Command.Manage, token);
    }

    internal void Show(Point point)
    {
        if (flyout.Current is not null) return;
        opening++;
        manage.IsEnabled = actions.CanOpenManage;
        if (actions.NeedsRefresh) DisableUpdates("Reading service status...");
        else ApplyUpdateState();
        flyout.Show(point);
    }

    private async Task RefreshOpenMenuAsync()
    {
        var requested = opening;
        if (token.IsCancellationRequested) return;
        var ready = await actions.RefreshAsync(token);
        if (!StillOpen(requested)) return;
        if (ready) ApplyUpdateState();
        else DisableUpdates("Service status unavailable");
    }

    private bool StillOpen(long requested) => requested == opening && flyout.Current is not null && !token.IsCancellationRequested;

    private void DisableUpdates(string reason)
    {
        update.Header = reason;
        update.IsEnabled = automatic.IsEnabled = false;
    }

    private void ApplyUpdateState()
    {
        selectedTag = actions.AvailableTag;
        update.Header = selectedTag is null ? "Check for _updates" : $"_Update to {selectedTag}";
        update.IsEnabled = !actions.Updating && actions.PendingUpdate.IsCompleted;
        autoEnabled = actions.AutoUpdateEnabled;
        automatic.IsChecked = autoEnabled;
        automatic.IsEnabled = actions.PendingConfiguration.IsCompleted;
    }
}

internal sealed class TrayWindows(string title, TrayLogin login, ViewerFactory createViewer, bool allowApps, TrayLayoutFile layout) : IAsyncDisposable
{
    private readonly Dictionary<string, TrayDialog> notices = new(StringComparer.Ordinal);
    private readonly List<Task> sessions = [];
    private bool exiting;
    private TrayManageDialog? manage;
    internal TrayManageDialog? Manage => manage;

    internal TrayStatusTarget Open(LocalStatus local, TrayChange change)
    {
        if (manage is null)
        {
            manage = new(change, login, createViewer, allowApps, layout, Track);
            manage.Window.Title = $"{title} Manage";
            manage.Window.Closed += (_, _) => manage = null;
        }
        var target = manage.Refresh(local);
        TrayWindowHost.Present(manage.Window);
        return target;
    }

    internal Window ShowUpdate(string text, Action dismissed)
    {
        var window = Notice(new("DevTunnelSvc updated", text, Scrollable: true));
        // The restarted tray has no foreground activation rights or taskbar button to flash.
        window.Topmost = true;
        window.Closing += (_, e) =>
        {
            if (!exiting && e.CloseReason == WindowCloseReason.WindowClosing) dismissed();
        };
        TrayWindowHost.Present(window);
        return window;
    }

    internal Window Show(TrayDialogContent content)
    {
        var window = Notice(content);
        TrayWindowHost.Present(window);
        return window;
    }

    private Window Notice(TrayDialogContent content)
    {
        if (!notices.TryGetValue(content.Title, out var dialog))
        {
            notices.Add(content.Title, dialog = new(content));
            dialog.Window.Closed += (_, _) => notices.Remove(content.Title);
        }
        else dialog.UpdateText(content.Text);
        return dialog.Window;
    }

    private void Track(Task session)
    {
        sessions.RemoveAll(task => task.IsCompletedSuccessfully);
        sessions.Add(session);
    }

    public async ValueTask DisposeAsync()
    {
        exiting = true;
        foreach (var dialog in notices.Values.ToArray()) dialog.Window.Close();
        manage?.CloseForExit();
        await Task.WhenAll(sessions);
    }
}
