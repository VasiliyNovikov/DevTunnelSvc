using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal sealed record TunnelListing(IReadOnlyList<TunnelSummary> Tunnels, string? Error = null)
{
    internal static async Task<TunnelListing> ReadAsync(IReadOnlyList<RelayTunnelProvider> relays, CancellationToken ct)
    {
        if (relays.Count == 0) return new([], RelayServers.NoneRegistered);
        var results = await Task.WhenAll(relays.Select(relay => ReadRelayAsync(relay, ct)));
        var errors = results.Select(r => r.Error).OfType<string>().ToArray();
        return new([.. results.SelectMany(r => r.Tunnels)], errors.Length == 0 ? null : string.Join(Environment.NewLine, errors));
    }

    private static async Task<TunnelListing> ReadRelayAsync(RelayTunnelProvider relay, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try { return new(await relay.ListAsync(deadline.Token)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new([], $"Tunnel list timed out on {relay.Server.Name}."); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new([], $"Could not list tunnels on {relay.Server.Name}: {ControlServer.ErrorMessage(ex)}");
        }
    }
}
