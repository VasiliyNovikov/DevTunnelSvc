using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Relay;

internal sealed record SshGreeting(string Username, byte[] PublicKey, string Fingerprint);
internal sealed record SshLogin(byte[] Session, string Host, string Algorithm);
internal sealed record SshReply(byte[]? Signature, string? Error);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(SshGreeting))]
[JsonSerializable(typeof(SshLogin))]
[JsonSerializable(typeof(SshReply))]
internal sealed partial class TerminalJson : JsonSerializerContext;

internal sealed class SshTerminal(BrowserSockets viewer, SshKeys keys, BrowserProfiles profiles)
{
    private readonly SshHandshake handshake = new();
    private readonly ViewerGrant grant = viewer.Grant;

    internal async Task RunAsync(WebSocket host, Action<int> count, CancellationToken ct)
    {
        var key = profiles.Read(grant.Route.User).Key(grant.Target.KeyId);
        var greeting = new SshGreeting(grant.Target.Username!, key.PublicKey, grant.HostFingerprint ?? "");
        await viewer.SendAsync(JsonSerializer.SerializeToUtf8Bytes(greeting, TerminalJson.Default.SshGreeting), WebSocketMessageType.Text, ct);
        using var connected = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connected.CancelAfter(TimeSpan.FromMinutes(2));
        var read = FromHostAsync(host, count, connected.Token);
        var write = ToHostAsync(host, key, count, connected);
        await Task.WhenAny(read, write);
        await connected.CancelAsync();
        await Task.WhenAll(read, write);
    }

    private async Task FromHostAsync(WebSocket host, Action<int> count, CancellationToken ct)
    {
        var block = new byte[RelayWire.BlockSize];
        while (await RelayWire.ReadMessageAsync(host, block, WebSocketMessageType.Binary, ct) is > 0 and var length)
        {
            handshake.Observe(block.AsSpan(0, length));
            await viewer.SendAsync(block.AsMemory(0, length), WebSocketMessageType.Binary, ct);
            count(length);
        }
    }

    private async Task ToHostAsync(WebSocket host, SshKey key, Action<int> count, CancellationTokenSource connected)
    {
        var block = new byte[RelayWire.BlockSize];
        var ct = connected.Token;
        while (true)
        {
            var (type, size) = await RelayWire.ReceiveAsync(viewer.Client, block, ct);
            if (type == WebSocketMessageType.Text)
            {
                if (!await SignAsync(key, block.AsMemory(0, size), ct)) return;
                connected.CancelAfter(Timeout.InfiniteTimeSpan);
                continue;
            }
            if (size == 0) return;
            await host.SendAsync(block.AsMemory(0, size), WebSocketMessageType.Binary, true, ct);
            count(size);
        }
    }

    private async Task<bool> SignAsync(SshKey key, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        SshReply reply;
        try
        {
            var request = JsonSerializer.Deserialize(data.Span, TerminalJson.Default.SshLogin) ?? throw SshHandshake.InvalidExchange();
            var login = handshake.Authorize(request, grant.Target.Username!, key.PublicKey);
            var signature = await keys.SignAsync(grant, key, request, login, ct);
            reply = new(signature, null);
        }
        catch (JsonException) { throw SshHandshake.InvalidExchange(); }
        catch (RelayError ex) { reply = new(null, ex.Message); }
        await viewer.SendAsync(JsonSerializer.SerializeToUtf8Bytes(reply, TerminalJson.Default.SshReply), WebSocketMessageType.Text, ct);
        return reply.Signature is not null;
    }
}
