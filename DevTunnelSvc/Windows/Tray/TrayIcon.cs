using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Service;
using Point = System.Drawing.Point;

namespace DevTunnelSvc.Platform;

internal delegate Task<GitHubCredential> TrayLogin(TextWriter instructions, CancellationToken ct);

internal sealed class TrayIcon : IDisposable
{
    private readonly CancellationTokenSource shutdown = new();
    private readonly Task<int> pump;
    private int disposed;

    internal TrayIcon(string pipe, Action<string> log, TrayQueries queries, Action<Exception?> stopped, Action requirePublished)
        : this(pipe, log, queries, stopped, "DevTunnelSvc", tag =>
        {
            requirePublished();
            return TrayMenu.StartWorker(ServiceLifetime.ApplicationExecutable(), Environment.ProcessId, tag, Process.Start);
        }, ShellIconData.TryShowToast, WindowsPlatform.SignInFromTrayAsync, TrayViewer.Create, InstanceLease.DefaultDirectory, (icon, _, _) => icon.Show())
    { }

    internal TrayIcon(ControlPipe pipe, Action<string> log, TrayQueries queries, Action<Exception?> stopped,
        string title, Func<string, Process> launchUpdate, Func<ShellIconData, string, string, bool> tryShowToast,
        TrayLogin login, ViewerFactory createViewer, string? layoutDirectory, Action<NotificationArea, TrayMenu, TrayWindows> initialize)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pump = TrayApplication.RunAsync(async () =>
        {
            using var windows = new TrayWindows(title, login, createViewer, allowApps: pipe is not ManagedPipe, new TrayLayoutFile(layoutDirectory, log));
            using var flyout = new TrayFlyout();
            using var icon = new NotificationArea(flyout, title, tryShowToast, shutdown.Token);
            using var actions = new TrayMenu(pipe, shutdown.Cancel, queries, launchUpdate, windows.Open, windows.Show, icon.NotifyUpToDate, log);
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

internal sealed class TrayWindows(string title, TrayLogin login, ViewerFactory createViewer, bool allowApps, TrayLayoutFile layout) : IDisposable
{
    private readonly Dictionary<string, TrayDialog> notices = new(StringComparer.Ordinal);
    private readonly HashSet<Window> viewers = [];
    internal IReadOnlyCollection<Window> Viewers => viewers;
    private TrayManageDialog? manage;
    internal TrayManageDialog? Manage => manage;

    internal TrayStatusTarget Open(LocalStatus local, TrayChange change)
    {
        if (manage is null)
        {
            manage = new(change, login, OpenViewer, allowApps, layout);
            manage.Window.Title = $"{title} Manage";
            manage.Window.Closed += (_, _) => manage = null;
        }
        var target = manage.Refresh(local);
        TrayWindowHost.Present(manage.Window);
        return target;
    }

    private void OpenViewer(Uri address) => ShowViewer(createViewer(address, ShowViewer));

    private void ShowViewer(Window window)
    {
        // Manage is a launcher. Its dismissal must not hang up a remote shell.
        viewers.Add(window);
        window.Closed += (_, _) => viewers.Remove(window);
        try { window.Show(); }
        catch
        {
            viewers.Remove(window);
            window.Close();
            throw;
        }
    }

    internal void Show(TrayDialogContent content)
    {
        if (!notices.TryGetValue(content.Title, out var dialog))
        {
            notices.Add(content.Title, dialog = new(content));
            dialog.Window.Closed += (_, _) => notices.Remove(content.Title);
        }
        else dialog.UpdateText(content.Text);
        TrayWindowHost.Present(dialog.Window);
    }

    public void Dispose()
    {
        foreach (var viewer in viewers.ToArray()) viewer.Close();
        foreach (var dialog in notices.Values.ToArray()) dialog.Window.Close();
        manage?.Window.Close();
    }
}
