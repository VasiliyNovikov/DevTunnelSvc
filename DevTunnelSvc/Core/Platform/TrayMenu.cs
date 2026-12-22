using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Platform;

internal sealed record TrayDialogContent(string Title, string Text, bool Scrollable = false);
internal delegate Task<string> TraySend(Request request, ControlPipe pipe, CancellationToken ct);
internal delegate Task TrayOperation(Func<Request, Task<string>> send, CancellationToken ct);
internal delegate Task<bool> TrayChange(TrayOperation? operation, Func<LocalStatus, TrayStatusTarget?> refresh, CancellationToken closed);

internal readonly record struct TrayUpdateTarget(int ServicePid, int? TrayPid)
{
    internal int NotificationPid => TrayPid ?? ServicePid;
    internal string[] Arguments(params string[] selection)
    {
        string[] args = [TrayMenu.UpdateWorker, ServicePid.ToString(CultureInfo.InvariantCulture), .. selection];
        return TrayPid is { } pid ? [.. args, "--tray-pid", pid.ToString(CultureInfo.InvariantCulture)] : args;
    }
}

internal sealed class TrayMenu(ControlPipe pipeName, TraySend send, Action exit, TrayQueries queries, Func<string, Process> launchUpdate,
    Func<LocalStatus, TrayChange, TrayStatusTarget> openManage, Action<TrayDialogContent> show, Action notifyUpToDate, Action<string> writeEvent) : IDisposable
{
    internal const string UpdateWorker = "__tray-update";
    internal enum Command { Manage, About, Exit }
    private readonly TrayStatusReader status = new(pipeName, queries.ListTunnels, writeEvent);
    private Process? updater;
    internal bool Updating => updater is { HasExited: false };
    internal string? AvailableTag => queries.Releases.AvailableTag;
    internal bool AutoUpdateEnabled => queries.AutoUpdateEnabled();
    internal Task PendingManage { get; private set; } = Task.CompletedTask;
    internal Task<bool> PendingChange { get; private set; } = Task.FromResult(true);
    internal bool CanOpenManage => PendingManage.IsCompleted && PendingChange.IsCompleted;
    internal Task PendingConfiguration { get; private set; } = Task.CompletedTask;
    internal Task PendingUpdate { get; private set; } = Task.CompletedTask;
    internal bool NeedsRefresh => queries.Refresh is not null;
    internal Task<bool> PendingRefresh { get; private set; } = Task.FromResult(true);
    internal Task<bool> RefreshAsync(CancellationToken ct)
    {
        if (PendingRefresh.IsCompleted && queries.Refresh is { } refresh)
            PendingRefresh = WithFeedbackAsync(() => refresh(ct), ct, showError: false);
        return PendingRefresh;
    }

    internal Task SelectAsync(Command command, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.CompletedTask;
        if (command != Command.Manage) return ExecuteAsync(command, ct);
        if (!PendingChange.IsCompleted) return PendingChange;
        if (PendingManage.IsCompleted) PendingManage = ExecuteAsync(command, ct);
        return PendingManage;
    }

    internal Task SelectUpdateAsync(string? selectedTag, CancellationToken ct)
    {
        if (!ct.IsCancellationRequested && !Updating && PendingUpdate.IsCompleted)
            PendingUpdate = WithFeedbackAsync(() => CheckOrUpdateAsync(selectedTag, ct), ct);
        return PendingUpdate;
    }

    internal Task ConfigureAutoUpdateAsync(bool enable, Func<string, CancellationToken, Task<bool>> confirm, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !PendingConfiguration.IsCompleted) return PendingConfiguration;
        return PendingConfiguration = WithFeedbackAsync(async () =>
        {
            writeEvent("Tray menu: Auto-update.");
            await AutoUpdateConsent.ChangeAsync(enable, (r, t) => Control.SendAsync(r, pipeName, t), confirm, ct);
        }, ct);
    }

    private Task<bool> ExecuteAsync(Command command, CancellationToken ct) => WithFeedbackAsync(async () =>
    {
        writeEvent($"Tray menu: {command}.");
        switch (command)
        {
            case Command.Manage:
                await status.ShowAsync(local => openManage(local,
                    (operation, refresh, closed) => SubmitChange(operation, refresh, closed, ct)), ct);
                break;
            case Command.About:
                show(new("About DevTunnelSvc", $"DevTunnelSvc {CliApplication.Version}\r\n\r\nHosts and forwards TCP ports through the DevTunnelSvc WebSocket relay."));
                break;
            case Command.Exit:
                exit();
                break;
        }
    }, ct);

    private Task<bool> SubmitChange(TrayOperation? operation, Func<LocalStatus, TrayStatusTarget?> refresh, CancellationToken closed, CancellationToken ct)
    {
        if (PendingChange.IsCompleted) PendingChange = ChangeAsync(operation, refresh, closed, ct);
        return PendingChange;
    }

    private async Task<bool> ChangeAsync(TrayOperation? operation, Func<LocalStatus, TrayStatusTarget?> refresh, CancellationToken closed, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(closed, ct);
        var token = lifetime.Token;
        return await WithFeedbackAsync(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (operation is not null) await operation(request => send(request, pipeName, token), token);
            var local = await TrayStatusReader.ReadLocalAsync(pipeName, token);
            token.ThrowIfCancellationRequested();
            // Local actions must stay available even when another relay is slow or offline.
            if (refresh(local) is { } view)
                PendingManage = Task.WhenAll(PendingManage, status.ListAsync(local, view, ct));
        }, token);
    }

    private async Task<bool> WithFeedbackAsync(Func<Task> action, CancellationToken ct, bool showError = true)
    {
        try { await action(); return true; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* The tray is closing. */ }
        catch (Exception ex) when (IsMenuFailure(ex))
        {
            writeEvent($"Tray menu failed: {AppLog.ErrorCode(ex)}");
            if (showError && !ct.IsCancellationRequested) show(new("DevTunnelSvc", AppLog.Detail(ex), Scrollable: true));
        }
        return false;
    }

    private static bool IsMenuFailure(Exception ex) => ex is Win32Exception or IOException or HttpRequestException or ArgumentException or
        InvalidOperationException or InvalidDataException or JsonException or UnauthorizedAccessException or OperationCanceledException;

    private async Task CheckOrUpdateAsync(string? selectedTag, CancellationToken ct)
    {
        writeEvent("Tray menu: Update.");
        var latest = await queries.Releases.CheckAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (latest is null)
        {
            notifyUpToDate();
            return;
        }
        if (selectedTag is not null && selectedTag != latest)
        {
            show(new(TrayUpdate.Caption, $"The latest release changed. Select 'Update to {latest}' to install it."));
            return;
        }
        updater?.Dispose();
        updater = null;
        updater = launchUpdate(latest);
    }

    internal static Process StartWorker(string executable, int servicePid, string tag, Func<ProcessStartInfo, Process?> start, int? trayPid = null)
    {
        var info = new ProcessStartInfo(executable, new TrayUpdateTarget(servicePid, trayPid).Arguments(tag)) { CreateNoWindow = true };
        return start(info) ?? throw new InvalidOperationException("Could not start the update helper.");
    }

    public void Dispose() => updater?.Dispose(); // The updater must survive the service it is replacing.
}
