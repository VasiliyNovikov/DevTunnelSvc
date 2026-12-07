using System.Diagnostics;
using DevTunnelSvc.Service;

namespace DevTunnelSvc.Platform;

internal static class WindowsDesktopClient
{
    private static string InstanceName(string pipe) => @"Local\" + pipe + "-desktop";

    internal static int RequireInteractiveSession()
    {
        WindowsServiceRegistration.RequireLimitedUser();
        using var current = Process.GetCurrentProcess();
        return Environment.UserInteractive && current.SessionId != 0 ? current.SessionId :
            throw new InvalidOperationException("Open the tray from your signed-in Windows desktop.");
    }

    public static async Task LaunchAsync(string pipe, string directory, CancellationToken ct)
    {
        var session = RequireInteractiveSession();
        var worker = WindowsServiceRegistration.Require().Worker;
        using var instance = new Mutex(false, InstanceName(pipe), out var created);
        if (!created) return;
        var copyDirectory = Path.Combine(directory, FormattableString.Invariant($"desktop-{session}"));
        try { await RunPrivateImageAsync(worker, copyDirectory, ServiceLifetime.ExitCodeAsync, ct); }
        catch (Exception ex) { new AppLog(directory, "tray", Console.Error.WriteLine).Write($"Desktop launch failed: {AppLog.ErrorCode(ex)}"); throw; }
    }

    // Both the CLI and the worker can update while this UI is open. The bundle
    // loader must be able to reopen the same image until its WinUI dispatcher exits.
    internal static async Task RunPrivateImageAsync(string worker, string directory, Func<ProcessStartInfo, CancellationToken, Task<int>> run, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var copy = Path.Combine(directory, "devtunnelsvc-desktop.exe");
        StateFile.EnsureDirectory(directory);
        File.Delete(copy); // A logoff may have interrupted cleanup in this session's cache.
        try
        {
            File.Copy(worker, copy);
            // Once launched, never unlink the private bundle until the client has exited.
            var code = await run(new ProcessStartInfo(copy, (string[])["__desktop-client"]) { CreateNoWindow = true }, CancellationToken.None);
            if (code != 0) throw new InvalidOperationException($"Desktop client exited with code {code}. See app.log.");
        }
        finally { File.Delete(copy); }
    }

    public static async Task RunAsync(string pipe, string directory, CancellationToken ct)
    {
        RequireInteractiveSession();
        // Keep the cache reserved even if the desktop launcher is terminated first.
        using var instance = Mutex.OpenExisting(InstanceName(pipe));
        var worker = WindowsServiceRegistration.Require().Worker;
        var remote = new DesktopQueries(pipe);
        var log = new AppLog(directory, "tray", Console.Error.WriteLine);
        var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var icon = new TrayIcon(pipe, log.Write, remote.Queries, ex => stopped.TrySetResult(ex), "DevTunnelSvc",
            tag => TrayMenu.StartWorker(worker, remote.ServicePid, tag, Process.Start, Environment.ProcessId),
            (area, title, _) => ShellIconData.TryShowToast(area, title, "The tunnel service is already up to date."), (area, _, _) => area.Show());
        if (await stopped.Task.WaitAsync(ct) is { } failure)
        {
            log.Write($"Desktop tray failed: {AppLog.ErrorCode(failure)}");
            throw new InvalidOperationException("The desktop tray stopped unexpectedly.", failure);
        }
    }
}
