using System.Diagnostics;
using System.Globalization;

internal sealed class GitChanges
{
    internal string Base { get; }
    internal string[] Files { get; }

    internal GitChanges(string? revision)
    {
        if (!string.IsNullOrEmpty(revision) && revision.All(c => c == '0'))
            revision = Git("merge-base", "origin/main", "HEAD").Trim();
        if (string.IsNullOrEmpty(revision)) revision = "HEAD^";
        Base = Git("rev-parse", "--verify", "--end-of-options", $"{revision}^{{commit}}").Trim();
        Files = Git("diff", "--no-renames", "--name-only", "-z", Base, "HEAD").Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    internal IEnumerable<(int Number, string Text)> AddedLines(string path) =>
        Parse(Git("--literal-pathspecs", "diff", "--no-ext-diff", "--no-color", "--no-renames", "-U0", Base, "HEAD", "--", path));

    internal static IEnumerable<(int Number, string Text)> Parse(string patch)
    {
        var number = 0;
        foreach (var line in patch.Split('\n'))
        {
            if (line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                var start = line.IndexOf('+') + 1;
                number = int.Parse(line.AsSpan(start, line.IndexOfAny([',', ' '], start) - start), CultureInfo.InvariantCulture);
            }
            else if (number > 0 && line.StartsWith('+'))
                yield return (number++, line[1..]);
            else if (line.StartsWith(' ')) number++;
        }
    }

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
