using System.Net;
using System.Net.Sockets;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.RelayClient;

// Each mapping owns its TCP streams. Withdrawing a port cancels just that set, not other ports on the host.
internal sealed class RelayStreams(RelayTransport relay, CancellationToken disconnected) : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
    private readonly List<Task> active = [];

    internal void Open(TcpClient accepted, string path) => Start(path, accepted, target: null);
    internal void Open(IPEndPoint target, string path) => Start(path, accepted: null, target);

    private void Start(string path, TcpClient? accepted, IPEndPoint? target)
    {
        lock (active)
        {
            active.RemoveAll(task => task.IsCompleted);
            if (lifetime.IsCancellationRequested || active.Count >= RelayApi.StreamLimit)
            {
                accepted?.Dispose();
                return;
            }
            active.Add(ForwardAsync(path, accepted, target, lifetime.Token));
        }
    }

    private async Task ForwardAsync(string path, TcpClient? tcp, IPEndPoint? target, CancellationToken ct)
    {
        try
        {
            using var socket = await relay.OpenAsync(path, ct);
            if (tcp is null)
            {
                // An unavailable address family must fail this stream, not the shared host lease.
                tcp = new TcpClient(target!.AddressFamily);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(RelayApi.HandshakeTimeout);
                await tcp.ConnectAsync(target, deadline.Token);
            }
            tcp.NoDelay = true;
            await RelayWire.BridgeAsync(tcp, socket, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (RelayTransport.IsConnectionError(ex)) { relay.Report(ex); }
        finally { tcp?.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        Task pending;
        lock (active) pending = Task.WhenAll(active);
        try { await pending; }
        finally { lifetime.Dispose(); }
    }
}
