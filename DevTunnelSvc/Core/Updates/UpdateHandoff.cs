using System.Diagnostics;
using System.Globalization;
using DevTunnelSvc.Service;

namespace DevTunnelSvc.Updates;

internal sealed record UpdateHandoff(Func<Request, CancellationToken, Task<string>> Send, Func<Task> Start, Action<string>? Trace = null, int? AutoServicePid = null)
{
    internal int? SelectedPid { get; init; }
    internal static string Question(string current, ReleaseInfo release, string? clientVersion = null)
    {
        var installed = clientVersion is null ? $"currently {current}" : $"client: {clientVersion}, service: {current}";
        return release.Describe($"Install {release.TagName} ({installed})?\n\nThis will stop all active port mappings, install the update, and restart DevTunnelSvc. Saved mappings will reconnect where supported.",
            current, clientVersion);
    }

    // `update --force` runs unattended: it stops a running service without asking and always leaves DevTunnelSvc running.
    internal async Task<string> ApplyAsync(string tag, Func<CancellationToken, Task> install, CancellationToken ct)
    {
        var wasRunning = await StopIfRunningAsync(ct);
        return await InstallAndStartAsync(tag, wasRunning, install, Start, ct, Trace);
    }

    private async Task<bool> StopIfRunningAsync(CancellationToken ct)
    {
        if (AutoServicePid is { } scheduled)
        {
            ct.ThrowIfCancellationRequested();
            Trace?.Invoke($"Requesting automatic update of service PID {scheduled}.");
            await Send(new(AutoUpdates.Shutdown, ServicePid: scheduled), CancellationToken.None);
            return true;
        }
        string target;
        try { target = await Send(new("service-pid"), ct); }
        catch (IOException ex) when (ex.InnerException is TimeoutException) { RequireSelected(0); return false; }
        if (!int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
            throw new InvalidDataException("The service returned an invalid process ID; update not started.");
        RequireSelected(pid);
        Trace?.Invoke($"Stopping service PID {pid}.");
        await StopAsync(pid, Send, ct);
        return true;
    }

    private void RequireSelected(int current)
    {
        if (SelectedPid is { } selected && selected != current)
            throw new InvalidOperationException("The selected service instance has changed. Check for updates again.");
    }

    internal static Task StopAsync(int pid, Func<Request, CancellationToken, Task<string>> send, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Once sent, await the bounded IPC reply even on Ctrl+C so we know whether we owe a restart.
        return send(new("shutdown-for-update", ServicePid: pid), CancellationToken.None);
    }

    internal static async Task<IDisposable> WaitForLeaseAsync(Func<IDisposable> acquire, Func<TimeSpan, Task> delay)
    {
        // The shutdown reply precedes disposal of the service and release of its exclusive lease.
        for (var retry = 0; ; retry++)
        {
            try { return acquire(); }
            catch (IOException) when (retry < 300) { await delay(TimeSpan.FromMilliseconds(100)); }
        }
    }

    internal static async Task<string> InstallAndStartAsync(string tag, bool wasRunning, Func<CancellationToken, Task> install,
        Func<Task> start, CancellationToken ct, Action<string>? trace = null)
    {
        Exception? installError = null;
        using var download = CancellationTokenSource.CreateLinkedTokenSource(ct);
        download.CancelAfter(TimeSpan.FromMinutes(5));
        try { trace?.Invoke("Installing verified release."); await install(download.Token); trace?.Invoke($"Installed {tag}."); }
        catch (Exception ex) { installError = ex; trace?.Invoke($"Install failed: {AppLog.ErrorCode(ex)}"); }

        // Leave the service running even if the install failed or was cancelled.
        try { await start(); }
        catch (Exception ex)
        {
            trace?.Invoke($"Restart failed: {AppLog.ErrorCode(ex)}");
            var result = installError is null ? $"Installed {tag}." : $"Update failed: {AppLog.Detail(installError)}";
            throw new InvalidOperationException($"{result}\nThe service could not start: {AppLog.Detail(ex)}\nRun 'devtunnelsvc start'.", ex);
        }
        var started = wasRunning ? "restarted" : "started";
        if (installError is not null)
            throw new InvalidOperationException($"Update failed: {AppLog.Detail(installError)}\nThe service was {started}.", installError);
        return $"Installed {tag} and {started} DevTunnelSvc.";
    }

    internal static async Task StartInstalledAsync(string executable, Func<ProcessStartInfo, CancellationToken, Task<int>> run,
        Action<string>? trace = null, params string[] prefix)
    {
        // The installed CLI may speak a newer pipe protocol than the updater.
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        async Task<(string Command, int Code)> StartAndProbeAsync()
        {
            trace?.Invoke("Launching installed start command.");
            var start = await RunInstalledAsync(executable, [.. prefix, "start"], run, limit.Token);
            trace?.Invoke($"start exit code: {start}.");
            if (start != 0) return ("start", start);
            // Probe after the short-lived starter exits, using the newly installed protocol.
            var code = await RunInstalledAsync(executable, [.. prefix, "status"], run, limit.Token);
            trace?.Invoke($"status exit code: {code}.");
            return ("status", code);
        }
        var result = await StartAndProbeAsync();
        if (result.Code != 0) result = await StartAndProbeAsync();
        if (result.Code != 0) throw new InvalidOperationException($"The installed '{result.Command}' command exited with code {result.Code}.");
    }

    internal static async Task<int> RefreshInstalledAsync(string executable, string[] arguments, Func<ProcessStartInfo, CancellationToken, Task<int>> run)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await RunInstalledAsync(executable, arguments, run, limit.Token);
    }

    private static async Task<int> RunInstalledAsync(string executable, string[] arguments, Func<ProcessStartInfo, CancellationToken, Task<int>> run,
        CancellationToken ct)
    {
        using var sink = File.OpenNullHandle();
        return await run(new(executable, arguments) { CreateNoWindow = true, StandardOutputHandle = sink }, ct);
    }
}
