using DevTunnelSvc.Apps;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal sealed class MappingSession : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly Func<CancellationToken, Task<ILiveTunnel>> open;
    private readonly Func<CancellationToken, Task> waitForRetry;
    private readonly Action<string> writeEvent;
    private readonly Task monitor;
    private volatile ILiveTunnel? relay;
    private volatile string state = "Restoring";
    private const string ApprovalPending = "Awaiting elevation";
    internal Mapping Map { get; }
    internal bool AwaitingElevation => state == ApprovalPending;
    internal string Description => relay is AppTunnel app ? $"{Map.Route}  SSH host key: {app.Fingerprint}" : Map.Route;
    internal bool Saved { get; set; } = true;
    internal string State => !Saved ? "Close failed (not saved)" : relay is { ConnectionLost.IsCompleted: false } live ? live.State : state;

    internal MappingSession(Mapping map, Func<CancellationToken, Task<ILiveTunnel>> open, Func<TimeSpan, CancellationToken, Task> delay,
        Action<string> writeEvent, ILiveTunnel? connected = null)
    {
        Map = map;
        relay = connected;
        this.open = open;
        this.writeEvent = writeEvent;
        waitForRetry = ct => delay(TimeSpan.FromSeconds(30), ct);
        monitor = MaintainAsync(lifetime.Token);
    }

    private async Task MaintainAsync(CancellationToken ct)
    {
        // An offline peer must not delay the control pipe, the tray, or another mapping.
        await Task.Yield();
        if (relay is null) writeEvent($"Restoring {Map.Role} mapping.");
        try
        {
            while (true)
            {
                if (relay is { } live) await WaitForLossAsync(live, ct);
                await RestoreAsync(ct);
            }
        }
        catch (ApprovalRequiredException)
        {
            if (relay is { } live) await live.DisposeAsync();
            relay = null;
            state = ApprovalPending;
            writeEvent("Elevated app awaiting local approval.");
        }
    }

    private async Task WaitForLossAsync(ILiveTunnel live, CancellationToken ct)
    {
        var ended = (live as AppTunnel)?.ApprovalEnded;
        var lost = live.ConnectionLost;
        await (ended is null ? lost : Task.WhenAny(ended, lost)).WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (ended?.IsCompleted == true)
        {
            await DetachAsync(live);
            return;
        }
        state = "Retrying (relay disconnected)";
        writeEvent($"Reconnecting {Map.Role} mapping.");
        await waitForRetry(ct);
    }

    private async Task RestoreAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(50));
            try
            {
                if (relay is AppTunnel { ApprovalEnded.IsCompleted: true } detached) await DetachAsync(detached);
                if (relay is { } live) await live.ReconnectAsync(attempt.Token);
                else relay = await open(attempt.Token);
                writeEvent($"Restored {Map.Role} mapping.");
                return;
            }
            catch (Exception ex) when (ex is not ApprovalRequiredException)
            {
                ct.ThrowIfCancellationRequested();
                writeEvent($"Retrying {Map.Role} mapping: {AppLog.ErrorCode(ex)}");
                var reason = ex is OperationCanceledException ? "connection timed out" : ControlServer.ErrorMessage(ex);
                state = $"Retrying ({reason})";
            }
            await waitForRetry(ct);
        }
    }

    private async Task DetachAsync(ILiveTunnel live)
    {
        // A worker link may end while the approval is still alive. Only its helper can confirm that.
        state = "Restoring";
        await live.DisposeAsync();
        relay = null;
    }

    internal async Task StopRecoveryAsync()
    {
        try
        {
            if (!lifetime.IsCancellationRequested) await lifetime.CancelAsync();
            await monitor;
        }
        catch (OperationCanceledException) when (monitor.IsCanceled && lifetime.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopRecoveryAsync(); }
        finally
        {
            lifetime.Dispose();
            if (relay is { } live) await live.DisposeAsync();
            relay = null;
        }
    }
}
