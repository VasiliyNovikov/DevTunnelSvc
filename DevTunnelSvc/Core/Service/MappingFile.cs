using System.Text.Json;
using System.Text.Json.Serialization;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal sealed record SavedMapping(string Kind, string Tunnel, int TunnelPort, int LocalPort,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PortProtocol = null) : AppSelection
{
    // An elevated mapping only stores the locator. Older services must not treat it as a plain forward.
    internal static SavedMapping From(Mapping map) =>
        new(map.Kind, map.Tunnel.ToString(), map.TunnelPort, map.LocalPort) { ApprovalId = map.ApprovalId, App = map.App };

    internal Mapping ToMapping()
    {
        if (Kind is not ("host" or "connect" or "host-app" or "host-elevated-app"))
            throw new InvalidDataException("Invalid saved mapping kind.");
        // Older relay hosts (including hosted apps) could explicitly save the raw TCP default.
        if (PortProtocol is not null && (Kind == "connect" || PortProtocol != "auto"))
            throw new InvalidDataException("Invalid saved relay protocol.");
        return CreateMapping(Kind, Tunnel, TunnelPort, LocalPort);
    }
}

internal sealed record SavedMappings(int Version, SavedMapping[] Mappings);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SavedMappings))]
[JsonSerializable(typeof(RelayRegistrations))]
internal sealed partial class MappingJson : JsonSerializerContext;

internal sealed class MappingFile(string stateDirectory)
{
    private const int Version = 1, MaxBytes = 256 * 1024;
    private readonly string path = Path.Combine(stateDirectory, "mappings.json");

    internal Mapping[] Read()
    {
        StateFile.EnsureDirectory(stateDirectory);
        SavedMappings? saved;
        Mapping[] maps;
        try
        {
            saved = StateFile.ReadPrivateJson(path, MappingJson.Default.SavedMappings, MaxBytes,
                "Saved mappings must have mode 0600.", "Saved mappings exceed the storage limit.");
            if (saved?.Version != Version) throw new InvalidDataException("Unsupported mapping file version.");
            maps = Decode(saved.Mappings);
        }
        catch (FileNotFoundException) { return []; }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
        {
            throw new InvalidDataException($"Cannot restore mappings from {path}: {ex.Message}", ex);
        }
        // Migrate both retired entries and renamed tunnels only after validating the entire file.
        if (!saved.Mappings.Select(entry => entry.Tunnel).SequenceEqual(maps.Select(map => map.Tunnel.ToString())))
            Save(maps);
        return maps;
    }

    private static Mapping[] Decode(SavedMapping[] entries)
    {
        if (entries.Contains(null)) throw new InvalidDataException("Empty mapping entry.");
        var maps = entries.Where(entry => !TunnelKey.IsRetired(entry.Tunnel)).Select(entry => entry.ToMapping()).ToArray();
        // Before v0.1.23, client mappings were named by listen port, so several may share a name; the service restores one.
        var hosts = maps.Where(m => m.Host).ToArray();
        if (hosts.DistinctBy(m => m.Name).Count() != hosts.Length) throw new InvalidDataException("Duplicate saved mapping name.");
        return maps;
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
