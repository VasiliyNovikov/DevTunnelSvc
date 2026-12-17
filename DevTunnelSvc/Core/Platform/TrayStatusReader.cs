using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Platform;

internal sealed record TrayStatusTarget(Action<IReadOnlyList<TunnelSummary>, string?> SetTunnels, CancellationToken Closed);

internal sealed class TrayStatusReader(ControlPipe pipeName, Func<CancellationToken, Task<TunnelListing>> listTunnels, Action<string> writeEvent)
{
    private long revision;

    internal async Task ShowAsync(Func<LocalStatus, TrayStatusTarget> open, CancellationToken ct)
    {
        var local = await ReadLocalAsync(pipeName, ct);
        ct.ThrowIfCancellationRequested();
        await ListAsync(local, open(local), ct);
    }

    internal async Task ListAsync(LocalStatus local, TrayStatusTarget view, CancellationToken ct)
    {
        // A publish or removal can finish while an older catalog is still in flight.
        var current = ++revision;
        if (!local.CanList) return;

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, view.Closed);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        TunnelListing listing;
        try
        {
            // The management query must not monopolize either the STA or the serialized control pipe.
            listing = await Task.Run(() => listTunnels(deadline.Token), deadline.Token);
        }
        catch (Exception ex)
        {
            if (lifetime.IsCancellationRequested || current != revision) return;
            writeEvent($"Tray tunnel list failed: {AppLog.ErrorCode(ex)}");
            var reason = ex is OperationCanceledException ? "The request timed out." : ControlServer.ErrorMessage(ex);
            view.SetTunnels([], $"Could not list tunnels: {reason}");
            return;
        }
        if (!lifetime.IsCancellationRequested && current == revision) view.SetTunnels(listing.Tunnels, listing.Error);
    }

    internal static async Task<LocalStatus> ReadLocalAsync(ControlPipe pipeName, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var message = await Control.SendAsync(new(LocalStatus.Command), pipeName, limit.Token);
            return LocalStatus.Parse(message);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException or IOException { InnerException: TimeoutException })
        {
            throw new IOException("The service did not answer the status request in time. Try again.", ex);
        }
    }
}
