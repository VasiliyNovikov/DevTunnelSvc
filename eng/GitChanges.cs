using System.Diagnostics;
using System.Globalization;

internal sealed class GitChanges
{
    internal string Base { get; }
    internal string Head { get; }
    internal string[] Files { get; }

    internal static GitChanges ForRun(string? revision) => new(revision ??
        (Environment.GetEnvironmentVariable("GITHUB_REF_TYPE") == "tag" ? ReleaseBase() : Environment.GetEnvironmentVariable("QUALITY_BASE")));

    internal GitChanges(string? revision, string head = "HEAD")
    {
        Head = head;
        if (!string.IsNullOrEmpty(revision) && revision.All(c => c == '0'))
            revision = Git("merge-base", "origin/main", "HEAD").Trim();
        if (string.IsNullOrEmpty(revision)) revision = "HEAD^";
        Base = Git("rev-parse", "--verify", "--end-of-options", $"{revision}^{{commit}}").Trim();
        Files = Git("diff", "--no-renames", "--name-only", "-z", Base, Head).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string ReleaseBase()
    {
        // A failed release leaves a tag. Only the introduction of this policy is a trustworthy lower bound.
        var first = Git("rev-list", "--first-parent", "--reverse", "HEAD", "--", "eng/guard.cs").Split('\n')[0].Trim();
        if (first.Length == 0) throw new InvalidDataException("Cannot determine the start of release verification.");
        return first + "^";
    }

    internal IEnumerable<ChangedLine> Lines(string path) =>
        Parse(Git("--literal-pathspecs", "diff", "--no-ext-diff", "--no-color", "--no-renames", "-U0", Base, Head, "--", path));

    internal static IEnumerable<ChangedLine> Parse(string patch)
    {
        int old = 0, current = 0;
        foreach (var line in patch.Split('\n'))
        {
            if (line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                var ranges = line.Split(' ', 4);
                old = Start(ranges[1]);
                current = Start(ranges[2]);
            }
            else if (current > 0 && line.StartsWith('+')) yield return new(current++, line[1..]);
            else if (old > 0 && line.StartsWith('-')) yield return new(old++, line[1..], Removed: true);
            else if (line.StartsWith(' ')) { old++; current++; }
        }

        static int Start(string range) => int.Parse(range.Split(',')[0].AsSpan(1), CultureInfo.InvariantCulture);
    }

    internal readonly record struct ChangedLine(int Number, string Text, bool Removed = false);

    internal static string Git(params string[] args)
    {
        var result = Process.RunAndCaptureText(new ProcessStartInfo("git", args)
        {
            WorkingDirectory = Repository.Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (result.ExitStatus.ExitCode != 0)
            throw new InvalidOperationException($"Git comparison failed ({result.ExitStatus.ExitCode}): {result.StandardError}");
        return result.StandardOutput;
    }
}
