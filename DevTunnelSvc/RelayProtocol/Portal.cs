using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevTunnelSvc.Protocol;

// Data that can leave the authenticated document. Form tokens, key IDs and viewer grants stay there.
public sealed record PortalKey(string Label, string? PublicKey = null);
public sealed record PortalHost(string Name, int Port, string Fingerprint)
{
    public string DisplayName => $"{Name}:{Port}";
}
public sealed record DesktopTicket(Guid Id, string Proof)
{
    public override string ToString() => "[desktop viewer ticket]";
}

public sealed record PortalPage(string Page)
{
    public string? User { get; init; }
    public string? Error { get; init; }
    public bool Demo { get; init; }
    public bool Preview { get; init; }
    public bool Terminal { get; init; }
    public string? Command { get; init; }
    public string Name { get; init; } = "";
    public int Port { get; init; }
    public string? Protocol { get; init; }
    public string Address { get; init; } = "localhost";
    public string? Username { get; init; }
    public int SelectedKey { get; init; }
    public string? KeyLabel { get; init; }
    public string? SelectedImport { get; init; }
    public PortalKey[] Keys { get; init; } = [];
    public string[] Imports { get; init; } = [];
    public PortalHost[] Hosts { get; init; } = [];

    public string SelectedProtocol => Protocol ?? (Preview, Terminal) switch
    {
        (false, _) => "ssh",
        (_, true) when Port % 100 == 22 => "ssh",
        _ when Port % 1000 == 443 => "https",
        _ => "http"
    };
}

public sealed record PortalRequest(string Action, string? Value = null, int Index = -1, string? Protocol = null);

// Only the authenticated parent reads this envelope. It forwards Screen, never KeyIds, to the XAML frame.
public sealed record PortalDocument(PortalPage Screen, Guid[] KeyIds);
public sealed record PortalLaunch(Guid Launch)
{
    public override string ToString() => "[viewer launch]";
}

public static class PortalFields
{
    public const string DuplicateKeyName = "This key name is already in use.";

    public static string? NameError(string? name) => RelayApi.IsName(name) ? null :
        "Use 1-32 lowercase letters, digits or hyphens, starting with a letter or digit.";

    public static string? UsernameError(string? username) =>
        string.IsNullOrWhiteSpace(username) || username.Length > 128 || username.Any(char.IsControl)
            ? "Enter an SSH username." : null;

    public static string? HostnameError(string? address) =>
        address is { Length: > 0 and <= 253 } && Uri.CheckHostName(address) is UriHostNameType.Dns or UriHostNameType.IPv4
            ? null : "Enter the web application's hostname without a URL, port or path.";
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, IgnoreReadOnlyProperties = true, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(PortalPage))]
[JsonSerializable(typeof(PortalRequest))]
[JsonSerializable(typeof(PortalDocument))]
[JsonSerializable(typeof(PortalLaunch))]
[JsonSerializable(typeof(DesktopTicket))]
public sealed partial class PortalJson : JsonSerializerContext;
