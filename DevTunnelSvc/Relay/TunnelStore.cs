using System.Collections.Concurrent;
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

internal interface ITunnelStore : IDisposable
{
    bool TryAcquire();
    IEnumerable<SavedTunnel> Read();
    bool TrySave(SavedTunnel saved);
    bool TryDelete(long user, string name);
}

internal sealed partial class TunnelStore(string root, ILogger logger) : ITunnelStore
{
    private const int WouldBlock = 11, SharingViolation = unchecked((int)0x80070020);
    // POSIX record locks belong to the process. Even closing a second handle can release them.
    private static readonly ConcurrentDictionary<string, byte> Owned = new(StringComparer.Ordinal);
    private readonly string lockPath = Path.Combine(root, "catalog.lock");
    private readonly Lock lifetime = new();
    private FileStream? lease;
    private bool disposed;

    public bool TryAcquire()
    {
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (lease is not null) return true;
            if (!Owned.TryAdd(lockPath, 0)) return false;
            try { return TryLockFile(); }
            finally { if (lease is null) Owned.TryRemove(lockPath, out _); }
        }
    }

    private bool TryLockFile()
    {
        FileStream? file = null;
        try
        {
            // FileShare.None is best-effort on Linux and can ignore SMB lock conflicts.
            var share = OperatingSystem.IsLinux() ? FileShare.ReadWrite : FileShare.None;
            file = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, share);
            if (OperatingSystem.IsLinux()) file.Lock(0, 1);
            lease = file;
            return true;
        }
        catch (IOException ex) when (ex.HResult is WouldBlock or SharingViolation) { return false; }
        // CIFS can report EACCES on the lock, not just EAGAIN. Never mask a failed open.
        catch (UnauthorizedAccessException) when (file is not null) { return false; }
        finally { if (lease is null) file?.Dispose(); }
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            disposed = true;
            if (lease is null) return;
            lease.Dispose();
            lease = null;
            Owned.TryRemove(lockPath, out _);
        }
    }

    private static string FileName(long user, string name) => FormattableString.Invariant($"{user}.{name}.tunnel.json");

    public IEnumerable<SavedTunnel> Read()
    {
        foreach (var path in Directory.EnumerateFiles(root, "*.tunnel.json"))
            if (ReadFile(path) is { } saved) yield return saved;
    }

    private static SavedTunnel? ReadFile(string path)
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
        catch (FileNotFoundException) { return null; }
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
        try
        {
            lock (lifetime)
            {
                if (lease is null) throw new InvalidOperationException("The relay does not own the tunnel directory.");
                change();
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WriteFailed(logger, ex.GetType().Name);
            return false;
        }
    }

    [LoggerMessage(LogLevel.Error, "Cannot update relay tunnel data ({Reason}).")]
    private static partial void WriteFailed(ILogger logger, string reason);
}
