using System.Text.Json.Serialization;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal sealed record LocalStatus(bool SignedIn, LocalMappingStatus[] Mappings, bool HasSshServers = false, bool HasRelays = false)
{
    internal const string Command = "status-details";
    [JsonIgnore] internal bool CanList => SignedIn || HasSshServers || HasRelays;
}

internal sealed record LocalMappingStatus(bool Host, string Tunnel, int TunnelPort, int LocalPort, string State)
{
    internal static LocalMappingStatus From(MappingSession session) =>
        new(session.Map.Host, session.Map.Tunnel.ToString(), session.Map.TunnelPort, session.Map.LocalPort, session.State);
}

[JsonSourceGenerationOptions(RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(LocalStatus))]
[JsonSerializable(typeof(DesktopStatus))]
[JsonSerializable(typeof(TunnelListing))]
[JsonSerializable(typeof(TunnelSummary[]))]
internal sealed partial class StatusJson : JsonSerializerContext;
