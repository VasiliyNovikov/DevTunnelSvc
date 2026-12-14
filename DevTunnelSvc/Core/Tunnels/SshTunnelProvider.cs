using System.Net;
using Tmds.Ssh;

namespace DevTunnelSvc.Tunnels;

internal sealed class SshTunnelProvider(SshServer server, SshKeyHome home) : ITunnelProvider
{
    private SshClient Client(PrivateKeyCredential identity)
    {
        var (user, host) = server.Address();
        return new(new SshClientSettings
        {
            HostName = host,
            Port = server.Port,
            UserName = user,
            Credentials = [identity],
            UserKnownHostsFilePaths = [home.KnownHosts],
            GlobalKnownHostsFilePaths = [],
            ConnectTimeout = TimeSpan.FromSeconds(10),
            KeepAliveInterval = TimeSpan.FromSeconds(15),
            AutoConnect = false,
        });
    }

    private Task<SshPeer> ConnectPeerAsync(CancellationToken ct) =>
        SshFileIdentity.WithKeyAsync(home.IdentityFile(server), identity => SshPeer.ConnectAsync(Client(identity), server, ct), ct);

    public Task<string> CreateAsync(string? tunnelId, string? region, CancellationToken cancellation)
    {
        var name = TunnelKey.RequestedName(tunnelId, region);
        return WithCatalogAsync((catalog, ct) => catalog.CreateAsync(name, ct), cancellation);
    }

    public Task<bool> DeleteAsync(TunnelKey key, CancellationToken cancellation) =>
        WithCatalogAsync((catalog, ct) => catalog.DeleteAsync(key, ct), cancellation);

    public Task<IReadOnlyList<TunnelSummary>> ListAsync(CancellationToken cancellation) =>
        WithCatalogAsync((catalog, ct) => catalog.ListAsync(ct), cancellation);

    private async Task<T> WithCatalogAsync<T>(Func<SshCatalog, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var peer = await ConnectPeerAsync(ct);
        return await action(peer.Catalog, ct);
    }

    public Task<ILiveTunnel> OpenAsync(Mapping map, CancellationToken cancellation)
    {
        map.RequireRawTcp();
        return SingleMapping.OpenAsync(ct => ConnectAsync(map, ct), cancellation);
    }

    private async Task<IForward> ConnectAsync(Mapping map, CancellationToken ct)
    {
        var peer = await ConnectPeerAsync(ct);
        try { return await peer.ForwardAsync(map, ct); }
        catch { peer.Dispose(); throw; }
    }
}

internal sealed class SshPeer(SshClient client, SftpClient files, SshCatalog catalog) : IDisposable
{
    internal SshCatalog Catalog => catalog;

    internal static async Task<SshPeer> ConnectAsync(SshClient client, SshServer server, CancellationToken ct)
    {
        SftpClient? files = null;
        try
        {
            await client.ConnectAsync(ct);
            files = await client.OpenSftpClientAsync(ct);
            return new(client, files, await SshCatalog.OpenAsync(files, server, ct));
        }
        catch { files?.Dispose(); client.Dispose(); throw; }
    }

    internal async Task<SshForward> ForwardAsync(Mapping map, CancellationToken ct)
    {
        var remote = await catalog.EndpointAsync(map, ct);
        var local = new IPEndPoint(IPAddress.Loopback, map.LocalPort);
        if (!map.Host)
        {
            var forward = await client.StartForwardAsync(local, remote, ct);
            return new(this, forward, null, forward.Stopped);
        }
        var reverse = await client.StartRemoteForwardAsync(remote, local, ct);
        try { await catalog.PublishAsync(map, ct); }
        catch
        {
            // A cancelled SFTP request may already have published our link on the server.
            try { await UnpublishAsync(map); }
            finally { reverse.Dispose(); }
            throw;
        }
        return new(this, reverse, () => UnpublishAsync(map), reverse.Stopped);
    }

    private async Task UnpublishAsync(Mapping map)
    {
        if (client.Disconnected.IsCancellationRequested) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await catalog.UnpublishAsync(map, deadline.Token);
    }

    public void Dispose() { files.Dispose(); client.Dispose(); }
}

internal sealed class SshForward(SshPeer peer, IDisposable forward, Func<Task>? unpublish,
    CancellationToken stopped) : IForward
{
    public Task Lost { get; } = Task.Delay(Timeout.InfiniteTimeSpan, stopped)
        .ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    public async ValueTask DisposeAsync()
    {
        try { if (unpublish is not null) await unpublish(); }
        finally
        {
            forward.Dispose();
            peer.Dispose();
        }
    }
}
