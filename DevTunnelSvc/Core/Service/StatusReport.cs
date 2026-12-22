using System.Text.Json;
using System.Text.Json.Serialization;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal sealed record LocalServerStatus(string Name, bool SignedIn, string Origin)
{
    // A local generation, not a credential. Don't let a stale form operate on a replacement sign-in.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid SignInId { get; init; }

    internal static LocalServerStatus From(RelayTunnelProvider relay)
    {
        var id = relay.Login.SignInId;
        return new(relay.Server.Name, id.HasValue, relay.Server.Origin.AbsoluteUri)
        {
            SignInId = id.GetValueOrDefault()
        };
    }
}

internal sealed record LocalStatus(bool SignedIn, LocalMappingStatus[] Mappings, bool HasRelays = false)
{
    internal const string Command = "status-details";
    public LocalServerStatus[] Servers { get; init; } = [];
    [JsonIgnore] internal bool CanList => SignedIn || HasRelays;

    internal static string Describe(RelayServers relays, IEnumerable<MappingSession> sessions)
    {
        // A registered server may have no tunnels yet. Keep the default first and never include grants.
        var servers = relays.All.Select(LocalServerStatus.From).ToArray();
        var status = new LocalStatus(servers.Any(s => s.SignedIn), [.. sessions.Select(LocalMappingStatus.From)], servers.Length != 0)
        {
            Servers = servers
        };
        return JsonSerializer.Serialize(status, StatusJson.Default.LocalStatus);
    }

    internal static LocalStatus Parse(string message)
    {
        var local = JsonSerializer.Deserialize(message, StatusJson.Default.LocalStatus);
        return local is not null && !local.Mappings.Contains(null) && !local.Servers.Contains(null)
            ? local : throw new InvalidDataException("Invalid service status report.");
    }
}

internal sealed record LocalMappingStatus(bool Host, string Tunnel, int TunnelPort, int LocalPort, string State)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetEndpoint { get; init; }
    internal string Name => Mapping.NameOf(Host, Tunnel, TunnelPort);
    internal string LocalEndpoint => TargetEndpoint ?? $"localhost:{LocalPort}";

    internal static LocalMappingStatus From(MappingSession session) =>
        new(session.Map.Host, session.Map.Tunnel.ToString(), session.Map.TunnelPort, session.Map.LocalPort, session.State)
        {
            Kind = session.Map.HasSshEndpoint ? session.Map.Kind : null,
            TargetEndpoint = session.Map.TargetEndpoint
        };
}

[JsonSourceGenerationOptions(RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(LocalStatus))]
internal sealed partial class StatusJson : JsonSerializerContext;
