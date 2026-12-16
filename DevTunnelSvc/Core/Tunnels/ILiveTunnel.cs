namespace DevTunnelSvc.Tunnels;

internal delegate Task<ILiveTunnel> OpenTunnel(Mapping map, CancellationToken ct);

internal interface ILiveTunnel : IAsyncDisposable
{
    string State { get; }
    Task ConnectionLost { get; }
    Task ReconnectAsync(CancellationToken ct);
}
