using System.Text.Json;
using System.Text.Json.Serialization;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Relay;

internal sealed record SavedTunnel(int Version, long User, string Name, DateTimeOffset ExpiresAt, int[] LastPorts,
    Dictionary<int, long> PortBytes)
{
    internal bool IsValid() =>
        Version == 1 && User > 0 && RelayApi.IsName(Name) && LastPorts.Length <= RelayApi.PortLimit &&
        LastPorts.All(ValidPort) && LastPorts.SequenceEqual(LastPorts.Distinct().Order()) &&
        PortBytes.All(entry => ValidPort(entry.Key) && entry.Value >= 0);

    private static bool ValidPort(int port) => port is > 0 and <= 65535;
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SavedTunnel))]
internal sealed partial class TunnelJson : JsonSerializerContext;

internal interface ITunnelStore
{
    IEnumerable<SavedTunnel> Read();
    bool TrySave(SavedTunnel saved);
    bool TryDelete(long user, string name);
}

internal sealed partial class TunnelStore(string root, ILogger logger) : ITunnelStore
{
    private static string FileName(long user, string name) => FormattableString.Invariant($"{user}.{name}.tunnel.json");

    public IEnumerable<SavedTunnel> Read()
    {
        foreach (var path in Directory.EnumerateFiles(root, "*.tunnel.json"))
            yield return ReadFile(path);
    }

    private static SavedTunnel ReadFile(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            // Even a tunnel that has used every TCP port fits within two MiB.
            if (file.Length <= 2 * 1024 * 1024)
            {
                var saved = JsonSerializer.Deserialize(file, TunnelJson.Default.SavedTunnel);
                if (saved is not null && saved.IsValid() && FileName(saved.User, saved.Name) == Path.GetFileName(path))
                    return saved;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidDataException($"Cannot read relay tunnel data ({ex.GetType().Name}).");
        }
        throw new InvalidDataException("Invalid saved relay tunnel.");
    }

    public bool TrySave(SavedTunnel saved) => TryUpdate(() =>
        RelayFiles.WriteAtomically(Path.Combine(root, FileName(saved.User, saved.Name)),
            JsonSerializer.SerializeToUtf8Bytes(saved, TunnelJson.Default.SavedTunnel)));

    public bool TryDelete(long user, string name) =>
        TryUpdate(() => File.Delete(Path.Combine(root, FileName(user, name))));

    private bool TryUpdate(Action change)
    {
        try { change(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WriteFailed(logger, ex.GetType().Name);
            return false;
        }
    }

    [LoggerMessage(LogLevel.Error, "Cannot update relay tunnel data ({Reason}).")]
    private static partial void WriteFailed(ILogger logger, string reason);
}
