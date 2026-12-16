#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
#:include GitChanges.cs
#:include QualityPolicy.cs
using System.Xml.Linq;

if (args.Length > 1)
{
    Console.Error.WriteLine("Usage: dotnet eng/guard.cs [base-revision]");
    return 2;
}

var revision = args.SingleOrDefault() ?? (Environment.GetEnvironmentVariable("GITHUB_REF_TYPE") == "tag"
    ? GitChanges.ReleaseBase() : Environment.GetEnvironmentVariable("QUALITY_BASE"));
var changes = new GitChanges(revision);
var viewers = changes.Files.Any(QualityPolicy.AffectsViewers);
Console.WriteLine($"Compared HEAD with {changes.Base}. Browser verification required: {viewers}.");
if (viewers && Environment.GetEnvironmentVariable("GITHUB_OUTPUT") is { Length: > 0 } output)
    File.AppendAllText(output, "viewers=true\n");

const string trailers = "--format=%(trailers:key=Quality-Exception,valueonly)";
var range = $"{changes.Base}..HEAD";
var corrections = GitChanges.Git("log", trailers, range);
var failures = 0;
CheckProjects();
foreach (var sha in GitChanges.Git("rev-list", "--first-parent", range).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
{
    var commit = new GitChanges(sha + "^", sha);
    var reasons = GitChanges.Git("show", "--no-patch", trailers, sha);
    foreach (var (key, risk) in Exceptions(commit))
    {
        var justified = HasReason(reasons, key) || HasReason(corrections, $"{sha}:{key}");
        Console.Error.WriteLine($"{sha}:{key}: {risk}. " + (justified ? "Review the Quality-Exception justification."
            : $"Use Quality-Exception: {key} <reason> in the introducing commit, or Quality-Exception: {sha}:{key} <reason> in a follow-up. Recheck SHA keys after rebase."));
        if (!justified) failures++;
    }
}
return failures == 0 ? 0 : 1;

static bool HasReason(string trailers, string key) => trailers.Split('\n').Any(line =>
    line.StartsWith(key + " ", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(line[(key.Length + 1)..]));

static IEnumerable<(string Key, string Risk)> Exceptions(GitChanges commit)
{
    foreach (var file in commit.Files)
    {
        if (file == Repository.BaselineFile)
        {
            var before = XElement.Parse(GitChanges.Git("show", $"{commit.Base}:{file}"));
            var after = XElement.Parse(GitChanges.Git("show", $"{commit.Head}:{file}"));
            foreach (var gate in QualityPolicy.Relaxed(before, after)) yield return ($"{file}:{gate}", "weaker threshold");
        }
        if (!QualityPolicy.Inspect(file)) continue;
        var lines = commit.Lines(file).ToArray();
        foreach (var line in lines)
        {
            if (QualityPolicy.Risk(file, line.Text, line.Removed) is not { } risk) continue;
            if (line.Removed && QualityPolicy.PreservesDependencies(line.Text, lines)) continue;
            yield return ($"{file}:{(line.Removed ? "old-" : "")}{line.Number}", risk);
        }
    }
}

static void CheckProjects()
{
    var tracked = GitChanges.Git("ls-tree", "-rz", "--name-only", "HEAD", "--", "DevTunnelSvc")
        .Split('\0').Where(p => p.EndsWith(".csproj", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
    var solution = XElement.Parse(GitChanges.Git("show", "HEAD:DevTunnelSvc.slnx")).Descendants("Project")
        .Select(p => (string)p.Attribute("Path")!).Where(p => p.StartsWith("DevTunnelSvc/", StringComparison.Ordinal));
    var measured = Repository.Components.Select(c => Path.GetRelativePath(Repository.Root, Repository.Project(c)).Replace('\\', '/'))
        .ToHashSet(StringComparer.Ordinal);
    if (!tracked.Remove("DevTunnelSvc/BrowserSsh/DevTunnelSvc.BrowserSsh.csproj") ||
        !tracked.SetEquals(measured) || !measured.SetEquals(solution))
        throw new InvalidDataException("Keep all production projects in the solution and Repository.Components. BrowserSsh is checked separately with the viewer assets.");
}
