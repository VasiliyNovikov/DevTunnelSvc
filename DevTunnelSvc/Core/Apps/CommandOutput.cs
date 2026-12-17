using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.IO;
using Microsoft.DevTunnels.Ssh.Messages;
using Microsoft.DevTunnels.Ssh.Services;
using SshBuffer = Microsoft.DevTunnels.Ssh.Buffer;

namespace DevTunnelSvc.Apps;

// The SDK's SshStream only sends ordinary data. RFC 4254 section 5.2 charges stdout
// and extended data (stderr) to the same receive window, so own both sends for a pipe.
internal sealed class CommandOutput(SshChannel channel) : SshService(channel.Session)
{
    private readonly Lock gate = new();
    private uint remaining = channel.OpenMessage.MaxWindowSize;
    private TaskCompletionSource? writable;

    internal bool Adjust(ChannelWindowAdjustMessage adjustment)
    {
        if (adjustment.RecipientChannel != channel.ChannelId) return false;
        lock (gate)
        {
            if (adjustment.BytesToAdd > uint.MaxValue - remaining)
                throw new SshConnectionException("Invalid SSH channel window.", SshDisconnectReason.ProtocolError);
            remaining += adjustment.BytesToAdd;
            writable?.TrySetResult();
            writable = null;
        }
        return true;
    }

    private async Task<int> ReserveAsync(int wanted, CancellationToken ct)
    {
        while (true)
        {
            Task wait;
            lock (gate)
            {
                if (remaining > 0)
                {
                    var size = Math.Min((uint)wanted, remaining);
                    remaining -= size;
                    return (int)size;
                }
                writable ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = writable.Task;
            }
            await wait.WaitAsync(ct);
        }
    }

    internal async Task CopyAsync(Stream source, bool stderr, CancellationToken ct)
    {
        var bytes = new byte[Math.Min(channel.MaxPacketSize, 32768)];
        if (bytes.Length == 0) throw new InvalidDataException("Invalid SSH packet size.");
        int length;
        while ((length = await source.ReadAsync(bytes, ct)) > 0)
        {
            var offset = 0;
            while (offset < length)
            {
                var count = await ReserveAsync(length - offset, ct);
                var data = SshBuffer.From(bytes, offset, count);
                await SendMessageAsync(Packet(channel.RemoteChannelId, stderr, data), ct);
                offset += count;
            }
        }
    }

    internal static ChannelMessage Packet(uint recipient, bool stderr, SshBuffer segment)
    {
        // During key exchange SendMessageAsync queues the message and returns before serialization.
        var data = segment.Copy();
        ChannelMessage message = stderr ? new ErrorData(data) : new ChannelDataMessage { Data = data };
        message.RecipientChannel = recipient;
        return message;
    }

    private sealed class ErrorData(SshBuffer data) : ChannelMessage
    {
        public override byte MessageType => 95; // SSH_MSG_CHANNEL_EXTENDED_DATA

        protected override void OnWrite(ref SshDataWriter writer)
        {
            base.OnWrite(ref writer);
            writer.Write(1u); // SSH_EXTENDED_DATA_STDERR
            writer.WriteBinary(data);
        }
    }
}
