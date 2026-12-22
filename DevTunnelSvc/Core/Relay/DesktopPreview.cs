using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Threading.Channels;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.RelayClient;

internal delegate Task PreviewHost(Func<Stream, CancellationToken, Task> forward, CancellationToken ct);

// One service-authorized grant per tab, one Wisp stream per browser connection. The
// destination comes from the connection form, never from a browser request.
internal sealed class DesktopPreview(Uri site, CancellationToken ct) : IDisposable
{
    private readonly ClientWebSocket socket = new();
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly ConcurrentDictionary<uint, BrowserStream> streams = new();
    private readonly byte[] packet = new byte[Wisp.Header + RelayWire.BlockSize];
    private int next;

    internal static async Task ConnectAsync(Uri origin, DesktopTicket ticket, Uri site, PreviewHost host,
        HttpMessageInvoker transport, CancellationToken ct)
    {
        using var closing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var preview = new DesktopPreview(site, closing.Token);
        await DesktopSocket.OpenAsync(preview.socket, origin, ticket, transport, ct);
        await preview.WaitForCreditAsync();
        var serving = host(preview.ForwardAsync, closing.Token);
        var receiving = preview.ReceiveAsync();
        await Task.WhenAny(serving, receiving);
        await closing.CancelAsync();
        await Task.WhenAll(serving, receiving);
    }

    private async Task WaitForCreditAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RelayApi.HandshakeTimeout);
        var size = await RelayWire.ReadMessageAsync(socket, packet, WebSocketMessageType.Binary, timeout.Token);
        if (!IsCredit(size) || BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(1)) != 0)
            throw new InvalidDataException("Missing preview handshake.");
    }

    private bool IsCredit(int size) => size == Wisp.Header + 4 && packet[0] == Wisp.Continue &&
        BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(Wisp.Header)) == Wisp.Window;

    private async Task ReceiveAsync()
    {
        while (true)
        {
            var size = await RelayWire.ReadMessageAsync(socket, packet, WebSocketMessageType.Binary, ct);
            if (size < Wisp.Header) throw new InvalidDataException("Missing preview frame header.");
            var id = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(1));
            if (!streams.TryGetValue(id, out var stream)) continue;
            if (packet[0] == Wisp.Data) await stream.ReceiveAsync(packet.AsMemory(Wisp.Header, size - Wisp.Header));
            else if (packet[0] == Wisp.Close) stream.End();
            else if (IsCredit(size)) stream.Resume();
            else throw new InvalidDataException("Unexpected preview frame.");
        }
    }

    private async Task SendAsync(ReadOnlyMemory<byte> frame)
    {
        // Cancelling an individual SendAsync would abort the other streams' socket.
        await writer.WaitAsync(ct);
        try { await socket.SendAsync(frame, WebSocketMessageType.Binary, true, ct); }
        finally { writer.Release(); }
    }

    private async Task ForwardAsync(Stream browser, CancellationToken disconnected)
    {
        var id = (uint)Interlocked.Increment(ref next);
        var stream = new BrowserStream(this, id);
        if (id == 0 || !streams.TryAdd(id, stream)) throw new IOException("Preview stream IDs exhausted.");
        try
        {
            await SendAsync(Wisp.Open(id, site));
            await stream.PumpAsync(browser, disconnected);
        }
        finally
        {
            streams.TryRemove(id, out _);
            if (stream.End() && !ct.IsCancellationRequested)
            {
                var close = Wisp.Packet(Wisp.Close, id, 1);
                close[Wisp.Header] = 2;
                await SendAsync(close);
            }
        }
    }

    public void Dispose()
    {
        socket.Dispose();
        writer.Dispose();
    }

    private sealed class BrowserStream(DesktopPreview session, uint id)
    {
        private const int DownloadLimit = 1024 * 1024;
        private readonly Pipe incoming = new(new PipeOptions(pauseWriterThreshold: DownloadLimit + 1, useSynchronizationContext: false));
        private readonly Lock receiving = new();
        private readonly Channel<bool> credit = Channel.CreateBounded<bool>(1);
        private readonly TaskCompletionSource overflow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool ended;

        internal ValueTask<FlushResult> ReceiveAsync(ReadOnlyMemory<byte> data)
        {
            lock (receiving)
            {
                if (ended || overflow.Task.IsCompleted) return default;
                var flush = incoming.Writer.WriteAsync(data);
                // Wisp v1 has no download credits. Never wait for a full pipe to
                // drain on the socket reader that also serves every other stream.
                if (!flush.IsCompleted)
                {
                    overflow.TrySetResult();
                    incoming.Writer.CancelPendingFlush();
                }
                return flush;
            }
        }

        internal bool End()
        {
            lock (receiving)
            {
                if (ended) return false;
                ended = true;
                incoming.Writer.Complete();
                return true;
            }
        }

        internal void Resume() => credit.Writer.TryWrite(true);

        internal async Task PumpAsync(Stream browser, CancellationToken ct)
        {
            using var closing = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var upload = UploadAsync(browser, closing.Token);
            var download = DownloadAsync(browser, closing.Token);
            var first = await Task.WhenAny(upload, download, overflow.Task);
            await closing.CancelAsync();
            try { await Task.WhenAll(upload, download); }
            catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
            if (first == overflow.Task) throw new IOException("The web preview stopped reading this response.");
        }

        private async Task UploadAsync(Stream browser, CancellationToken ct)
        {
            var data = Wisp.Packet(Wisp.Data, id, RelayWire.BlockSize);
            var available = Wisp.Window;
            while (true)
            {
                var size = await browser.ReadAsync(data.AsMemory(Wisp.Header), ct);
                if (size == 0) return;
                if (available == 0)
                {
                    await credit.Reader.ReadAsync(ct);
                    available = Wisp.Window;
                }
                await session.SendAsync(data.AsMemory(0, Wisp.Header + size));
                available--;
            }
        }

        private async Task DownloadAsync(Stream browser, CancellationToken ct)
        {
            try { await incoming.Reader.CopyToAsync(browser, ct); }
            finally { await incoming.Reader.CompleteAsync(); }
        }
    }
}
