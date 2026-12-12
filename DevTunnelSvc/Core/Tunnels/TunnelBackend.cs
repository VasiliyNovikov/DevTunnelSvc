using System.Net.Http.Headers;
using Microsoft.DevTunnels.Connections;
using Microsoft.DevTunnels.Contracts;
using Microsoft.DevTunnels.Management;

namespace DevTunnelSvc.Tunnels;

internal interface ILiveTunnel : IAsyncDisposable
{
    string State { get; }
    Task ConnectionLost { get; }
    Task ReconnectAsync(CancellationToken ct);
}

internal interface ITunnelProvider
{
    Task<string> CreateAsync(string? tunnelId, string? region, CancellationToken cancellation);
    Task<IReadOnlyList<TunnelSummary>> ListAsync(CancellationToken cancellation);
    Task<bool> DeleteAsync(TunnelKey key, CancellationToken cancellation);
    Task<ILiveTunnel> OpenAsync(Mapping map, CancellationToken cancellation);
}

internal interface ICloudTunnelProvider : ITunnelProvider
{
    Task<IReadOnlyList<TunnelRegion>> ListRegionsAsync(CancellationToken cancellation);
}

internal sealed class TunnelBackend : ICloudTunnelProvider, IAsyncDisposable
{
    private readonly TunnelManagementClient management;
    private readonly RegionCatalog regions;
    private readonly RelayConnections relays;

    public TunnelBackend(Func<Task<string>> userToken, HttpMessageHandler? handler = null, ITunnelRelayStreamFactory? transport = null,
        Func<string?, CancellationToken, Task<TimeSpan?>>? measureLatency = null, Action<string>? writeEvent = null)
    {
        management = new(new ProductInfoHeaderValue("DevTunnelSvc", CliApplication.Version),
            async () => new AuthenticationHeaderValue(TunnelAuthenticationSchemes.GitHub, await userToken()),
            tunnelServiceUri: null, httpHandler: handler);
        regions = new(management, measureLatency);
        relays = new(management, transport, writeEvent);
    }

    public async Task<string> CreateAsync(string? tunnelId, string? region, CancellationToken cancellation)
    {
        // Without a cluster, the SDK asks the service to recommend one.
        var tunnel = new Tunnel { TunnelId = tunnelId, ClusterId = region is null ? null : await regions.FindAsync(region, cancellation) };
        var created = await management.CreateTunnelAsync(tunnel, options: null, cancellation);
        return TunnelKey.Parse($"{created.TunnelId}.{created.ClusterId}").ToString();
    }

    public Task<IReadOnlyList<TunnelRegion>> ListRegionsAsync(CancellationToken cancellation) => regions.ListAsync(cancellation);

    public async Task<IReadOnlyList<TunnelSummary>> ListAsync(CancellationToken cancellation)
    {
        // The cross-region listing returns empty port lists even when ports are requested, so read each tunnel
        // from its own cluster. A tunnel deleted in between reads as null and is skipped.
        var listed = await management.ListTunnelsAsync(clusterId: null, domain: null, options: null, ownedTunnelsOnly: null, cancellation);
        var tunnels = await Task.WhenAll(listed.Select(tunnel =>
            management.GetTunnelAsync(tunnel, new TunnelRequestOptions { IncludePorts = true }, cancellation)));
        return tunnels.OfType<Tunnel>().Select(Summarize).ToArray();
    }

    // Keep the service's ID verbatim: older generated IDs are valid tunnels that TunnelKey rejects as new IDs.
    private static TunnelSummary Summarize(Tunnel tunnel) => new($"{tunnel.TunnelId}.{tunnel.ClusterId}",
        tunnel.Status?.HostConnectionCount?.Current, tunnel.Status?.ClientConnectionCount?.Current,
        tunnel.Expiration, (tunnel.Ports ?? []).Select(port => (int)port.PortNumber).ToArray());

    public Task<bool> DeleteAsync(TunnelKey key, CancellationToken cancellation) =>
        management.DeleteTunnelAsync(Identify(key), options: null, cancellation);

    public Task<ILiveTunnel> OpenAsync(Mapping map, CancellationToken cancellation) =>
        relays.OpenAsync(map, ct => GetTunnelAsync(map, ct), cancellation);

    private async Task<Tunnel> GetTunnelAsync(Mapping map, CancellationToken cancellation)
    {
        var scope = map.Host ? TunnelAccessScopes.Host : TunnelAccessScopes.Connect;
        var options = new TunnelRequestOptions { TokenScopes = [scope], IncludePorts = true };
        return await management.GetTunnelAsync(Identify(map.Tunnel), options, cancellation)
            ?? throw new InvalidOperationException($"Tunnel {map.Tunnel} was not found.");
    }

    private static Tunnel Identify(TunnelKey key) => new() { TunnelId = key.Id, ClusterId = key.Cluster };

    public async ValueTask DisposeAsync()
    {
        // Host connections delete their relay endpoints through the management client, so close them first.
        await relays.DisposeAsync();
        await management.DisposeAsync();
    }
}
