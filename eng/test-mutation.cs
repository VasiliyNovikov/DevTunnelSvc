#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
#:include GitChanges.cs
#:include FixtureFiles.cs
#:include MutationShards.cs
#:include MutationTarget.cs
#:include MutationScore.cs
using System.Diagnostics;
using System.Text.Json;

const string fixtureSource = "class Fixture {}";
var fixture = Directory.CreateTempSubdirectory("devtunnel-mutation-");
try
{
    var eng = fixture.CreateSubdirectory("eng");
    foreach (var file in new[] { "Repository.cs", "GitChanges.cs", "MutationShards.cs", "MutationTarget.cs",
        "MutationScore.cs", "QualityTools.cs", "quality.cs", "mutation-scope.cs" })
        File.Copy(Path.Combine(Repository.Root, "eng", file), Path.Combine(eng.FullName, file));
    var layout = Path.Combine(eng.FullName, "mutation-shards.json");
    WriteLayout(coreCount: 4, relayCount: 2, []);
    File.WriteAllText(Path.Combine(fixture.FullName, Repository.BaselineFile), """
        <Project><PropertyGroup><detectedMutants>4</detectedMutants><validMutants>5</validMutants></PropertyGroup></Project>
        """);

    foreach (var component in Repository.Measured)
    {
        AddHtml(component);
        WriteReport(component, "Killed", "Timeout");
    }

    WriteReport("Core", "Killed", "Timeout", "Survived", "NoCoverage");
    Check(success: true, "A component below the threshold must pass when the aggregate meets it exactly.");
    WriteReport("Core", "Killed", "Timeout", "Survived", "NoCoverage", "Survived");
    Check(success: false, "Average component percentages would pass, but the aggregate is only 8/11.");
    File.WriteAllText(JsonPath("Core"), """
        {"files":{"covered":{"mutants":[{"status":"Killed"}]},"missed":{"mutants":[{"status":"Timeout"}]}}}
        """);
    Check(success: false, "A timeout alone cannot satisfy the per-file kill requirement.");
    File.Delete(JsonPath("Core"));
    Check(success: false, "A missing component must fail even when all the other reports are perfect.");

    var core = new Dictionary<string, int>
    {
        ["New.cs"] = 1, ["NewFolder/Extra.cs"] = 1, ["Apps/New.cs"] = 2, ["Service/New.cs"] = 3, ["Updates/New.cs"] = 4
    };
    AddShards("Core", core);
    AddShards("Relay", new() { ["Browser/View.cs"] = 1, ["View.cs"] = 2 });
    FixtureFiles.IsolateGit(fixture);
    GitChanges.Git("init", "--quiet", fixture.FullName);
    GitChanges.Git("-C", fixture.FullName, "add", "--", "DevTunnelSvc");

    var score = Check(success: true, "Count each shard alongside the two whole projects.", sharded: true);
    if (!score.Contains("11/11", StringComparison.Ordinal)) throw new InvalidDataException($"Unexpected shard totals: {score}");
    var summary = Path.Combine(fixture.FullName, "artifacts", "mutation", MutationScore.FileName);
    CheckScope(MutationScore.Load(summary));
    Check(success: false, "An empty scope must not launch all components.", operation: "scope");
    WriteReport("RelayProtocol", "Killed", "Survived", "Survived", "Survived");
    Check(success: false, "A failed aggregate still needs a score for the repair.", sharded: true);
    var rejection = MutationScore.Load(summary);
    if (rejection.Total != (10, 13) || rejection.Failures.Count == 0)
        throw new InvalidDataException("Rejected candidates need their actual counts and the reason for rejection.");
    WriteReport("RelayProtocol", "Killed", "Timeout");
    core["Apps/New.cs"] = 1;
    WriteShard("Core", core, part: 1);
    Check(success: false, "Two reports must not both count the same file.", sharded: true);
    if (File.Exists(summary)) throw new InvalidDataException("An incomplete run must not retain stale rejection evidence.");
    core["Apps/New.cs"] = 2;
    core["NewFolder/Extra.cs"] = 2;
    WriteShard("Core", core, part: 1);
    Check(success: false, "A placeholder for an owned subdirectory file must fail even with no mutants.", sharded: true);
    core["NewFolder/Extra.cs"] = 1;
    core["New.cs"] = 2;
    WriteShard("Core", core, part: 1);
    Check(success: false, "A filtered-out source must not disappear from the gate.", sharded: true);
    core.Remove("New.cs");
    WriteShard("Core", core, part: 1);
    Check(success: false, "The source inventory must catch a file absent from the report.", sharded: true);
    core["New.cs"] = 1;
    WriteShard("Core", core, part: 1);
    const string extra = "DevTunnelSvc/Core/NewFolder/Extra.cs";
    WriteLayout(coreCount: 4, relayCount: 2, new() { [extra] = 2 });
    Check(success: false, "Reports from before a rebalance must not pass.", sharded: true);
    core["NewFolder/Extra.cs"] = 2;
    WriteShard("Core", core, part: 1);
    WriteShard("Core", core, part: 2);
    if (Check(success: true, "Apply the reassignment to both shards.", sharded: true) != score)
        throw new InvalidDataException("Moving a source changed the aggregate score.");
    WriteLayout(coreCount: 4, relayCount: 2, new() { [extra] = 2, ["DevTunnelSvc/Core/Removed.cs"] = 2 });
    if (Check(success: true, "Only tracked paths participate in mutation testing.", sharded: true) != score)
        throw new InvalidDataException("An inactive override changed the aggregate score.");
    File.Delete(JsonPath("Relay-2"));
    Check(success: false, "A full component report cannot replace a missing shard.", sharded: true);

    WriteLayout(coreCount: 5, relayCount: 2, []);
    Check(success: false, "Do not schedule a newly added shard without tracked work.", operation: "mutation-matrix");
    WriteLayout(coreCount: 5, relayCount: 1, new() { [extra] = 5 });
    var matrix = JsonSerializer.Deserialize<string[]>(Check(success: true, "Emit the candidate matrix.", operation: "mutation-matrix"));
    if (matrix is null || !matrix.SequenceEqual(["Core-1", "Core-2", "Core-3", "Core-4", "Core-5", Repository.NativeHost, "RelayProtocol", "Relay-1"]))
        throw new InvalidDataException("Use the configured shard counts without losing the whole-component jobs.");
    core["NewFolder/Extra.cs"] = 5;
    AddShards("Core", core);
    WriteShard("Relay", new() { ["Browser/View.cs"] = 1, ["View.cs"] = 1 }, part: 1);
    if (Check(success: true, "Score the resized matrix.", sharded: true) != score)
        throw new InvalidDataException("Resizing must not change the aggregate score.");
    File.Delete(JsonPath("Core-5"));
    Check(success: false, "Require the new shard even when an old report is available.", sharded: true);
    WriteLayout(coreCount: 0, relayCount: 1, []);
    Check(success: false, "A zero count cannot disable a project.", operation: "mutation-matrix");

    void WriteLayout(int coreCount, int relayCount, Dictionary<string, int> files) =>
        File.WriteAllText(layout, JsonSerializer.Serialize(new { Counts = new { Core = coreCount, Relay = relayCount }, Files = files }));

    string JsonPath(string name) =>
        Path.Combine(fixture.FullName, "artifacts", "mutation", name, "reports", "mutation-report.json");

    void AddHtml(string name)
    {
        var path = JsonPath(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(Path.ChangeExtension(path, "html"), "<html></html>");
    }

    void AddShards(string component, Dictionary<string, int> owners)
    {
        foreach (var file in owners.Keys)
        {
            var path = Path.Combine(fixture.FullName, "DevTunnelSvc", component, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, fixtureSource);
        }
        foreach (var part in owners.Values.Distinct())
        {
            AddHtml($"{component}-{part}");
            WriteShard(component, owners, part);
        }
    }

    void WriteShard(string component, Dictionary<string, int> owners, int part)
    {
        var files = owners.ToDictionary(pair => pair.Key, pair => FileReport(pair.Key, pair.Value == part));
        File.WriteAllText(JsonPath($"{component}-{part}"), JsonSerializer.Serialize(new { files }));
    }

    static object FileReport(string file, bool selected)
    {
        if (!selected && file.Contains('/'))
            return new { language = "none", source = "File ignored by mutate filter", mutants = Array.Empty<object>() };
        return new
        {
            language = "cs",
            source = fixtureSource,
            mutants = new object[]
            {
                new { status = "CompileError" },
                new { status = "Ignored", statusReason = "Excluded before the mutate filter" },
                selected ? new { status = "Killed" } : new { status = "Ignored", statusReason = "Removed by mutate filter" }
            }
        };
    }

    void WriteReport(string component, params string[] statuses)
    {
        var mutants = statuses.Select(status => new { status });
        File.WriteAllText(JsonPath(component), JsonSerializer.Serialize(new { files = new { example = new { mutants } } }));
    }

    string Check(bool success, string message, bool sharded = false, string operation = "mutation-check")
    {
        var command = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = fixture.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        command.Environment.Remove("GITHUB_OUTPUT");
        if (operation == "scope") command.ArgumentList.Add(Path.Combine(eng.FullName, "mutation-scope.cs"));
        else
        {
            command.ArgumentList.Add(Path.Combine(eng.FullName, "quality.cs"));
            command.ArgumentList.Add(operation);
        }
        if (sharded) command.ArgumentList.Add("--sharded");
        var result = Process.RunAndCaptureText(command);
        if ((result.ExitStatus.ExitCode == 0) != success || (operation == "scope" && result.ExitStatus.ExitCode != 2))
            throw new InvalidDataException($"{message} {result.StandardOutput}{result.StandardError}");
        return result.StandardOutput;
    }
}
finally { FixtureFiles.DeleteGitFixture(fixture); }

static void CheckScope(MutationScore previous)
{
    const string modified = "DevTunnelSvc/Core/New.cs";
    const string added = "DevTunnelSvc/Relay/Browser/Added.cs";
    var sources = previous.Files.Keys.ToHashSet(StringComparer.Ordinal);
    sources.Remove("DevTunnelSvc/Relay/View.cs");
    sources.Add(added);
    var targets = MutationTarget.Scope([modified, modified.Replace('/', '\\'), added], sources);
    if (targets.Length != 2 || !targets.Single(t => t.Component == "Core").Filters().SequenceEqual(["New.cs"]) ||
        !targets.Single(t => t.Component == "Relay").Filters().SequenceEqual(["Browser/Added.cs"]) ||
        targets.Any(t => t.Report == Repository.MutationReport(t.Component)))
        throw new InvalidDataException("Filter only affected files and keep partial reports separate from the gate.");
    try
    {
        MutationTarget.Scope([modified, "DevTunnelSvc.Tests/Example.cs"], sources);
        throw new InvalidDataException("Reject an invalid scope rather than silently dropping a file.");
    }
    catch (ArgumentException) { }

    var measured = new MutationScore(Repository.NativeHost, [], []);
    measured.Add(modified, JsonElement.Parse("""{"mutants":[{"status":"Killed"},{"status":"Timeout"},{"status":"NoCoverage"},{"status":"Survived"}]}"""));
    measured.Add(added, JsonElement.Parse("""{"mutants":[{"status":"Killed"}]}"""));
    if (measured.Estimate(previous, sources) != (12, 14) || previous.Total != (11, 11))
        throw new InvalidDataException("Replace counts for measured files, drop deletions and leave the reference unchanged.");
    sources.Add("DevTunnelSvc/Core/Unmeasured.cs");
    if (measured.Estimate(previous, sources) != null)
        throw new InvalidDataException("Do not extrapolate over a source missing from both runs.");
}
