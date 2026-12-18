using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SavedMapping(string Kind, string Tunnel, int TunnelPort, int LocalPort,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetIp = null) : AppSelection
{
    // An elevated mapping only stores the locator. Older services must not treat it as a plain forward.
    internal static SavedMapping From(Mapping map) =>
        new(map.OpenCommand, map.Tunnel.ToString(), map.TunnelPort, map.LocalPort, map.TargetIp?.ToString())
        { ApprovalId = map.ApprovalId, App = map.App, Ssh = map.Ssh };

    internal Mapping ToMapping() => CreateMapping(Kind, Tunnel, TunnelPort, LocalPort, TargetIp);
}

internal sealed record SavedMappings(int Version, SavedMapping[] Mappings);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SavedMappings))]
[JsonSerializable(typeof(RelayRegistrations))]
internal sealed partial class MappingJson : JsonSerializerContext;

internal sealed class MappingFile(string stateDirectory)
{
    private const int Version = 2, MaxBytes = 256 * 1024;
    private readonly string path = Path.Combine(stateDirectory, "mappings.json");

    internal Mapping[] Read() => Read(MappingJson.Default.SavedMappings, Decode) ?? [];

    internal Mapping[]? Read<T>(JsonTypeInfo<T> type, Func<T, Mapping[]?> decode) where T : class
    {
        StateFile.EnsureDirectory(stateDirectory);
        try
        {
            var saved = StateFile.ReadPrivateJson(path, type, MaxBytes,
                "Saved mappings must have mode 0600.", "Saved mappings exceed the storage limit.");
            var maps = decode(saved ?? throw new InvalidDataException("Missing mapping file contents."));
            if (maps is not null && maps.DistinctBy(map => map.Name).Count() != maps.Length)
                throw new InvalidDataException("Duplicate saved mapping name.");
            return maps;
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
        {
            throw new InvalidDataException($"Cannot restore mappings from {path}: {ex.Message}", ex);
        }
    }

    private static Mapping[] Decode(SavedMappings saved)
    {
        if (saved.Version != Version) throw new InvalidDataException("Unsupported mapping file version.");
        if (saved.Mappings.Contains(null)) throw new InvalidDataException("Empty mapping entry.");
        return [.. saved.Mappings.Select(entry => entry.ToMapping())];
    }

    internal void Save(IEnumerable<Mapping> mappings)
    {
        StateFile.EnsureDirectory(stateDirectory);
        var saved = new SavedMappings(Version, [.. mappings.Select(SavedMapping.From)]);
        if (saved.Mappings.Length == 0)
        {
            File.Delete(path);
            File.Delete(path + ".pending");
            return;
        }
        StateFile.RejectLink(path);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(saved, MappingJson.Default.SavedMappings);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Saved mappings exceed the storage limit.");
        StateFile.WriteAtomically(path, bytes);
    }
}
