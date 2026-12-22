using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;

namespace DevTunnelSvc.Platform;

// The SOCKS destination can only select the already authorized relay stream.
// Never resolve the site or connect to a browser-supplied network address.
internal sealed class PreviewProxy(Uri site, Func<int, Task<bool>> ownsProcess,
    Func<Stream, CancellationToken, Task> forward) : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
    private volatile bool verified;
    internal bool Verified => verified;
    internal Uri Probe => new($"http://{listener.LocalEndpoint}/");

    internal async Task RunAsync(CancellationToken ct)
    {
        var clients = new List<Task>();
        using var sessions = CancellationTokenSource.CreateLinkedTokenSource(ct);
        listener.Start();
        try
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
                {
                    // Windows can report a peer closing before accept returns a client.
                    continue;
                }
                clients.RemoveAll(task => task.IsCompletedSuccessfully);
                if (clients.Count < 24) clients.Add(ServeAsync(client, sessions.Token));
                else client.Dispose();
            }
        }
        finally
        {
            await sessions.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(clients).ConfigureAwait(false);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                if (await AdmitAsync(client, stream, ct)) await forward(stream, ct);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or WebSocketException or SocketException
                or OperationCanceledException or Win32Exception)
            {
                // The browser observes this connection closing. Other requests keep their streams.
            }
        }
    }

    private async Task<bool> AdmitAsync(TcpClient client, NetworkStream stream, CancellationToken disconnected)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        if (!await AuthenticateAsync(client, stream, ct)) return false;
        var target = await ReadTargetAsync(stream, ct);
        if (verified) return await ApproveAsync(stream, target, ct);
        if (target == (Probe.IdnHost, Probe.Port)) await VerifyRouteAsync(stream, ct);
        return false;
    }

    private async Task<bool> AuthenticateAsync(TcpClient client, NetworkStream stream, CancellationToken ct)
    {
        var hello = new byte[3];
        await stream.ReadExactlyAsync(hello, ct);
        if (hello is not [5, 1, 0]) return false;
        var process = PreviewPeer.Owner(client.Client);
        if (process == 0 || !await ownsProcess(process).WaitAsync(ct)) return false;
        await stream.WriteAsync(new byte[] { 5, 0 }, ct);
        return true;
    }

    private static async Task<(string Host, int Port)> ReadTargetAsync(NetworkStream stream, CancellationToken ct)
    {
        var request = new byte[4];
        await stream.ReadExactlyAsync(request, ct);
        if (request is not [5, 1, 0, 1 or 3]) throw new InvalidDataException("Invalid preview request.");
        var host = request[3] == 1 ? new byte[4] : new byte[await NameLengthAsync(stream, ct)];
        await stream.ReadExactlyAsync(host, ct);
        var port = new byte[2];
        await stream.ReadExactlyAsync(port, ct);
        var name = request[3] == 1 ? new IPAddress(host).ToString() : Encoding.ASCII.GetString(host);
        return (name, BinaryPrimitives.ReadUInt16BigEndian(port));
    }

    private static async Task<int> NameLengthAsync(NetworkStream stream, CancellationToken ct)
    {
        var length = new byte[1];
        await stream.ReadExactlyAsync(length, ct);
        return length[0];
    }

    private async Task<bool> ApproveAsync(NetworkStream stream, (string Host, int Port) target, CancellationToken ct)
    {
        var allowed = target.Port == site.Port && site.IdnHost.Equals(target.Host, StringComparison.OrdinalIgnoreCase);
        var status = allowed ? (byte)0 : (byte)2;
        await stream.WriteAsync(new byte[] { 5, status, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
        return allowed;
    }

    // Test routing to the proxy itself before navigating to any application URL.
    // If WebView2 used a direct connection, it couldn't complete this handshake.
    private async Task VerifyRouteAsync(NetworkStream stream, CancellationToken ct)
    {
        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
        if (!await ReadProbeAsync(stream, ct)) return;
        verified = true;
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\nOK"u8.ToArray(), ct);
    }

    private static async Task<bool> ReadProbeAsync(NetworkStream stream, CancellationToken ct)
    {
        var request = new byte[8192];
        var count = 0;
        while (count < request.Length)
        {
            var size = await stream.ReadAsync(request.AsMemory(count), ct);
            if (size == 0) return false;
            count += size;
            if (request.AsSpan(0, count).EndsWith("\r\n\r\n"u8)) return request.AsSpan().StartsWith("GET / HTTP/"u8);
        }
        return false;
    }

    public void Dispose() => listener.Dispose();
}
