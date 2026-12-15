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
    internal Mapping Map { get; }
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
        while (true)
        {
            if (relay is { } live)
            {
                await live.ConnectionLost.WaitAsync(ct);
                ct.ThrowIfCancellationRequested();
                state = "Retrying (relay disconnected)";
                writeEvent($"Reconnecting {Map.Role} mapping.");
                await waitForRetry(ct);
            }
            await RestoreAsync(ct);
        }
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
                if (relay is { } live) await live.ReconnectAsync(attempt.Token);
                else relay = await open(attempt.Token);
                writeEvent($"Restored {Map.Role} mapping.");
                return;
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                writeEvent($"Retrying {Map.Role} mapping: {AppLog.ErrorCode(ex)}");
                var reason = ex is OperationCanceledException ? "connection timed out" : ControlServer.ErrorMessage(ex);
                state = $"Retrying ({reason})";
            }
            await waitForRetry(ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!lifetime.IsCancellationRequested) await lifetime.CancelAsync();
            await monitor;
        }
        catch (OperationCanceledException) when (monitor.IsCanceled && lifetime.IsCancellationRequested) { }
        finally
        {
            lifetime.Dispose();
            if (relay is { } live) await live.DisposeAsync();
            relay = null;
        }
    }
}
