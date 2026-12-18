using System.Globalization;
using System.Net;
using System.Net.Sockets;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Tunnels;

internal sealed record TunnelKey(string Server, string Id)
{
    public static TunnelKey Parse(string? value) => value?.Split('/') is [var server, var name]
        ? Relay(server, name) : throw new ArgumentException("Expected a tunnel name or SERVER/NAME, for example azure/web.");

    internal static TunnelKey Relay(string server, string id) => new(RequireName(server), RequireName(id));

    internal static string RequireName(string? name) => name is not null && RelayApi.IsName(name) ? name :
        throw new ArgumentException("Use 1-32 lowercase letters, digits or hyphens, starting with a letter or digit.");

    public override string ToString() => $"{Server}/{Id}";
}

internal sealed record Mapping(bool Host, TunnelKey Tunnel, int TunnelPort, int LocalPort)
{
    // Distinct operations keep older services from silently dropping a target address or SSH settings.
    internal const string HostWithIp = "host-ip";
    internal const string ConfiguredSsh = "host-ssh-configured";
    internal IPAddress? TargetIp { get; init; }
    internal IPEndPoint HostTarget => new(TargetIp ?? IPAddress.Loopback, LocalPort);
    internal string? TargetEndpoint => TargetIp is null ? null : HostTarget.ToString();
    internal HostedApp? App { get; private init; }
    internal Guid? ApprovalId { get; private init; }
    internal bool IsSshServer { get; private init; }
    internal SshOptions? Ssh { get; private init; }
    internal bool HasSshEndpoint => App is not null || ApprovalId.HasValue || IsSshServer;
    internal string Kind => (IsSshServer, ApprovalId.HasValue) switch
    {
        (true, true) => "host-elevated-ssh",
        (true, false) => "host-ssh",
        (false, true) => "host-elevated-app",
        _ when TargetIp is not null => HostWithIp,
        _ => App is not null ? "host-app" : Host ? "host" : "connect"
    };
    internal string OpenCommand => Ssh is null ? Kind : ConfiguredSsh;
    private const string HostPrefix = "host:";
    private const string ClientPrefix = "connect:";
    internal string Role => Host ? "host" : "client";
    // The tunnel port identifies a mapping in either role, so a client maps each tunnel port to one listener.
    public string Name => NameOf(Host, Tunnel.ToString(), TunnelPort);
    internal static string NameOf(bool host, string tunnel, int tunnelPort) => $"{(host ? HostPrefix : ClientPrefix)}{tunnel}:{tunnelPort}";
    private string AppLabel => Kind switch
    {
        "host-ssh" => " (SSH server)",
        "host-elevated-ssh" => " (elevated SSH server)",
        "host-app" => " (SSH app)",
        "host-elevated-app" => " (elevated SSH app)",
        _ => ""
    };
    private string LocalEndpoint => TargetEndpoint ?? $"localhost:{LocalPort}";
    public string Route => Host ? $"{Tunnel}:{TunnelPort} -> {LocalEndpoint}{AppLabel}" : $"{LocalEndpoint} -> {Tunnel}:{TunnelPort}";

    internal static IPAddress ParseTargetIp(string value)
    {
        // TryParse also accepts shortened or octal IPv4 addresses and bracketed IPv6 endpoints with ports.
        if (value.AsSpan().ContainsAny('[', '%') || !IPAddress.TryParse(value, out var address) ||
            (address.AddressFamily == AddressFamily.InterNetwork && address.ToString() != value))
            throw new ArgumentException("Expected an IPv4 or IPv6 address for --target-ip, without a port or interface.");
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            throw new ArgumentException("--target-ip requires a destination, not a wildcard address.");
        return address;
    }

    internal Mapping WithApp(HostedApp? app)
    {
        if (!Host || HasSshEndpoint || app is null) throw new ArgumentException("Missing or invalid hosted application.");
        app.Validate();
        return this with { App = app };
    }

    internal Mapping WithApproval(Guid? id)
    {
        if (!Host || App is not null || Ssh is not null || id is null || id == Guid.Empty) throw new ArgumentException("Missing or invalid app approval.");
        return this with { ApprovalId = id };
    }

    internal Mapping WithSshServer(SshOptions? options = null)
    {
        if (!Host || App is not null || (ApprovalId.HasValue && options is not null)) throw new ArgumentException("Invalid SSH server mapping.");
        if (options is not null) SshOptions.ParseEnvironment(options.Environment);
        return this with { IsSshServer = true, Ssh = options };
    }

    internal Mapping PortOnly() => this with { App = null, ApprovalId = null, IsSshServer = false, Ssh = null };

    // Before v0.1.23, a client mapping's name ended with its listen port.
    internal bool WasNamed(string? name) => !Host && name == $"{ClientPrefix}{Tunnel}:{LocalPort}";

    // 'unhost' and 'disconnect' imply the role, so a reference may omit the prefix that 'status' shows.
    // Preserve an explicit role so the service can point out a command for the other role.
    internal static (bool Host, string Spec) Removal(bool host, string reference) => reference.Split(':') switch
    {
        [_, _] => (host, reference),
        ["host", _, _] => (true, reference[HostPrefix.Length..]),
        ["connect", _, _] => (false, reference[ClientPrefix.Length..]),
        _ => throw new ArgumentException("Expected TUNNEL:PORT.")
    };

    // The host target port or client listen port defaults to the tunnel port that both machines share.
    internal static (string Tunnel, int TunnelPort, int LocalPort) ParsePorts(bool host, string spec)
    {
        var parts = spec.Split(':');
        if (parts.Length is not (2 or 3)) throw Malformed(host);
        var tunnelPort = ParsePort(parts[1], host);
        var localPort = parts.Length == 3 ? ParsePort(parts[2], host) : tunnelPort;
        RequirePorts(tunnelPort, localPort);
        return (parts[0], tunnelPort, localPort);
    }

    private static int ParsePort(string text, bool host) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : throw Malformed(host);

    private static ArgumentException Malformed(bool host) => new(host
        ? "Expected TUNNEL:PORT[:TARGET_PORT], for example web:8080:3000."
        : "Expected TUNNEL:PORT[:LISTEN_PORT], for example web:8080:5000.");

    public static Mapping Create(bool host, string? id, int tunnelPort, int localPort)
    {
        RequirePorts(tunnelPort, localPort);
        return new(host, TunnelKey.Parse(id), tunnelPort, localPort);
    }

    private static void RequirePorts(int tunnelPort, int localPort)
    {
        if (tunnelPort is < 1 or > 65535 || localPort is < 1 or > 65535)
            throw new ArgumentException("Both port numbers must be between 1 and 65535.");
    }
}
