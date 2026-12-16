using System.Net;
using System.Net.Sockets;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Apps;

internal sealed class AppTunnel : ILiveTunnel
{
    internal const int SessionLimit = 32;
    private readonly ILiveTunnel route;
    private readonly TcpListener listener;
    private readonly IAppEndpoint endpoint;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task serving;
    private readonly Action<string> writeEvent;

    private AppTunnel(ILiveTunnel route, TcpListener listener, IAppEndpoint endpoint, Action<string> writeEvent)
    {
        this.route = route;
        this.listener = listener;
        this.endpoint = endpoint;
        this.writeEvent = writeEvent;
        serving = ServeAsync(lifetime.Token);
    }

    internal string Fingerprint => endpoint.Fingerprint;
    internal Task? ApprovalEnded => endpoint.Ended;
    public string State => route.State;
    public Task ConnectionLost => route.ConnectionLost;
    public Task ReconnectAsync(CancellationToken ct) => route.ReconnectAsync(ct);

    internal static async Task<ILiveTunnel> OpenAsync(Mapping map, Func<Mapping, CancellationToken, Task<ILiveTunnel>> publish,
        IAppEndpoint endpoint, Action<string> writeEvent, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, map.LocalPort);
        try
        {
            // Reserve the exact target before publishing, and keep it reserved through relay reconnects.
            listener.ExclusiveAddressUse = true;
            listener.Start();
            var route = await publish(map, ct);
            return new AppTunnel(route, listener, endpoint, writeEvent);
        }
        catch
        {
            listener.Dispose();
            await endpoint.DisposeAsync();
            throw;
        }
    }

    private async Task ServeAsync(CancellationToken ct)
    {
        List<Task> clients = [];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await AcceptAsync(ct);
                clients.RemoveAll(task => task.IsCompleted);
                if (clients.Count >= SessionLimit)
                {
                    client.Dispose();
                    writeEvent("SSH app session limit reached.");
                }
                else clients.Add(ServeClientAsync(client, ct));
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

    private async Task ServeClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            await AppEndpoint.RunSessionAsync(() =>
            {
                client.NoDelay = true;
                return endpoint.ServeAsync(client.GetStream(), ct);
            }, writeEvent);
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
            await endpoint.DisposeAsync();
            lifetime.Dispose();
        }
    }
}
