using System.Text.RegularExpressions;

namespace DevTunnelSvc.Tunnels;

internal sealed partial record SshServer(string Name, string Destination, int Port, string? Key, Guid Owner)
{
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,31}\z")]
    private static partial Regex NamePattern();

    internal static bool ValidName(string name) => NamePattern().IsMatch(name);
    internal static string RequireName(string? name) => name is not null && ValidName(name) ? name :
        throw new ArgumentException("Use 1-32 lowercase letters, digits or hyphens, starting with a letter or digit.");

    internal (string User, string Host) Address()
    {
        if (Destination?.Split('@') is not [var user, var host] || string.IsNullOrWhiteSpace(user) ||
            user.Any(char.IsControl) || Uri.CheckHostName(host) == UriHostNameType.Unknown)
            throw new ArgumentException("Expected an SSH destination in user@hostname form.");
        return (user, host.Trim('[', ']'));
    }

    internal void Validate()
    {
        RequireName(Name);
        _ = Address();
        if (Port is < 1 or > 65535) throw new ArgumentException("SSH port must be between 1 and 65535.");
        if (Owner == Guid.Empty) throw new ArgumentException("Missing SSH registration identifier.");
        if (Key is not null && !HomeRelative(Key) && !Path.IsPathFullyQualified(Key))
            throw new ArgumentException("Expected an absolute or home-relative SSH key path.");
    }

    private static bool HomeRelative(string path) => path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith(@"~\", StringComparison.Ordinal);
    internal static string? FromCli(string? key) => key is null || HomeRelative(key) ? key : Path.GetFullPath(key);
    internal string IdentityFile(string home) => Key is null ? Path.Combine(home, ".ssh", "id_rsa") :
        HomeRelative(Key) ? Path.Join(home, Key[2..]) : Key;
}
