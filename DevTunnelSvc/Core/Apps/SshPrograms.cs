using System.Diagnostics;
using System.Text.Json.Serialization;

namespace DevTunnelSvc.Apps;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SshOptions(bool LoadProfile, string[] Environment)
{
    internal static StringComparer NameComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static Dictionary<string, string> ParseEnvironment(IEnumerable<string> assignments)
    {
        if (assignments is null) throw new ArgumentException("Missing SSH environment.");
        var variables = new Dictionary<string, string>(NameComparer);
        foreach (var assignment in assignments)
        {
            if (assignment?.Split('=', 2) is not [var name, var value] || !IsName(name) || value.Contains('\0'))
                throw new ArgumentException("Use --env NAME=VALUE. Names must start with a letter or underscore and contain only ASCII letters, digits and underscores.");
            if (!variables.TryAdd(name, value)) throw new ArgumentException("Specify each --env name only once.");
        }
        return variables;
    }

    private static bool IsName(string name) => name.Length > 0 && !char.IsAsciiDigit(name[0]) &&
        name.All(c => c == '_' || char.IsAsciiLetterOrDigit(c));
}

// Only host-ssh supplies these programs. Neither the client nor a saved mapping selects an executable.
internal abstract class SshPrograms(SshOptions? options = null)
{
    internal delegate SshPrograms Factory(string home, SshOptions? options);

    protected bool LoadProfile { get; } = options is { LoadProfile: true };
    protected Dictionary<string, string> Variables { get; } = options is null ? [] : SshOptions.ParseEnvironment(options.Environment);
    internal abstract HostedApp Shell { get; }
    internal abstract HostedApp? Sftp { get; }
    internal HostedApp? Command(string? line) => string.IsNullOrEmpty(line) || line.Contains('\0') ? null : Interpret(line);
    protected abstract HostedApp Interpret(string line);

    internal IDictionary<string, string> ApplyVariables(IDictionary<string, string> child)
    {
        foreach (var (name, value) in Variables) child[name] = value;
        return child;
    }

    // Closing the group stops the command and attached children, not processes that deliberately detached.
    internal abstract (Process Child, IDisposable Group) Start(ProcessStartInfo start);
}
