using System.Text.Json;
using System.Text.Json.Serialization;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Updates;

internal static class UpgradeMappingsV1
{
    internal static void Run(string directory, Action<string> report)
    {
        var file = new MappingFile(directory);
        var maps = file.Read(MappingsV1Json.Default.MappingsV1, saved => Upgrade(saved, report));
        if (maps is not null) file.Save(maps);
    }

    private static Mapping[]? Upgrade(MappingsV1 saved, Action<string> report)
    {
        if (saved.Version != 1) return null;
        var entries = saved.Mappings.Deserialize(MappingsV1Json.Default.MappingV1Array)
            ?? throw new InvalidDataException("Missing saved mappings.");
        var clients = new HashSet<string>(StringComparer.Ordinal);
        var maps = new List<Mapping>();
        foreach (var entry in entries)
        {
            if (entry is null) throw new InvalidDataException("Empty mapping entry.");
            if (IsRetired(entry.Tunnel)) continue;
            var map = entry.Upgrade();
            // Before v0.1.23 several listeners could share a tunnel port. Keep the first.
            if (map.Host || clients.Add(map.Name)) maps.Add(map);
            else report("Skipped a saved client mapping that repeats a tunnel port.");
        }
        return [.. maps];
    }

    internal static bool IsRetired(string value) => value.Split('/') is ["ssh", { Length: > 0 }, { Length: > 0 }] ||
        (!value.Contains('/') && value.Split('.') is [{ Length: > 0 }, { Length: > 0 }]);
}

internal sealed record MappingsV1(int Version, JsonElement Mappings);

internal sealed record MappingV1(string Kind, string Tunnel, int TunnelPort, int LocalPort, string? PortProtocol = null) : AppSelection
{
    internal Mapping Upgrade()
    {
        if (PortProtocol is not null && (Kind == "connect" || PortProtocol != "auto"))
            throw new InvalidDataException("Invalid saved relay protocol.");
        if (Tunnel.Split('/') is not ["relay", var server, var name])
            throw new InvalidDataException("Invalid saved relay tunnel.");
        return CreateMapping(Kind, $"{server}/{name}", TunnelPort, LocalPort);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(MappingsV1))]
[JsonSerializable(typeof(MappingV1[]))]
internal sealed partial class MappingsV1Json : JsonSerializerContext;
