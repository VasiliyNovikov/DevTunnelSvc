namespace DevTunnelSvc.Tunnels;

internal interface IForward : IAsyncDisposable
{
    Task Lost { get; }
}

internal sealed class SingleMapping : ILiveTunnel
{
    private readonly Func<CancellationToken, Task<IForward>> connect;
    private volatile IForward? current;
    public string State => current is { Lost.IsCompleted: false } ? "Connected" : "Disconnected";
    public Task ConnectionLost => current?.Lost ?? Task.CompletedTask;

    private SingleMapping(Func<CancellationToken, Task<IForward>> connect) => this.connect = connect;

    internal static async Task<ILiveTunnel> OpenAsync(Func<CancellationToken, Task<IForward>> connect, CancellationToken ct)
    {
        var mapping = new SingleMapping(connect);
        await mapping.ReconnectAsync(ct);
        return mapping;
    }

    public async Task ReconnectAsync(CancellationToken ct)
    {
        await DisposeAsync();
        current = await connect(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref current, null) is { } previous) await previous.DisposeAsync();
    }
}
