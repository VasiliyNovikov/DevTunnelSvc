using System.Net;
using System.Net.Sockets;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.RelayClient;

// Each mapping owns its TCP streams. Withdrawing a port cancels just that set, not other ports on the host.
internal sealed class RelayStreams(RelayTransport relay, CancellationToken disconnected) : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
    private readonly List<Task> active = [];

    internal void Open(TcpClient tcp, string path, int? targetPort = null)
    {
        lock (active)
        {
            active.RemoveAll(task => task.IsCompleted);
            if (lifetime.IsCancellationRequested || active.Count >= RelayApi.StreamLimit)
            {
                tcp.Dispose();
                return;
            }
            active.Add(ForwardAsync(tcp, path, targetPort, lifetime.Token));
        }
    }

    private async Task ForwardAsync(TcpClient tcp, string path, int? targetPort, CancellationToken ct)
    {
        using (tcp)
        {
            try
            {
                using var socket = await relay.OpenAsync(path, ct);
                if (targetPort is int port)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(RelayApi.HandshakeTimeout);
                    await tcp.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
                }
                tcp.NoDelay = true;
                await RelayWire.BridgeAsync(tcp, socket, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (RelayTransport.IsConnectionError(ex)) { relay.Report(ex); }
        }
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
