using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.RelayClient;

internal sealed class SingleMapping(RelayTransport relay, Mapping map) : ILiveTunnel
{
    private volatile RelayListener? current;
    public string State => current is { Lost.IsCompleted: false } ? "Connected" : "Disconnected";
    public Task ConnectionLost => current?.Lost ?? Task.CompletedTask;

    internal static async Task<ILiveTunnel> OpenAsync(RelayTransport relay, Mapping map, CancellationToken ct)
    {
        var mapping = new SingleMapping(relay, map);
        await mapping.ReconnectAsync(ct);
        return mapping;
    }

    public async Task ReconnectAsync(CancellationToken ct)
    {
        await DisposeAsync();
        current = await RelayListener.StartAsync(relay, map, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref current, null) is { } previous) await previous.DisposeAsync();
    }
}
