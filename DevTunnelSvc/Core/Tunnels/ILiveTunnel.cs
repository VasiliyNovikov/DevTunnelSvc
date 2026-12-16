namespace DevTunnelSvc.Tunnels;

internal interface ILiveTunnel : IAsyncDisposable
{
    string State { get; }
    Task ConnectionLost { get; }
    Task ReconnectAsync(CancellationToken ct);
}
