using System.Text.Json;
using System.Text.Json.Serialization;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal sealed record SavedMapping(string Kind, string Tunnel, int TunnelPort, int LocalPort,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PortProtocol = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HostedApp? App { get; init; }

    // Old services must not restore an app as an ordinary forward to an unowned port.
    internal static SavedMapping From(Mapping map) => new(map.App is not null ? "host-app" : map.Host ? "host" : "connect", map.Tunnel.ToString(),
        map.TunnelPort, map.LocalPort, map.PortProtocol)
    { App = map.App };

    internal Mapping ToMapping()
    {
        if (Kind is not ("host" or "connect" or "host-app") || (Kind == "host-app") != (App is not null))
            throw new InvalidDataException("Invalid saved mapping kind or application.");
        var map = Mapping.Create(Kind != "connect", Tunnel, TunnelPort, LocalPort, PortProtocol);
        return App is null ? map : map.WithApp(App);
    }
}

internal sealed record SavedMappings(int Version, SavedMapping[] Mappings);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SavedMappings))]
[JsonSerializable(typeof(ServerRegistrations))]
[JsonSerializable(typeof(RelayRegistrations))]
internal sealed partial class MappingJson : JsonSerializerContext;

internal sealed class MappingFile(string stateDirectory)
{
    private const int Version = 1, MaxBytes = 256 * 1024;
    private readonly string path = Path.Combine(stateDirectory, "mappings.json");
    private readonly string enrollment = Path.Combine(stateDirectory, "import-mappings.once");
    internal bool ImportPending => File.Exists(enrollment);
    internal void FinishImport() => File.Delete(enrollment);
    internal static Mapping[] Imported(SavedMapping[] entries) => Decode(new(Version, entries));

    internal Mapping[] Read()
    {
        StateFile.EnsureDirectory(stateDirectory);
        try
        {
            return Decode(StateFile.ReadPrivateJson(path, MappingJson.Default.SavedMappings, MaxBytes,
                "Saved mappings must have mode 0600.", "Saved mappings exceed the storage limit."));
        }
        catch (FileNotFoundException) { return []; }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
        {
            throw new InvalidDataException($"Cannot restore mappings from {path}: {ex.Message}", ex);
        }
    }

    private static Mapping[] Decode(SavedMappings? saved)
    {
        if (saved?.Version != Version) throw new InvalidDataException("Unsupported mapping file version.");
        var maps = saved.Mappings.Select(entry => entry?.ToMapping() ?? throw new InvalidDataException("Empty mapping entry.")).ToArray();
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
