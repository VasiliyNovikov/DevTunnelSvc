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
    private const int ConfiguredSshVersion = 3;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SshOptions? Ssh { get; init; }

    internal static int SshVersionFor(SshOptions? options) => options is null ? SshVersion : ConfiguredSshVersion;
    internal bool IsSshServer => Version == SshVersionFor(Ssh);

    internal Mapping Validate()
    {
        // A missing v1 app must never be interpreted as a request for an unrestricted shell.
        if (App is null ? !IsSshServer : Version != CurrentVersion || Ssh is not null)
            throw new InvalidDataException("Incompatible app approval protocol.");
        App?.Validate();
        if (Ssh is not null)
        {
            var variables = SshOptions.ParseEnvironment(Ssh.Environment);
            // The helper owns the initial directory and cmd.exe's executable search policy.
            if (variables.ContainsKey("USERPROFILE") || variables.ContainsKey("NoDefaultCurrentDirectoryInExePath"))
                throw new InvalidDataException("Cannot override USERPROFILE or NoDefaultCurrentDirectoryInExePath with --elevated.");
        }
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
                {digest}{StartupReview()}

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

    private string StartupReview()
    {
        if (Ssh is null) return "";
        var profiles = Ssh.LoadProfile
            ? "Load for shells and commands. User-editable scripts, including future changes, run as administrator."
            : "Disabled.";
        var variables = JsonSerializer.Serialize(Ssh.Environment, AppOfferJson.Default.StringArray);
        return $"\nPowerShell profiles: {profiles}\nEnvironment overrides (can run additional code as administrator): {variables}";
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
