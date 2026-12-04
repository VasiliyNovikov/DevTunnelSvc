namespace DevTunnelSvc.Platform;

internal sealed record StartupCommand(string ExecutableToken, string Arguments)
{
    internal string CommandLine => $"{ExecutableToken} {Arguments}";

    // Match the executable token written by install, never the arguments written by a particular version.
    internal bool Owns(string? entry, StringComparison comparison) =>
        entry is not null && entry.StartsWith(ExecutableToken, comparison) &&
        (entry.Length == ExecutableToken.Length || entry[ExecutableToken.Length] is ' ' or '\t');
}
