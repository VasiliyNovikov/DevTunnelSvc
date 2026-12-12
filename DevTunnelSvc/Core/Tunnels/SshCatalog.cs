using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Tmds.Ssh;

namespace DevTunnelSvc.Tunnels;

// Each directory is a named tunnel. An exclusive symlink publishes a logical port only after sshd
// has acknowledged its private socket. A registration can reclaim its own socket after a disconnect.
internal sealed class SshCatalog(SftpClient files, string root, SshServer server)
{
    private const UnixFilePermissions Private = UnixFilePermissions.UserRead | UnixFilePermissions.UserWrite | UnixFilePermissions.UserExecute;
    private static readonly Tmds.Ssh.EnumerationOptions NoLinks = new() { FollowFileLinks = false, FollowDirectoryLinks = false };

    internal static async Task<SshCatalog> OpenAsync(SftpClient files, SshServer server, CancellationToken ct)
    {
        var home = await files.GetRealPathAsync(".", ct);
        var root = $"{home.TrimEnd('/')}/.devtunnelsvc";
        await EnsureRootAsync(files, root, ct);
        return new(files, root, server);
    }

    private static async Task EnsureRootAsync(SftpClient files, string root, CancellationToken ct)
    {
        var attributes = await files.GetAttributesAsync(root, followLinks: false, filter: null, ct);
        if (attributes is null)
        {
            try { await files.CreateNewDirectoryAsync(root, permissions: Private, cancellationToken: ct); return; }
            catch (SftpException ex) when (ex.Error == SftpError.Failure)
            {
                // Another machine may have created the catalog at the same time.
                attributes = await files.GetAttributesAsync(root, false, null, ct);
                if (attributes is null) throw;
            }
        }
        if (attributes is not { FileType: UnixFileType.Directory, Permissions: Private })
            throw new IOException("The SSH catalog must be a private directory (mode 0700), not a symlink.");
    }

    internal async Task<string> CreateAsync(string? id, CancellationToken ct)
    {
        var key = TunnelKey.Ssh(server.Name, id ?? Guid.NewGuid().ToString("N"));
        await files.CreateNewDirectoryAsync(DirectoryOf(key), permissions: Private, cancellationToken: ct);
        return key.ToString();
    }

    internal async Task<bool> DeleteAsync(TunnelKey key, CancellationToken ct)
    {
        if (!await ExistsAsync(key, ct)) return false;
        // Never recursively delete another machine's hosted ports. rmdir also checks atomically.
        await files.DeleteDirectoryAsync(DirectoryOf(key), cancellationToken: ct);
        return true;
    }

    internal async Task<IReadOnlyList<TunnelSummary>> ListAsync(CancellationToken ct)
    {
        var rows = new List<TunnelSummary>();
        await foreach (var (name, type) in Entries(root).WithCancellation(ct))
        {
            if (type != UnixFileType.Directory || !SshServer.ValidName(name)) continue;
            var key = TunnelKey.Ssh(server.Name, name);
            List<int> ports = [];
            await foreach (var (port, kind) in Entries(DirectoryOf(key)).WithCancellation(ct))
                if (kind == UnixFileType.SymbolicLink && ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0) ports.Add(n);
            rows.Add(new(key.ToString(), null, null, null, ports));
        }
        return rows;
    }

    private IAsyncEnumerable<(string, UnixFileType)> Entries(string path) => files.GetDirectoryEntriesAsync(path,
        static (ref SftpFileEntry entry) => (entry.FileName.ToString(), entry.FileType), NoLinks);

    private string DirectoryOf(TunnelKey key) => $"{root}/{key.Id}";
    private string PortPath(Mapping map) => string.Create(CultureInfo.InvariantCulture, $"{DirectoryOf(map.Tunnel)}/{map.TunnelPort}");
    private async Task<bool> ExistsAsync(TunnelKey key, CancellationToken ct) =>
        (await files.GetAttributesAsync(DirectoryOf(key), false, null, ct))?.FileType == UnixFileType.Directory;

    private string SocketName(Mapping map)
    {
        var identity = string.Create(CultureInfo.InvariantCulture, $"{server.Owner:N}/{map.Tunnel.Id}/{map.TunnelPort}");
        return ".s-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];
    }

    internal async Task<RemoteUnixEndPoint> EndpointAsync(Mapping map, CancellationToken ct)
    {
        if (!await ExistsAsync(map.Tunnel, ct)) throw new IOException($"SSH tunnel {map.Tunnel} does not exist.");
        var path = map.Host ? $"{root}/{SocketName(map)}" : PortPath(map);
        if (!map.Host && (await files.GetAttributesAsync(path, true, null, ct))?.FileType != UnixFileType.Socket)
            throw new IOException($"SSH tunnel port {map.Tunnel}:{map.TunnelPort} is not hosted.");
        return new(path);
    }

    internal async Task PublishAsync(Mapping map, CancellationToken ct)
    {
        var path = PortPath(map);
        var target = "../" + SocketName(map);
        // OpenSSH's SYMLINK is exclusive. Never replace a different registration's port.
        try { await files.CreateSymbolicLinkAsync(path, target, ct); }
        catch (SftpException ex) when (ex.Error == SftpError.Failure)
        {
            if (await files.GetLinkTargetAsync(path, ct) != target)
                throw new IOException($"SSH tunnel port {map.Tunnel}:{map.TunnelPort} is already hosted.", ex);
        }
    }

    internal async Task UnpublishAsync(Mapping map, CancellationToken ct)
    {
        var path = PortPath(map);
        try
        {
            if (await files.GetLinkTargetAsync(path, ct) == "../" + SocketName(map))
                await files.DeleteFileAsync(path, ct);
        }
        catch (SftpException ex) when (ex.Error == SftpError.NoSuchFile) { /* Publication never completed or was already removed. */ }
        // Older sshd versions leave the socket inode behind after closing its listener.
        await files.DeleteFileAsync($"{root}/{SocketName(map)}", ct);
    }
}
