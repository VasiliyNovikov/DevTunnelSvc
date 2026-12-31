using System.Diagnostics;
using System.Globalization;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Platform;

internal static class WindowsDesktopClient
{
    private static string ReadyName(ManagedInstance instance) => @"Local\" + instance.Name + "-desktop-ready";

    internal static int RequireInteractiveSession()
    {
        WindowsServiceRegistration.RequireLimitedUser();
        using var current = Process.GetCurrentProcess();
        return Environment.UserInteractive && current.SessionId != 0 ? current.SessionId :
            throw new InvalidOperationException("Open the tray from your signed-in Windows desktop.");
    }

    internal static Task LaunchAsync(WindowsServiceRegistration registration, string directory, CancellationToken ct)
    {
        var session = RequireInteractiveSession();
        ct.ThrowIfCancellationRequested();
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyName(registration.Instance!), out var created);
        if (created)
        {
            var cache = Path.Combine(directory, FormattableString.Invariant($"desktop-{session}"));
            var image = CopyForSession(registration.Worker, cache);
            Process.StartAndForget(new ProcessStartInfo(image, (string[])["__desktop-client"]) { StartDetached = true });
        }
        if (!ready.WaitOne(TimeSpan.FromSeconds(25))) throw new TimeoutException("The desktop client did not become ready. See app.log.");
        return Task.CompletedTask;
    }

    internal static string CopyForSession(string worker, string cache)
    {
        StateFile.EnsureDirectory(cache);
        var copy = Path.Combine(cache, "devtunnelsvc-desktop.exe");
        File.Delete(copy);
        File.Copy(worker, copy);
        return copy;
    }

    internal static async Task RunAsync(WindowsServiceRegistration registration, TraySend send, string directory, CancellationToken ct)
    {
        RequireInteractiveSession();
        var instance = registration.Instance!;
        using var ready = EventWaitHandle.OpenExisting(ReadyName(instance));
        var log = new AppLog(directory, "tray", Console.Error.WriteLine);
        UpdateMigrations.Run(directory, log.Write, MigrationTarget.ManagedDesktop);
        var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var exit = new DesktopExit(instance.Name, () => stopped.TrySetResult(null));
        var remote = new DesktopQueries(instance.Pipe);
        using var icon = CreateTray(registration, send, remote, log, ex => stopped.TrySetResult(ex), directory);
        ready.Set();
        using var monitor = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var refresh = WatchVersionAsync(registration, log, monitor.Token);
        if (await Task.WhenAny(stopped.Task, refresh) == refresh && await refresh)
        {
            Process.StartAndForget(new ProcessStartInfo(registration.Worker,
                (string[])["__reopen-tray", Environment.ProcessId.ToString(CultureInfo.InvariantCulture)])
            { StartDetached = true });
            return;
        }
        await monitor.CancelAsync();
        await refresh;
        if (await stopped.Task.WaitAsync(ct) is { } failure) throw new InvalidOperationException("The desktop tray stopped unexpectedly.", failure);
    }

    private static TrayIcon CreateTray(WindowsServiceRegistration registration, TraySend send, DesktopQueries remote, AppLog log, Action<Exception?> stopped, string directory) =>
        new(registration.Instance!.Pipe, send, log.Write, remote.Queries, stopped, "DevTunnelSvc",
            tag => TrayMenu.StartWorker(registration.Worker, remote.ServicePid, tag, Process.Start, Environment.ProcessId),
            (area, title, _) => ShellIconData.TryShowToast(area, title, "The tunnel service is already up to date."),
            WindowsPlatform.SignInFromTrayAsync, TrayViewer.ForService(registration.Instance.Pipe, send), directory,
            (area, _, windows) => TrayIcon.Show(area, windows, directory, log.Write));

    private static async Task<bool> WatchVersionAsync(WindowsServiceRegistration registration, AppLog log, CancellationToken ct)
    {
        try
        {
            do { await Task.Delay(TimeSpan.FromSeconds(30), ct); } while (!await TryRefreshAsync(registration, log, ct));
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
    }

    private static async Task<bool> TryRefreshAsync(WindowsServiceRegistration registration, AppLog log, CancellationToken ct)
    {
        try { return await ChangedAsync(registration, ct); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { log.Write($"Desktop refresh failed: {AppLog.ErrorCode(ex)}"); return false; }
    }

    private static async Task<bool> ChangedAsync(WindowsServiceRegistration registration, CancellationToken ct)
    {
        if (ManagedInstance.ImageVersion(registration.Worker) != CliApplication.Version) return true;
        if (!registration.Instance!.ClientBehind(CliApplication.Version)) return false;
        var result = await ServiceLifetime.ExitCodeAsync(new(registration.Worker, (string[])[ManagedClientUpdate.Sync]) { CreateNoWindow = true }, ct);
        if (result != 0) throw new InvalidOperationException($"Client refresh exited with code {result}.");
        return true;
    }

    internal static async Task ReopenAsync(int oldPid, WindowsServiceRegistration registration, string directory, CancellationToken ct)
    {
        Process? old;
        try { old = Process.GetProcessById(oldPid); }
        catch (ArgumentException) { old = null; } // The old private UI has already exited.
        using (old) { if (old is not null) await old.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct); }
        await LaunchAsync(registration, directory, ct);
    }
}

// Only the desktop client listens here. A mode change waits for its icon to be disposed
// before the per-user worker creates a replacement in the same session.
internal sealed class DesktopExit : IDisposable
{
    private static readonly NamedWaitHandleOptions Scope = new() { CurrentUserOnly = true, CurrentSessionOnly = true };
    private readonly EventWaitHandle request, closed;
    private readonly RegisteredWaitHandle listener;

    internal DesktopExit(string name, Action exit)
    {
        closed = new(false, EventResetMode.ManualReset, name + "-desktop-closed", Scope);
        request = new(false, EventResetMode.ManualReset, name + "-desktop-exit", Scope);
        listener = ThreadPool.RegisterWaitForSingleObject(request, (_, _) => exit(), null, Timeout.Infinite, executeOnlyOnce: true);
    }

    internal static void Request(string name)
    {
        if (!EventWaitHandle.TryOpenExisting(name + "-desktop-exit", Scope, out var request)) return;
        using (request)
        {
            if (!EventWaitHandle.TryOpenExisting(name + "-desktop-closed", Scope, out var closed)) return;
            using (closed)
            {
                request.Set();
                if (!closed.WaitOne(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("The desktop tray did not close. Exit it and run 'devtunnelsvc install' and 'devtunnelsvc start'.");
            }
        }
    }

    public void Dispose()
    {
        listener.Unregister(null);
        request.Dispose();
        closed.Set();
        closed.Dispose();
    }
}
