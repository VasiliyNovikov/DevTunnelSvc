using System.Text.Json;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal sealed record ServerRegistrations(int Version, SshServer[] Servers);

internal sealed class SshServers(string directory, bool serviceOwnedKeys = false)
{
    private const int MaxServers = 32, MaxBytes = 128 * 1024;
    private readonly string path = Path.Combine(directory, "ssh-servers.json");
    // The control pipe serializes writers; the tray reads immutable snapshots independently.
    private volatile SshServer[] entries = Load(directory, serviceOwnedKeys);
    internal IReadOnlyList<SshServer> All => entries;

    internal SshServer Get(string name) => Array.Find(entries, s => s.Name == name) ??
        throw new ArgumentException($"Unknown SSH server '{name}'. Use 'server list'.");

    internal string List() => entries.Length == 0 ? "No SSH servers registered." :
        string.Join(Environment.NewLine, entries.Select(s => $"{s.Name}  {s.Destination}  port {s.Port}"));

    internal string Add(SshServer server)
    {
        server.Validate(serviceOwnedKeys);
        if (entries.Any(s => s.Name == server.Name)) throw new ArgumentException($"SSH server '{server.Name}' already exists.");
        if (entries.Length >= MaxServers) throw new InvalidOperationException("SSH server registration limit reached.");
        Save([.. entries, server]);
        return $"Registered SSH server {server.Name}.";
    }

    internal string Remove(string name)
    {
        var server = Get(name);
        Save([.. entries.Where(s => s != server)]);
        return $"Removed local SSH server registration {name}.";
    }

    private void Save(SshServer[] servers)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new ServerRegistrations(1, servers), MappingJson.Default.ServerRegistrations);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("SSH registrations exceed the storage limit.");
        StateFile.EnsureDirectory(directory);
        StateFile.RejectLink(path);
        StateFile.WriteAtomically(path, bytes);
        entries = servers;
    }

    private static SshServer[] Load(string directory, bool serviceOwnedKeys)
    {
        var path = Path.Combine(directory, "ssh-servers.json");
        StateFile.EnsureDirectory(directory);
        try
        {
            var saved = StateFile.ReadPrivateJson(path, MappingJson.Default.ServerRegistrations, MaxBytes,
                "SSH registrations must have mode 0600.", "SSH registrations exceed the storage limit.");
            if (saved is not { Version: 1 } || saved.Servers.Length > MaxServers) throw new InvalidDataException("Invalid SSH registrations.");
            foreach (var server in saved.Servers) (server ?? throw new InvalidDataException("Missing SSH registration.")).Validate(serviceOwnedKeys);
            if (saved.Servers.DistinctBy(s => s.Name).Count() != saved.Servers.Length) throw new InvalidDataException("Duplicate SSH server names.");
            return saved.Servers;
        }
        catch (FileNotFoundException) { return []; }
    }
}
