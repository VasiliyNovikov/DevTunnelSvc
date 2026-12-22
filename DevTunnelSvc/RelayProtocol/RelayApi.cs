using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DevTunnelSvc.Protocol;

internal static partial class RelayApi
{
    internal const string ClientId = "Ov23liXkm3YxtjzUFxr4";
    internal const string Version = "v1";
    internal const string Root = "/api/" + Version;
    internal const string Exchange = Root + "/auth/exchange";
    internal const string Tunnels = Root + "/tunnels";
    internal const int TokenLifetimeSeconds = 15 * 60;
    internal const int PortLimit = 32;
    internal const int StreamLimit = 64;
    internal static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,31}\z")]
    private static partial Regex NamePattern();

    internal static bool IsName(string? name) => name is not null && NamePattern().IsMatch(name);
}

internal sealed record TunnelAllocation(string? Name);
internal sealed record RelayPortTraffic(int Port, long Bytes);

// Ports is always the live routing catalog. PortTraffic can also describe the last offline set.
internal sealed record RelayTunnel(string Name, bool Hosted, int[] Ports, int Connections, long Bytes, DateTimeOffset? ExpiresAt,
    RelayPortTraffic[]? PortTraffic = null);
internal sealed record RelayNotice(Guid Id, int Port);

internal sealed record RelayRenewal(string? PreviousToken)
{
    public override string ToString() => "[relay renewal]";
}

internal sealed record RelayAccess(string Token, int ExpiresIn)
{
    public string? Login { get; init; }
    public override string ToString() => "[relay access]";
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(TunnelAllocation))]
[JsonSerializable(typeof(RelayTunnel))]
[JsonSerializable(typeof(RelayTunnel[]))]
[JsonSerializable(typeof(RelayNotice))]
[JsonSerializable(typeof(RelayRenewal))]
[JsonSerializable(typeof(RelayAccess))]
internal sealed partial class RelayJson : JsonSerializerContext;
