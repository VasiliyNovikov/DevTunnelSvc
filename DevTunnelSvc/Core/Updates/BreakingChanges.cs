using System.Text;
using System.Text.RegularExpressions;

namespace DevTunnelSvc.Updates;

internal static partial class BreakingChanges
{
    internal const string More = "See https://github.com/VasiliyNovikov/DevTunnelSvc/releases for the full release notes.";
    internal const int MaxLength = 4096;
    private const string Heading = "## Breaking changes by version";
    private const string Title = "Breaking changes:";

    // Only the bounded, printable list prepended by release CI belongs in a terminal or dialog.
    [GeneratedRegex(@"\A- (v[0-9.]{5,32}): [!-~][ -~]{0,511}\z")]
    private static partial Regex Entry();

    internal static string? Since(ReleaseInfo release, string current, string? otherVersion = null)
    {
        using var notes = new StringReader(release.Body ?? "");
        if (notes.ReadLine() != Heading || ReleaseUpdate.StableVersion(release.TagName) is not { } latest) return null;
        var changes = new StringBuilder(Title);
        while (notes.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.StartsWith("- ", StringComparison.Ordinal)) break;
            if (!Applies(line, latest, current, otherVersion)) continue;
            if (changes.Length + line.Length + More.Length + 2 > MaxLength)
            {
                changes.Append('\n').Append(More);
                break;
            }
            changes.Append('\n').Append(line);
        }
        return changes.Length == Title.Length ? null : changes.ToString();
    }

    private static bool Applies(string line, Version latest, string current, string? otherVersion)
    {
        var tag = Entry().Match(line).Groups[1].Value;
        if (ReleaseUpdate.StableVersion(tag) is not { } version || version > latest) return false;
        return ReleaseUpdate.IsNewer(current, version) || (otherVersion is not null && ReleaseUpdate.IsNewer(otherVersion, version));
    }
}
