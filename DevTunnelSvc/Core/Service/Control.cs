using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal abstract record AppSelection
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HostedApp? App { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ApprovalId { get; init; }

    protected Mapping CreateMapping(string kind, string? tunnel, int tunnelPort, int localPort, string? protocol)
    {
        var map = Mapping.Create(kind != "connect", tunnel, tunnelPort, localPort, protocol);
        return kind switch
        {
            "host-elevated-app" when App is null => map.WithApproval(ApprovalId),
            "host-app" when ApprovalId is null => map.WithApp(App),
            _ when App is null && ApprovalId is null && kind is "host" or "host-with-protocol" or "connect" => map,
            _ => throw new ArgumentException("Invalid app hosting request.")
        };
    }
}

internal sealed record Request(string Command, string? Tunnel = null, int TunnelPort = 0, int LocalPort = 0,
    GitHubCredential? SignIn = null, int Version = Control.ProtocolVersion, int? ServicePid = null, string? Region = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PortProtocol = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SavedMapping[]? Import = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Server = null) : AppSelection
{
    internal void RequireCompatible()
    {
        if (Version != Control.ProtocolVersion) throw new InvalidDataException("Incompatible control protocol.");
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SshRegistration? Registration { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RelayOrigin { get; init; }

    internal Mapping OpenMapping()
    {
        if (Command == "host-with-protocol" && PortProtocol is null) throw new ArgumentException("Missing port protocol.");
        return CreateMapping(Command, Tunnel, TunnelPort, LocalPort, PortProtocol);
    }

    // Older services identified clients by listen port. Never let one disconnect the wrong mapping.
    internal static Request RemoveMapping(bool host, string reference) =>
        new(host ? "unhost" : "disconnect-tunnel-port", Mapping.NameOf(host, reference));
}
internal sealed record SshRegistration(string Name, string Destination, int Port, string? Key);
internal sealed record Reply(bool Success, string Message, int Version = Control.ProtocolVersion);

[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(Reply))]
internal sealed partial class ControlJson : JsonSerializerContext;

internal static class Control
{
    // Host and connect now create durable mappings, not just sessions for this service lifetime.
    internal const int ProtocolVersion = 3;
    internal static readonly string PipeName = "DevTunnelSvc-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserName)))[..20];
    internal const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private const int MaxFrame = 32 * 1024;

    public static Task<string> SendAsync(Request request, ControlPipe endpoint, CancellationToken cancellation) =>
        ExchangeAsync(request, endpoint, 1500, TimeSpan.FromSeconds(65), cancellation);

    internal static async Task<string> ExchangeAsync(Request request, ControlPipe endpoint, int connectMilliseconds, TimeSpan timeout, CancellationToken cancellation)
    {
        using var pipe = endpoint.Open();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(timeout);
        try { await pipe.ConnectAsync(connectMilliseconds, limit.Token); }
        catch (TimeoutException ex) { throw new IOException("Service is not available. Run 'devtunnelsvc start' first.", ex); }
        endpoint.VerifyServer(pipe);
        await WriteAsync(pipe, request, ControlJson.Default.Request, limit.Token);
        return await ReadReplyAsync(pipe, limit.Token);
    }

    internal static async Task<string> ReadReplyAsync(Stream pipe, CancellationToken ct)
    {
        var reply = await ReadAsync(pipe, ControlJson.Default.Reply, ct);
        if (reply.Version != ProtocolVersion)
            throw new InvalidDataException("Incompatible service protocol. Restart the service with the matching executable.");
        if (!reply.Success)
            throw new InvalidOperationException(reply.Message);
        return reply.Message;
    }

    internal static async Task<T> ReadAsync<T>(Stream stream, JsonTypeInfo<T> type, CancellationToken ct)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, ct);
        var size = BinaryPrimitives.ReadInt32BigEndian(header);
        if (size is < 1 or > MaxFrame)
            throw new InvalidDataException("Invalid control message length.");
        var body = new byte[size];
        await stream.ReadExactlyAsync(body, ct);
        return JsonSerializer.Deserialize(body, type) ?? throw new InvalidDataException("Empty control message.");
    }

    internal static Task WriteAsync<T>(Stream stream, T value, JsonTypeInfo<T> type, CancellationToken ct) =>
        WriteFrameAsync(stream, JsonSerializer.SerializeToUtf8Bytes(value, type), ct);

    internal static Task WriteReplyAsync(Stream stream, Reply reply, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(reply, ControlJson.Default.Reply);
        if (body.Length > MaxFrame)
            return WriteAsync(stream, new Reply(Success: false, "Service result exceeds the control message size limit. For catalogs, try 'list --server NAME'."), ControlJson.Default.Reply, ct);
        return WriteFrameAsync(stream, body, ct);
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] body, CancellationToken ct)
    {
        if (body.Length > MaxFrame)
            throw new InvalidDataException("Control message is too large.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, body.Length);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }
}
