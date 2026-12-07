using System.Diagnostics;
using DevTunnelSvc.Service;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace DevTunnelSvc.Platform;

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
        }, ShellIconData.TryShowToast, (icon, _, _) => icon.Show())
    { }

    internal TrayIcon(ControlPipe pipe, Action<string> log, TrayQueries queries, Action<Exception?> stopped,
        string title, Func<string, Process> launchUpdate, Func<ShellIconData, string, string, bool> tryShowToast,
        Action<NotificationArea, TrayMenu, TrayWindows> initialize)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pump = TrayApplication.RunAsync(async () =>
        {
            using var windows = new TrayWindows();
            using var flyout = new TrayFlyout();
            using var icon = new NotificationArea(flyout, title, tryShowToast, shutdown.Token);
            using var actions = new TrayMenu(pipe, shutdown.Cancel, queries, launchUpdate, windows.Open, windows.Show, icon.NotifyUpToDate, log);
            icon.MenuRequested += async point =>
            {
                await actions.RefreshAsync(shutdown.Token);
                if (!shutdown.IsCancellationRequested) flyout.Show(point, () => TrayPopup.Create(actions, shutdown.Token));
            };
            initialize(icon, actions, windows);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var queue = DispatcherQueue.GetForCurrentThread();
            using var stop = shutdown.Token.Register(() => queue.TryEnqueue(() => { flyout.Dismiss(); finished.TrySetResult(); }));
            ready.SetResult();
            await finished.Task;
            await Task.WhenAll(actions.PendingManage, actions.PendingMappingChange, actions.PendingConfiguration, actions.PendingUpdate, actions.PendingRefresh);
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

internal static class TrayPopup
{
    internal static MenuFlyout Create(TrayMenu actions, CancellationToken token)
    {
        static MenuFlyoutItem Item(string text, string key, IconElement icon, Func<Task> click, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = text, AccessKey = key, Icon = icon, IsEnabled = enabled };
            item.Click += async (_, _) => await click();
            return item;
        }
        const string infoGlyph = "\uE946";
        var tag = actions.AvailableTag;
        var (updateText, updateSymbol) = tag is null ? ("Check for updates", Symbol.Refresh) : ($"Update to {tag}", Symbol.Download);
        var automatic = actions.AutoUpdateEnabled;
        var optIn = new ToggleMenuFlyoutItem
        {
            Text = "Auto-update",
            AccessKey = "D",
            Icon = new SymbolIcon(Symbol.Sync),
            IsChecked = automatic,
            IsEnabled = actions.PendingConfiguration.IsCompleted
        };
        optIn.Click += async (_, _) => await actions.ConfigureAutoUpdateAsync(!automatic,
            (text, ct) => TrayDialog.PromptAsync(new("DevTunnelSvc Auto-update", text), "Enable", ct), token);
        return new MenuFlyout
        {
            Items =
            {
                Item("Manage", "M", new SymbolIcon(Symbol.Setting), () => actions.SelectAsync(TrayMenu.Command.Manage, token), actions.CanOpenManage),
                Item(updateText, "U", new SymbolIcon(updateSymbol), () => actions.SelectUpdateAsync(tag, token), !actions.Updating && actions.PendingUpdate.IsCompleted),
                optIn,
                Item("About", "A", new FontIcon { Glyph = infoGlyph }, () => actions.SelectAsync(TrayMenu.Command.About, token)),
                new MenuFlyoutSeparator(),
                Item("Exit", "X", new SymbolIcon(Symbol.Cancel), () => actions.SelectAsync(TrayMenu.Command.Exit, token))
            }
        };
    }

}

internal sealed class TrayWindows : IDisposable
{
    private readonly Dictionary<string, TrayDialog> notices = new(StringComparer.Ordinal);
    private TrayManageDialog? manage;
    internal TrayManageDialog? Manage => manage;

    internal TrayStatusTarget Open(LocalStatus local, TrayMappingChange change)
    {
        if (manage is null)
        {
            manage = new(change);
            manage.Closed += (_, _) => manage = null;
        }
        var target = manage.Refresh(local);
        TrayWindowHost.Present(manage);
        return target;
    }

    internal void Show(TrayDialogContent content)
    {
        if (!notices.TryGetValue(content.Title, out var dialog))
        {
            notices.Add(content.Title, dialog = new(content));
            dialog.Closed += (_, _) => notices.Remove(content.Title);
        }
        else dialog.UpdateText(content.Text);
        TrayWindowHost.Present(dialog);
    }

    public void Dispose()
    {
        foreach (var dialog in notices.Values.ToArray()) dialog.Close();
        manage?.Close();
    }
}
