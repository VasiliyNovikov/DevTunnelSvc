using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevTunnelSvc.Protocol;

internal sealed record SshGreeting(string Username, byte[] PublicKey, string Fingerprint);
internal sealed record SshLogin(byte[] Session, string Host, string Algorithm);
internal sealed record SshReply(byte[]? Signature, string? Error);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(SshGreeting))]
[JsonSerializable(typeof(SshLogin))]
[JsonSerializable(typeof(SshReply))]
internal sealed partial class TerminalJson : JsonSerializerContext;
