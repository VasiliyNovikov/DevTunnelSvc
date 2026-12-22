using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace DevTunnelSvc.Protocol;

[JsonConverter(typeof(JsonStringEnumConverter<DesktopAction>))]
public enum DesktopAction { Open, Keys, Add, Revoke, Forget, Connect }

// Resolve selections against the displayed form, not the order of a subsequently refreshed key list.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DesktopRequest(DesktopAction Action, string Name = "", int Port = 0, string? Protocol = null,
    string? Value = null, Guid Key = default, string? Import = null)
{
    public static DesktopRequest Select(PortalDocument document, PortalRequest action)
    {
        var page = document.Screen;
        var index = action.Index;
        if (action.Action == "connect")
        {
            var key = action.Protocol == "ssh" ? document.KeyIds[index] : Guid.Empty;
            return new(DesktopAction.Connect, page.Name, page.Port, action.Protocol, action.Value, key);
        }
        if (action.Action == "add")
            return new(DesktopAction.Add, Value: action.Value, Import: index == -1 ? null : page.Imports[index]);
        if (action.Action == "revoke") return new(DesktopAction.Revoke, Key: document.KeyIds[index]);
        if (action.Action != "forget") throw new InvalidDataException("Unknown key action.");
        var pin = page.Hosts[index];
        return new(DesktopAction.Forget, pin.Name, pin.Port);
    }
}

public sealed record DesktopReply(PortalDocument? Document = null, DesktopTicket? Ticket = null, string? Error = null)
{
    public override string ToString() => "[desktop viewer reply]";
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    IgnoreReadOnlyProperties = true, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DesktopRequest))]
[JsonSerializable(typeof(DesktopReply))]
public sealed partial class DesktopJson : JsonSerializerContext;

internal static class DesktopWire
{
    internal const string Path = "/viewer";
    internal const int MaxReply = 128 * 1024;

    internal static Task SendAsync<T>(WebSocket socket, T message, JsonTypeInfo<T> type, CancellationToken ct) =>
        socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(message, type)), WebSocketMessageType.Text, true, ct);

    internal static async Task<T> ReadAsync<T>(WebSocket socket, int limit, JsonTypeInfo<T> type, CancellationToken ct)
    {
        var buffer = new byte[limit];
        var size = await RelayWire.ReadMessageAsync(socket, buffer, WebSocketMessageType.Text, ct);
        try { return JsonSerializer.Deserialize(buffer.AsSpan(0, size), type) ?? throw new InvalidDataException("Missing viewer message."); }
        catch (JsonException ex) { throw new InvalidDataException("Invalid viewer message.", ex); }
    }
}
