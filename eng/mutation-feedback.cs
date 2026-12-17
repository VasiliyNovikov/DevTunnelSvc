#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
#:include GitChanges.cs
#:include MutationShards.cs
#:include MutationTarget.cs
#:include MutationFeedback.cs
using System.Text.Json;

var sharded = args is ["--sharded", ..];
var revisions = sharded ? args[1..] : args;
if (revisions.Length > 1)
{
    Console.Error.WriteLine("Usage: dotnet eng/mutation-feedback.cs [--sharded] [base-revision]");
    return 2;
}

var output = Path.Combine(Repository.MutationOutput, "changed-lines.json");
File.Delete(output);
var changes = GitChanges.ForRun(revisions.SingleOrDefault());
var changed = changes.Files.Where(path => path.StartsWith("DevTunnelSvc/", StringComparison.Ordinal) && path.EndsWith(".cs", StringComparison.Ordinal))
    .ToDictionary(path => path, path => changes.Lines(path).Where(line => !line.Removed).Select(line => line.Number).ToArray(), StringComparer.Ordinal);
var findings = new List<MutationFinding>();
foreach (var target in MutationTarget.All(sharded))
{
    using var report = JsonDocument.Parse(File.ReadAllBytes(target.Report));
    findings.AddRange(MutationFeedback.Find(report.RootElement, target, changed, file => GitChanges.Git("show", $"HEAD:{file}")));
}
var ordered = findings.OrderBy(f => f.File, StringComparer.Ordinal).ThenBy(f => f.Line).ThenBy(f => f.Id, StringComparer.Ordinal).ToArray();
var head = GitChanges.Git("rev-parse", "HEAD").Trim();
File.WriteAllBytes(output, JsonSerializer.SerializeToUtf8Bytes(new { changes.Base, Head = head, Findings = ordered },
    new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

var groups = ordered.GroupBy(f => (f.File, f.Line)).ToArray();
Console.WriteLine($"{ordered.Length} surviving or uncovered mutants on {groups.Length} changed lines. Full report: {output}");
var actions = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";
foreach (var group in groups.Take(10))
{
    var (file, line) = group.Key;
    var prefix = actions ? $"::notice file={MutationFeedback.EscapePath(file)},line={line}::" : $"{file}:{line}: ";
    var missed = group.Count(f => f.Status == "NoCoverage");
    Console.WriteLine($"{prefix}{group.Count() - missed} survived, {missed} uncovered. Review observable behavior in the mutation report.");
}
return 0;
