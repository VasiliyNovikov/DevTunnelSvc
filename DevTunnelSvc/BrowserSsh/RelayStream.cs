using System.Net.WebSockets;
using System.Text.Json;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.BrowserSsh;

// The SSH SDK reads one byte stream. The relay also sends a greeting and a single signing reply as text frames.
internal sealed class RelayStream : Stream
{
    private readonly ClientWebSocket socket = new();
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly byte[] block = new byte[RelayWire.BlockSize];
    private ReadOnlyMemory<byte> pending;
    private TaskCompletionSource<SshReply>? signing;

    internal async Task<SshGreeting> ConnectAsync(Uri url, CancellationToken ct)
    {
        await socket.ConnectAsync(url, ct);
        var length = await RelayWire.ReadMessageAsync(socket, block, WebSocketMessageType.Text, ct);
        return JsonSerializer.Deserialize(block.AsSpan(0, length), TerminalJson.Default.SshGreeting)
            ?? throw new InvalidDataException("Missing SSH greeting.");
    }

    internal async Task<SshReply> SignAsync(SshLogin login, CancellationToken ct)
    {
        signing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = JsonSerializer.SerializeToUtf8Bytes(login, TerminalJson.Default.SshLogin);
        await writer.WaitAsync(ct);
        try { await socket.SendAsync(request.AsMemory(), WebSocketMessageType.Text, true, ct); }
        finally { writer.Release(); }
        return await signing.Task.WaitAsync(ct);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (pending.IsEmpty)
        {
            var (type, length) = await RelayWire.ReceiveAsync(socket, block, cancellationToken);
            if (type == WebSocketMessageType.Text)
            {
                ReceiveSignature(length);
                continue;
            }
            if (length == 0) return 0;
            pending = block.AsMemory(0, length);
        }
        var count = Math.Min(buffer.Length, pending.Length);
        pending[..count].CopyTo(buffer);
        pending = pending[count..];
        return count;
    }

    private void ReceiveSignature(int length)
    {
        var reply = JsonSerializer.Deserialize(block.AsSpan(0, length), TerminalJson.Default.SshReply);
        if (reply is null || signing is null || !signing.TrySetResult(reply))
            throw new InvalidDataException("Unexpected SSH signing reply.");
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await writer.WaitAsync(cancellationToken);
        try
        {
            while (!buffer.IsEmpty)
            {
                var length = Math.Min(buffer.Length, RelayWire.BlockSize);
                await socket.SendAsync(buffer[..length], WebSocketMessageType.Binary, true, cancellationToken);
                buffer = buffer[length..];
            }
        }
        finally { writer.Release(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            signing?.TrySetCanceled();
            socket.Dispose();
            writer.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
