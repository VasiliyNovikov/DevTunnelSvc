using Microsoft.DevTunnels.Contracts;

namespace DevTunnelSvc.Tunnels;

internal sealed record TunnelKey(string Id, string Cluster)
{
    public static TunnelKey Parse(string? value)
    {
        if (value?.Split('.') is not [var id, var cluster] ||
            !TunnelConstraints.IsValidNewTunnelId(id) || !TunnelConstraints.IsValidClusterId(cluster))
            throw new ArgumentException("Expected a tunnel ID and cluster, for example my-tunnel.use2.");
        return new(id, cluster);
    }

    public override string ToString() => $"{Id}.{Cluster}";

    internal static string RequireId(string? id) => id is not null && TunnelConstraints.IsValidNewTunnelId(id) ? id :
        throw new ArgumentException("Expected a valid tunnel ID without a cluster suffix, for example build-vm.");
}

internal sealed record Mapping(bool Host, TunnelKey Tunnel, int TunnelPort, int LocalPort, string? PortProtocol)
{
    internal string Role => Host ? "host" : "client";
    public string Name => Host ? $"host:{Tunnel}:{TunnelPort}" : $"connect:{Tunnel}:{LocalPort}";
    public string Route => Host ? $"{Tunnel}:{TunnelPort} -> localhost:{LocalPort}" : $"localhost:{LocalPort} -> {Tunnel}:{TunnelPort}";

    public static Mapping Create(bool host, string? id, int tunnelPort, int localPort, string? portProtocol = null)
    {
        if (tunnelPort is < 1 or > 65535 || localPort is < 1 or > 65535)
            throw new ArgumentException("Both port numbers must be between 1 and 65535.");
        return new(host, TunnelKey.Parse(id), tunnelPort, localPort, NormalizeProtocol(host, portProtocol));
    }

    private static string? NormalizeProtocol(bool host, string? value)
    {
        if (value is null) return null;
        if (!host) throw new ArgumentException("Only host mappings accept a port protocol.");
        var protocol = value.ToLowerInvariant();
        return protocol is TunnelProtocol.Auto or TunnelProtocol.Http or TunnelProtocol.Https ? protocol
            : throw new ArgumentException("Unsupported port protocol. Use 'auto', 'http', or 'https'.");
    }
}
