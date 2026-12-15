using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using DevTunnelSvc.Tunnels;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;

namespace DevTunnelSvc.Apps;

internal sealed class AppTunnel : ILiveTunnel
{
    private readonly ILiveTunnel route;
    private readonly TcpListener listener;
    private readonly IKeyPair key;
    private readonly TraceSource trace = new("DevTunnelSvc.SshApp", SourceLevels.Off);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task serving;
    private readonly Action<string> writeEvent;

    private AppTunnel(ILiveTunnel route, TcpListener listener, IKeyPair key, HostedApp app, AppAccess access, Action<string> writeEvent)
    {
        this.route = route;
        this.listener = listener;
        this.key = key;
        this.writeEvent = writeEvent;
        Fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(key.GetPublicKeyBytes().Span)).TrimEnd('=');
        serving = ServeAsync(app, access, lifetime.Token);
    }

    internal string Fingerprint { get; }
    public string State => route.State;
    public Task ConnectionLost => route.ConnectionLost;
    public Task ReconnectAsync(CancellationToken ct) => route.ReconnectAsync(ct);

    internal static async Task<ILiveTunnel> OpenAsync(Mapping map, HostedApp app, ITunnelProvider provider,
        AppAccess access, Action<string> writeEvent, CancellationToken ct)
    {
        var key = access.OpenHostKey();
        var listener = new TcpListener(IPAddress.Loopback, map.LocalPort);
        try
        {
            app.RequireAvailable();
            // Reserve the exact target before publishing, and keep it reserved through relay reconnects.
            listener.ExclusiveAddressUse = true;
            listener.Start();
            var route = await provider.OpenAsync(map, ct);
            return new AppTunnel(route, listener, key, app, access, writeEvent);
        }
        catch
        {
            listener.Dispose();
            key.Dispose();
            throw;
        }
    }

    private async Task ServeAsync(HostedApp app, AppAccess access, CancellationToken ct)
    {
        List<Task> clients = [];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await AcceptAsync(ct);
                clients.RemoveAll(task => task.IsCompleted);
                if (clients.Count >= 32)
                {
                    client.Dispose();
                    writeEvent("SSH app session limit reached.");
                }
                else clients.Add(ServeClientAsync(client, app, access, ct));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { await Task.WhenAll(clients); }
    }

    private async Task<TcpClient> AcceptAsync(CancellationToken ct)
    {
        while (true)
        {
            try { return await listener.AcceptTcpClientAsync(ct); }
            catch (SocketException ex)
            {
                writeEvent($"SSH app accept failed: {AppLog.ErrorCode(ex)}");
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    private async Task ServeClientAsync(TcpClient client, HostedApp app, AppAccess access, CancellationToken ct)
    {
        using (client)
        using (var session = new AppSession())
        {
            try { await session.RunAsync(client, app, access, key, trace, ct); }
            catch (OperationCanceledException) { /* Peer disconnect, handshake deadline or unhost. */ }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or
                SshConnectionException or SshChannelException or CryptographicException or UnauthorizedAccessException or
                ArgumentException or InvalidDataException or System.ComponentModel.Win32Exception)
            {
                writeEvent($"SSH app session failed: {AppLog.ErrorCode(ex)}");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await route.DisposeAsync(); }
        finally { await StopServingAsync(); }
    }

    private async Task StopServingAsync()
    {
        if (lifetime.IsCancellationRequested) return;
        await lifetime.CancelAsync();
        try { await serving; }
        finally
        {
            listener.Dispose();
            key.Dispose();
            trace.Close();
            lifetime.Dispose();
        }
    }
}
