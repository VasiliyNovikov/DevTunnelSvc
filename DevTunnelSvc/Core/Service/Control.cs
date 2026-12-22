using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal abstract record AppSelection
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HostedApp? App { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ApprovalId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SshOptions? Ssh { get; init; }

    protected Mapping CreateMapping(string kind, string? tunnel, int tunnelPort, int localPort, string? targetIp = null)
    {
        var map = Mapping.Create(kind != "connect", tunnel, tunnelPort, localPort);
        return (kind, App, ApprovalId, targetIp, Ssh) switch
        {
            (Mapping.HostWithIp, null, null, not null, null) => map with { TargetIp = Mapping.ParseTargetIp(targetIp) },
            ("host-app", _, null, null, null) => map.WithApp(App),
            ("host-ssh", null, null, null, null) => map.WithSshServer(),
            (Mapping.ConfiguredSsh, null, null, null, not null) => map.WithSshServer(Ssh),
            ("host-elevated-app", null, _, null, null) => map.WithApproval(ApprovalId),
            ("host-elevated-ssh", null, _, null, null) => map.WithApproval(ApprovalId).WithSshServer(),
            ("host" or "connect", null, null, null, null) => map,
            _ => throw new ArgumentException("Invalid mapping request.")
        };
    }
}

internal sealed record ViewerCommand(Guid SignInId, DesktopRequest Action)
{
    internal const string Name = "tray-viewer";
}

internal sealed record Request(string Command, string? Tunnel = null, int TunnelPort = 0, int LocalPort = 0,
    GitHubCredential? SignIn = null, int Version = Control.ProtocolVersion, int? ServicePid = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Server = null) : AppSelection
{
    internal void RequireCompatible()
    {
        if (Version != Control.ProtocolVersion) throw new InvalidDataException("Incompatible control protocol.");
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RelayOrigin { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ViewerCommand? Viewer { get; init; }

    internal static Request ForViewer(LocalServerStatus server, DesktopRequest action) =>
        new(ViewerCommand.Name, Server: server.Name) { RelayOrigin = server.Origin, Viewer = new(server.SignInId, action) };

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetIp { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeTraffic { get; init; }

    internal bool TrafficCatalog => Command == TunnelListing.Command && IncludeTraffic;

    internal string? TunnelName => Control.TunnelName(Tunnel);

    internal static Request Open(Mapping map) =>
        new(map.OpenCommand, Control.TunnelId(map.Tunnel), map.TunnelPort, map.LocalPort)
        { App = map.App, Ssh = map.Ssh, TargetIp = map.TargetIp?.ToString() };

    internal Mapping OpenMapping() => CreateMapping(Command, TunnelName, TunnelPort, LocalPort, TargetIp);

    // Normalize only the tunnel in ROLE:TUNNEL:PORT. The command determines which port it names.
    internal string? RemovalName => Tunnel?.Split(':') is [var role, var tunnel, var port]
        ? $"{role}:{Control.TunnelName(tunnel)}:{port}" : null;

    // Older services identified clients by listen port. Never let one disconnect the wrong mapping.
    internal static Request RemoveMapping(bool host, string mappingName) =>
        new(host ? "unhost" : "disconnect-tunnel-port", mappingName);
}
internal sealed record Reply(bool Success, string Message, int Version = Control.ProtocolVersion);

[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(Reply))]
internal sealed partial class ControlJson : JsonSerializerContext;

internal static class Control
{
    // Host and connect now create durable mappings, not just sessions for this service lifetime.
    internal const int ProtocolVersion = 3;
    // The v3 control pipe and v1 approval helper share a fixed transport ID, not the CLI grammar.
    internal static string TunnelId(TunnelKey tunnel) => $"relay/{tunnel}";
    internal static string? TunnelName(string? id) => id?.Split('/') is ["relay", var server, var name] ? $"{server}/{name}" : id;

    internal static readonly string PipeName = "DevTunnelSvc-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserName)))[..20];
    internal const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    internal const int MaxFrame = 32 * 1024;

    // Allow for escaping inside Reply.Message. Viewer forms can include 16 public keys and 128 host pins.
    internal static int ReplyLimit(Request request) => request switch
    {
        { TrafficCatalog: true } => 4 * 1024 * 1024,
        { Command: ViewerCommand.Name } => 6 * DesktopWire.MaxReply,
        _ => MaxFrame
    };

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
        return await ReadReplyAsync(pipe, limit.Token, ReplyLimit(request));
    }

    internal static async Task<string> ReadReplyAsync(Stream pipe, CancellationToken ct, int maxFrame = MaxFrame)
    {
        var reply = await ReadAsync(pipe, ControlJson.Default.Reply, ct, maxFrame);
        if (reply.Version != ProtocolVersion)
            throw new InvalidDataException("Incompatible service protocol. Restart the service with the matching executable.");
        if (!reply.Success)
            throw new InvalidOperationException(reply.Message);
        return reply.Message;
    }

    internal static async Task<T> ReadAsync<T>(Stream stream, JsonTypeInfo<T> type, CancellationToken ct, int maxFrame = MaxFrame)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, ct);
        var size = BinaryPrimitives.ReadInt32BigEndian(header);
        if (size < 1 || size > maxFrame)
            throw new InvalidDataException("Invalid control message length.");
        var body = new byte[size];
        await stream.ReadExactlyAsync(body, ct);
        return JsonSerializer.Deserialize(body, type) ?? throw new InvalidDataException("Empty control message.");
    }

    internal static Task WriteAsync<T>(Stream stream, T value, JsonTypeInfo<T> type, CancellationToken ct) =>
        WriteFrameAsync(stream, JsonSerializer.SerializeToUtf8Bytes(value, type), MaxFrame, ct);

    internal static Task WriteReplyAsync(Stream stream, Reply reply, CancellationToken ct, int maxFrame = MaxFrame)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(reply, ControlJson.Default.Reply);
        if (body.Length > maxFrame)
            return WriteAsync(stream, new Reply(Success: false, "Service result exceeds the control message size limit. For catalogs, try 'list --server NAME'."), ControlJson.Default.Reply, ct);
        return WriteFrameAsync(stream, body, maxFrame, ct);
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] body, int maxFrame, CancellationToken ct)
    {
        if (body.Length > maxFrame)
            throw new InvalidDataException("Control message is too large.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, body.Length);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }
}
