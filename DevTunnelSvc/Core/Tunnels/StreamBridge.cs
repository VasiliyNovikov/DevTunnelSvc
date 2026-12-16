namespace DevTunnelSvc.Tunnels;

internal static class StreamBridge
{
    // Like the SDK's forwarder, close both directions when either side ends the connection.
    internal static async Task CopyAsync(Stream channel, Stream target, CancellationToken ct)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task[] copies = [channel.CopyToAsync(target, ending.Token), target.CopyToAsync(channel, ending.Token)];
        await Task.WhenAny(copies);
        await ending.CancelAsync();
        await Task.WhenAll(copies).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
