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

var changes = new GitChanges(args.SingleOrDefault() ?? Environment.GetEnvironmentVariable("QUALITY_BASE"));
var reasons = GitChanges.Git("log", "--format=%(trailers:key=Quality-Exception,valueonly)", $"{changes.Base}..HEAD");
var failures = 0;
CheckProjects();
foreach (var file in changes.Files)
{
    if (file == Repository.BaselineFile)
    {
        var before = XElement.Parse(GitChanges.Git("show", $"{changes.Base}:{file}"));
        var after = XElement.Parse(GitChanges.Git("show", $"HEAD:{file}"));
        foreach (var gate in QualityPolicy.Relaxed(before, after)) Flag($"{file}:{gate}", "weaker threshold");
    }
    if (!QualityPolicy.Inspect(file)) continue;
    foreach (var (number, text) in changes.AddedLines(file))
        if (QualityPolicy.Risk(file, text) is { } risk) Flag($"{file}:{number}", risk);
}
var viewers = changes.Files.Any(QualityPolicy.AffectsViewers);
Console.WriteLine($"Compared HEAD with {changes.Base}. Browser verification required: {viewers}.");
if (viewers && Environment.GetEnvironmentVariable("GITHUB_OUTPUT") is { Length: > 0 } output)
    File.AppendAllText(output, "viewers=true\n");
return failures == 0 ? 0 : 1;

void Flag(string key, string risk)
{
    var prefix = key + " ";
    var justified = reasons.Split('\n').Any(line =>
        line.StartsWith(prefix, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(line[prefix.Length..]));
    Console.Error.WriteLine($"{key}: {risk}. " + (justified ? "Review the Quality-Exception justification."
        : $"Restore the gate or add a commit trailer: Quality-Exception: {key} <reason>"));
    if (!justified) failures++;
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
