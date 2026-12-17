using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Apps;

internal sealed record AppOffer(string Tunnel, int TunnelPort, int LocalPort, HostedApp? App, AppPublicKey[] Keys, int Version)
{
    internal const int CurrentVersion = 1;
    internal const int SshVersion = 2;
    internal bool IsSshServer => Version == SshVersion;

    internal Mapping Validate()
    {
        // A missing v1 app must never be interpreted as a request for an unrestricted shell.
        if (Version != (App is null ? SshVersion : CurrentVersion)) throw new InvalidDataException("Incompatible app approval protocol.");
        App?.Validate();
        if (Keys.Length is 0 or > 12 || Keys.Contains(null))
            throw new InvalidDataException("Review requires between 1 and 12 plain SSH keys.");
        return Mapping.Create(host: true, Control.TunnelName(Tunnel), TunnelPort, LocalPort);
    }

    internal FrozenSet<AppPublicKey> ApprovedKeys() => Keys.ToFrozenSet();

    internal string Review(string account, string digest)
    {
        var map = Validate();
        var keys = string.Join("\n", Keys.Select(k => k.Describe()));
        if (App is null)
            return $"""
                Allow unrestricted SSH administrator access as {account}?

                Each key below can run arbitrary commands, start interactive shells and access files as administrator.
                This grants full control of this computer, not access to a single app.
                {keys}

                Mapping: {map.Route}
                {digest}

                Only approve trusted keys. Changes to authorized_keys do not change this approval. Stop suspends access; unhost, logout or Windows sign-out revoke it.
                """;
        var command = JsonSerializer.Serialize([App.Executable, .. App.Arguments], AppOfferJson.Default.StringArray);
        var folder = JsonSerializer.Serialize(App.WorkingDirectory, AppOfferJson.Default.String);
        return $"""
            Allow remote administrator access as {account}?

            Each key below can start and control this app as administrator. An interactive shell grants full control of this computer.
            {keys}

            Mapping: {map.Route}
            Executable and arguments: {command}
            Working directory: {folder}
            Executable SHA-256: {digest}

            Only approve trusted apps, arguments and keys. Changes to authorized_keys do not change this approval. Stop suspends access; unhost, logout or Windows sign-out revoke it.
            """;
    }
}

// Never saved. A verified successor must pin the same executable bytes before accepting this grant.
internal sealed record AppGrant(Guid Id, AppOffer Offer, string Digest);
internal sealed record ApprovalTransfer(int Protocol, string Target, int Count);

[JsonSourceGenerationOptions(RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(AppGrant))]
[JsonSerializable(typeof(ApprovalTransfer))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(string))]
internal sealed partial class AppOfferJson : JsonSerializerContext;
