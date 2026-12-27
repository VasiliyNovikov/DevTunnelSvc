using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevTunnelSvc.Protocol;

// Only the display data can enter the browser's untrusted XAML frame.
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

// Windows reads the envelope natively. In a browser only the parent sees KeyIds.
public sealed record PortalDocument(PortalPage Screen, Guid[] KeyIds);
public sealed record PortalLaunch(Guid Launch)
{
    public override string ToString() => "[viewer launch]";
}

public static class PortalFields
{
    public const string DuplicateKeyName = "This key name is already in use.";
    private const int MaxHostnameLength = 253;

    public static string? NameError(string? name) => RelayApi.IsName(name) ? null :
        "Use 1-32 lowercase letters, digits or hyphens, starting with a letter or digit.";

    public static string? UsernameError(string? username) =>
        string.IsNullOrWhiteSpace(username) || username.Length > 128 || username.Any(char.IsControl)
            ? "Enter an SSH username." : null;

    public static string? HostnameError(string? address) => HasHostnameSyntax(address) ? null :
        "Enter the web application's hostname without a URL, port or path.";

    internal static string InvalidEncodedHostname =>
        $"Use the application's exact Punycode hostname: at most 63 bytes per label and {MaxHostnameLength} bytes total, including any trailing dot.";

    private static bool HasHostnameSyntax([NotNullWhen(true)] string? address)
    {
        if (string.IsNullOrEmpty(address) || address.Length > MaxHostnameLength) return false;
        // The WebAssembly form uses invariant globalization. Leave IDN conversion and encoded sizes to the relay.
        return Ascii.IsValid(address)
            ? Uri.CheckHostName(address) is UriHostNameType.Dns or UriHostNameType.IPv4
            : address.All(c => !char.IsAscii(c) || char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
    }

    public static string? PreviewHost(string? address)
    {
        if (!HasHostnameSyntax(address)) return null;
        if (!Ascii.IsValid(address))
        {
            address = EncodeHostname(address);
            if (!HasHostnameSyntax(address)) return null;
        }
        return new UriBuilder(Uri.UriSchemeHttp, address).Uri.IdnHost;
    }

    private static string? EncodeHostname(string address)
    {
        var idn = new IdnMapping();
        var labels = address.Split('.', '\u3002', '\uff0e', '\uff61');
        try
        {
            for (var i = 0; i < labels.Length; i++)
            {
                if (Ascii.IsValid(labels[i])) continue;
                var label = labels[i].ToLowerInvariant();
                labels[i] = idn.GetAscii(label);
                // Normalize only for comparison: NFKC could turn a disallowed character like U+2024 into a dot before IDNA sees it.
                if (idn.GetUnicode(labels[i]) != label.Normalize(NormalizationForm.FormKC)) return null;
            }
            return string.Join('.', labels);
        }
        catch (ArgumentException) { return null; }
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, IgnoreReadOnlyProperties = true, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(PortalPage))]
[JsonSerializable(typeof(PortalRequest))]
[JsonSerializable(typeof(PortalDocument))]
[JsonSerializable(typeof(PortalLaunch))]
public sealed partial class PortalJson : JsonSerializerContext;
