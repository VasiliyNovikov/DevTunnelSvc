using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;

namespace DevTunnelSvc.Protocol;

internal static class RelayWire
{
    internal const int BlockSize = 16 * 1024;

    internal static bool IsStreamEnd(Exception error) =>
        error is WebSocketException or SocketException or IOException or InvalidDataException or OperationCanceledException;

    internal static Task SendNoticeAsync(WebSocket socket, RelayNotice notice, CancellationToken ct) =>
        socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(notice, RelayJson.Default.RelayNotice)),
            WebSocketMessageType.Text, true, ct);

    internal static async Task<RelayNotice> ReadNoticeAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[256];
        var count = await ReadMessageAsync(socket, buffer, WebSocketMessageType.Text, ct);
        var notice = JsonSerializer.Deserialize(buffer.AsSpan(0, count), RelayJson.Default.RelayNotice);
        if (notice is null || notice.Id == Guid.Empty || notice.Port is < 0 or > 65535)
            throw new InvalidDataException("Invalid relay control message.");
        return notice;
    }

    internal static async Task WatchAsync(WebSocket socket, CancellationToken ct)
    {
        var result = await socket.ReceiveAsync(new Memory<byte>(new byte[1]), ct);
        if (result.MessageType != WebSocketMessageType.Close)
            throw new InvalidDataException("Unexpected data on relay subscription.");
    }

    internal static Task ForwardAsync(WebSocket client, WebSocket host, Action<int> toHost, Action<int> toClient, CancellationToken ct) =>
        DuplexAsync(token => RelayAsync(client, host, toHost, token), token => RelayAsync(host, client, toClient, token), ct);

    internal static Task BridgeAsync(TcpClient tcp, WebSocket data, CancellationToken ct) =>
        DuplexAsync(token => UploadAsync(tcp.GetStream(), data, token), token => DownloadAsync(data, tcp, token), ct);

    private static async Task DuplexAsync(Func<CancellationToken, Task> send, Func<CancellationToken, Task> receive, CancellationToken ct)
    {
        using var closing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var up = send(closing.Token);
        var down = receive(closing.Token);
        var first = await Task.WhenAny(up, down);
        if (!first.IsCompletedSuccessfully) await closing.CancelAsync();
        // A TCP half-close can precede a response. Give it time to drain, but don't strand a stalled peer.
        else closing.CancelAfter(TimeSpan.FromMinutes(2));
        await Task.WhenAll(up, down);
    }

    private static async Task RelayAsync(WebSocket source, WebSocket destination, Action<int> count, CancellationToken ct)
    {
        var block = new byte[BlockSize];
        while (true)
        {
            int size = await ReadMessageAsync(source, block, WebSocketMessageType.Binary, ct);
            await WriteBlockAsync(destination, block.AsMemory(0, size), ct);
            if (size == 0) return;
            count(size);
        }
    }

    private static async Task UploadAsync(NetworkStream stream, WebSocket socket, CancellationToken ct)
    {
        var block = new byte[BlockSize];
        while (true)
        {
            int size = await stream.ReadAsync(block, ct);
            // Empty binary message = FIN in just this direction, not a WebSocket close.
            await WriteBlockAsync(socket, block.AsMemory(0, size), ct);
            if (size == 0) return;
        }
    }

    private static ValueTask WriteBlockAsync(WebSocket socket, ReadOnlyMemory<byte> block, CancellationToken ct) =>
        socket.SendAsync(block, WebSocketMessageType.Binary, true, ct);

    private static async Task DownloadAsync(WebSocket socket, TcpClient tcp, CancellationToken ct)
    {
        var block = new byte[BlockSize];
        var stream = tcp.GetStream();
        while (await ReadMessageAsync(socket, block, WebSocketMessageType.Binary, ct) is > 0 and var size)
            await stream.WriteAsync(block.AsMemory(0, size), ct);
        tcp.Client.Shutdown(SocketShutdown.Send);
    }

    internal static async Task<int> ReadMessageAsync(WebSocket socket, Memory<byte> buffer, WebSocketMessageType type, CancellationToken ct)
    {
        var message = await ReceiveAsync(socket, buffer, ct);
        return message.Type == type ? message.Size : throw new InvalidDataException("Unexpected relay message type.");
    }

    internal static async Task<(WebSocketMessageType Type, int Size)> ReceiveAsync(WebSocket socket, Memory<byte> buffer, CancellationToken ct)
    {
        var limit = buffer.Length;
        int size = 0;
        WebSocketMessageType? type = null;
        while (true)
        {
            // A full payload can still end with empty continuation frames. Probe for one excess byte.
            if (buffer.IsEmpty) buffer = new byte[1];
            var chunk = await socket.ReceiveAsync(buffer, ct);
            if (chunk.MessageType == WebSocketMessageType.Close) throw new EndOfStreamException("Relay connection ended.");
            type ??= chunk.MessageType;
            if (chunk.MessageType != type) throw new InvalidDataException("Unexpected relay message type.");
            if (chunk.Count > limit - size) throw new InvalidDataException("Relay message exceeds the size limit.");
            size += chunk.Count;
            if (chunk.EndOfMessage) return (type.Value, size);
            buffer = buffer[chunk.Count..];
        }
    }
}
