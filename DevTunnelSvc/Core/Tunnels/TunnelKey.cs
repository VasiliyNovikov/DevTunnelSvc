using System.Globalization;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Protocol;
using Microsoft.DevTunnels.Contracts;

namespace DevTunnelSvc.Tunnels;

internal sealed record TunnelKey(string Id, string? Cluster, string? Server = null, bool IsRelay = false)
{
    public static TunnelKey Parse(string? value)
    {
        if (value?.Split('/') is ["ssh", var server, var name]) return Ssh(server, name);
        if (value?.Split('/') is ["relay", var alias, var tunnel]) return Relay(alias, tunnel);
        if (value?.Split('.') is not [var id, var cluster] ||
            !TunnelConstraints.IsValidNewTunnelId(id) || !TunnelConstraints.IsValidClusterId(cluster))
            throw new ArgumentException("Expected a tunnel ID and cluster (my-tunnel.use2), ssh/SERVER/NAME or relay/SERVER/NAME.");
        return new(id, cluster);
    }

    internal static TunnelKey Ssh(string server, string id) => new(RequireName(id), null, RequireName(server));
    internal static TunnelKey Relay(string server, string id) => new(RequireName(id), null, RequireName(server), IsRelay: true);

    internal static string RequireName(string? name) => name is not null && RelayApi.IsName(name) ? name :
        throw new ArgumentException("Use 1-32 lowercase letters, digits or hyphens, starting with a letter or digit.");

    internal static string? RequestedName(string? name, string? region)
    {
        if (region is not null) throw new ArgumentException("Custom servers do not have Microsoft Dev Tunnels regions.", nameof(region));
        return name is null ? null : RequireName(name);
    }

    public override string ToString() => Server is null ? $"{Id}.{Cluster}" : $"{(IsRelay ? "relay" : "ssh")}/{Server}/{Id}";

    internal static string RequireId(string? id) => id is not null && TunnelConstraints.IsValidNewTunnelId(id) ? id :
        throw new ArgumentException("Expected a valid tunnel ID without a cluster suffix, for example build-vm.");
}

internal sealed record Mapping(bool Host, TunnelKey Tunnel, int TunnelPort, int LocalPort, string? PortProtocol)
{
    internal static readonly string[] SupportedProtocols = [TunnelProtocol.Auto, TunnelProtocol.Http, TunnelProtocol.Https];
    internal HostedApp? App { get; init; }
    internal Guid? ApprovalId { get; private init; }
    internal bool HostsApp => App is not null || ApprovalId.HasValue;
    internal string Kind => ApprovalId.HasValue ? "host-elevated-app" : App is not null ? "host-app" : Host ? "host" : "connect";
    private const string HostPrefix = "host:";
    private const string ClientPrefix = "connect:";
    internal string Role => Host ? "host" : "client";
    // The tunnel port identifies a mapping in either role, so a client maps each tunnel port to one listener.
    public string Name => $"{(Host ? HostPrefix : ClientPrefix)}{Tunnel}:{TunnelPort}";
    private string AppLabel => ApprovalId.HasValue ? " (elevated SSH app)" : App is not null ? " (SSH app)" : "";
    public string Route => Host ? $"{Tunnel}:{TunnelPort} -> localhost:{LocalPort}{AppLabel}" : $"localhost:{LocalPort} -> {Tunnel}:{TunnelPort}";

    internal Mapping WithApp(HostedApp? app)
    {
        if (!Host || app is null) throw new ArgumentException("Missing hosted application.");
        RequireRawTcp();
        app.Validate();
        return this with { App = app, PortProtocol = TunnelProtocol.Auto };
    }

    internal Mapping WithApproval(Guid? id)
    {
        if (!Host || App is not null || id is null || id == Guid.Empty) throw new ArgumentException("Missing or invalid app approval.");
        RequireRawTcp();
        return this with { ApprovalId = id, PortProtocol = TunnelProtocol.Auto };
    }

    internal Mapping PortOnly() => this with { App = null, ApprovalId = null };

    internal void RequireRawTcp()
    {
        if (PortProtocol is not (null or "auto")) throw new ArgumentException("Custom tunnels forward raw TCP; use --protocol auto or omit it.");
    }

    // Before v0.1.23, a client mapping's name ended with its listen port.
    internal bool WasNamed(string? name) => !Host && name == $"{ClientPrefix}{Tunnel}:{LocalPort}";

    // 'unhost' and 'disconnect' imply the role, so a reference may omit the prefix that 'status' shows.
    // A prefixed name passes through unchanged, so the service can point out a command for the other role.
    public static string NameOf(bool host, string reference) =>
        reference.StartsWith(HostPrefix, StringComparison.Ordinal) || reference.StartsWith(ClientPrefix, StringComparison.Ordinal)
            ? reference : (host ? HostPrefix : ClientPrefix) + reference;

    // TUNNEL:PORT[:LOCAL_PORT] starts with the tunnel port that both machines share. The local port on this machine,
    // the host's target or the client's listener, defaults to the tunnel port.
    public static Mapping Parse(bool host, string spec, string? portProtocol = null)
    {
        var parts = spec.Split(':');
        if (parts.Length is not (2 or 3)) throw Malformed(host);
        var tunnelPort = ParsePort(parts[1], host);
        var localPort = parts.Length == 3 ? ParsePort(parts[2], host) : tunnelPort;
        return Create(host, parts[0], tunnelPort, localPort, portProtocol);
    }

    private static int ParsePort(string text, bool host) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : throw Malformed(host);

    private static ArgumentException Malformed(bool host) => new(host
        ? "Expected TUNNEL:PORT[:TARGET_PORT], for example blue-tunnel.use2:8080:3000."
        : "Expected TUNNEL:PORT[:LISTEN_PORT], for example blue-tunnel.use2:8080:5000.");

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
        return SupportedProtocols.Contains(protocol) ? protocol
            : throw new ArgumentException("Unsupported port protocol. Use 'auto', 'http', or 'https'.");
    }
}
