using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Relay;

// gecko.js 0.0.1 speaks Wisp v1. The destination is a virtual authority, never
// a network address to dial. Every stream uses the same captured tunnel route.
internal sealed class WispViewer(BrowserSockets viewer)
{
    private const byte Connect = 1, Data = 2, Continue = 3, Close = 4;
    private const int Window = 8, Header = 5;
    private readonly Dictionary<uint, Stream> streams = [];

    internal async Task RunAsync()
    {
        var packet = new byte[64 * 1024 + Header];
        await CreditAsync(0);
        try
        {
            while (true)
            {
                var size = await RelayWire.ReadMessageAsync(viewer.Client, packet, WebSocketMessageType.Binary, viewer.Token);
                if (size < Header) throw new InvalidDataException("Incomplete Wisp header.");
                var id = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(1));
                if (id == 0) throw new InvalidDataException("Invalid Wisp stream.");
                await DispatchAsync(packet[0], id, packet.AsMemory(Header, size - Header));
            }
        }
        finally
        {
            foreach (var stream in streams.Values) stream.Cancel();
            try { await Task.WhenAll(streams.Values.Select(stream => stream.Completion)); }
            finally { foreach (var stream in streams.Values) stream.Dispose(); }
        }
    }

    private async Task DispatchAsync(byte type, uint id, ReadOnlyMemory<byte> body)
    {
        if (type == Connect)
        {
            await OpenAsync(id, body);
            return;
        }
        if (!streams.TryGetValue(id, out var stream)) return; // Late data after a rejected or closed stream.
        if (type == Close) stream.Cancel();
        else if (type != Data || body.IsEmpty) throw new InvalidDataException("Invalid Wisp message.");
        else if (!stream.Queue(body)) stream.Cancel();
    }

    private async Task OpenAsync(uint id, ReadOnlyMemory<byte> body)
    {
        foreach (var (key, stream) in streams)
        {
            if (!stream.Completion.IsCompleted) continue;
            stream.Dispose();
            streams.Remove(key);
            await stream.Completion;
        }
        if (streams.ContainsKey(id)) throw new InvalidDataException("Duplicate Wisp stream.");
        if (!Permitted(body.Span)) await CloseAsync(id, 0x48);
        else if (streams.Count >= 12) await CloseAsync(id, 0x49);
        else streams.Add(id, new(this, viewer, id));
    }

    private bool Permitted(ReadOnlySpan<byte> body)
    {
        if (body.Length is < 4 or > 256 || body[0] != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(body[1..]) != viewer.Grant.Route.Port) return false;
        var host = Encoding.UTF8.GetString(body[3..]);
        var expected = viewer.Grant.Target.Address;
        return expected.Equals(host, StringComparison.OrdinalIgnoreCase) || expected == "localhost" && host == "127.0.0.1";
    }

    private static byte[] Packet(byte type, uint id, int length)
    {
        var bytes = new byte[length + Header];
        bytes[0] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1), id);
        return bytes;
    }

    private Task CreditAsync(uint id)
    {
        var packet = Packet(Continue, id, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(Header), Window);
        return viewer.SendAsync(packet, WebSocketMessageType.Binary, viewer.Token);
    }

    private Task CloseAsync(uint id, byte reason)
    {
        var packet = Packet(Close, id, 1);
        packet[Header] = reason;
        return viewer.SendAsync(packet, WebSocketMessageType.Binary, viewer.Token);
    }

    private sealed class Stream : IDisposable
    {
        private readonly WispViewer owner;
        private readonly uint id;
        private readonly CancellationTokenSource lifetime;
        private readonly Channel<byte[]> pending = Channel.CreateBounded<byte[]>(Window);
        internal Task Completion { get; }

        internal Stream(WispViewer owner, BrowserSockets session, uint id)
        {
            this.owner = owner;
            this.id = id;
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            Completion = ConnectAsync(session);
        }

        internal bool Queue(ReadOnlyMemory<byte> data) => pending.Writer.TryWrite(data.ToArray());
        internal void Cancel() => lifetime.Cancel();
        public void Dispose() => lifetime.Dispose();

        private async Task ConnectAsync(BrowserSockets session)
        {
            byte reason = 2;
            try { await session.ConnectAsync(ForwardAsync, lifetime.Token); }
            catch (RelayError ex) { reason = ex.Status == 429 ? (byte)0x49 : (byte)0x41; }
            catch (TimeoutException) { reason = 0x43; }
            catch (Exception ex) when (RelayWire.IsStreamEnd(ex)) { reason = 3; }
            finally { pending.Writer.TryComplete(); }
            if (!session.Token.IsCancellationRequested) await owner.CloseAsync(id, reason);
        }

        private async Task ForwardAsync(WebSocket host, Allocation tunnel, CancellationToken ct)
        {
            var up = UploadAsync(host, tunnel.CountToHost, ct);
            var down = owner.DownloadAsync(id, host, tunnel.CountToClient, ct);
            await Task.WhenAny(up, down);
            await lifetime.CancelAsync();
            try { await Task.WhenAll(up, down); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        private async Task UploadAsync(WebSocket host, Action<int> count, CancellationToken ct)
        {
            var remaining = Window;
            await foreach (var data in pending.Reader.ReadAllAsync(ct))
            {
                for (var offset = 0; offset < data.Length; offset += RelayWire.BlockSize)
                {
                    var block = data.AsMemory(offset, Math.Min(data.Length - offset, RelayWire.BlockSize));
                    await host.SendAsync(block, WebSocketMessageType.Binary, true, ct);
                    count(block.Length);
                }
                if (--remaining != 0) continue;
                await owner.CreditAsync(id);
                remaining = Window;
            }
        }
    }

    private async Task DownloadAsync(uint id, WebSocket host, Action<int> count, CancellationToken ct)
    {
        var packet = Packet(Data, id, RelayWire.BlockSize);
        while (await RelayWire.ReadMessageAsync(host, packet.AsMemory(Header), WebSocketMessageType.Binary, ct) is > 0 and var size)
        {
            await viewer.SendAsync(packet.AsMemory(0, size + Header), WebSocketMessageType.Binary, viewer.Token);
            count(size);
        }
    }
}
