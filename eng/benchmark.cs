#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
#:include GitChanges.cs
using System.Diagnostics;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;

var cases = new Exercise[]
{
    new("dashboard", "1b59fa600a2f2b19210e183fd6f338d0a2c2c7fe",
        "The signed-in relay dashboard renders an empty alert. Omit the alert on success. On duplicate creation keep the conflict status and show the existing error with role=\"alert\". Preserve normal creation and deletion.",
        1, ["RelayTests.BrowserSignInUsesPkceAndCookieIsNotAnApiBearer"]),
    new("mapping", "8ae3f18489e85d2624c06339d937c13388f5d01b",
        """
        Replace the old port options with host TUNNEL:PORT[:TARGET_PORT] and connect TUNNEL:PORT[:LISTEN_PORT].
        Default the local port to PORT. Reject invalid mappings before contacting the service with exit 1;
        use 'Expected TUNNEL:PORT[:TARGET_PORT]' or 'Expected TUNNEL:PORT[:LISTEN_PORT]' for syntax errors.
        Signed or non-numeric ports are syntax errors. Keep the existing range error for unsigned numbers
        outside 1..65535 and the existing validation of missing clusters. For removed options
        return usage error 2 with the hint: use 'host TUNNEL:PORT[:TARGET_PORT]' or 'connect TUNNEL:PORT[:LISTEN_PORT]'.
        Preserve explicit --protocol and removal prefixes. Identify clients by tunnel port with a new
        disconnect-tunnel-port request, while old disconnect requests still address the listen port.
        Report the new identity as 'Disconnected connect:TUNNEL:PORT.' even for a legacy request.
        If that listen port is gone, return 'Mapping not found' rather than matching a different tunnel port.
        Restore only the first saved client per tunnel port. For each duplicate log this service event:
        'Skipped a saved client mapping that repeats a tunnel port.'
        """, 21,
        ["CliTests.RemovedPortOptionsPointToTheMappingSyntax", "CliTests.MappingsNameTheTunnelPortAndOptionallyTheLocalPort",
         "CliTests.MalformedMappingsFailBeforeSendingARequest", "CliTests.RemovalCommandsAddTheirMappingPrefixWhenOmitted",
         "CliTests.OnlyAnExplicitPortProtocolRequiresAProtocolAwareService",
         "ServiceTests.AnOlderCliDisconnectsByListenPortWithoutRemovingAnotherMapping",
         "ServiceTests.ClientMappingsSavedPerListenPortRestoreOncePerTunnelPort"]),
    new("recovery", "92543cd64fef9f3d715b8f42da5bb2bae32e70a2",
        "If an existing local approval helper exits during the attachment greeting, report ApprovalRequiredException instead of retrying the relay. Preserve cancellation and transient recovery. Restore must not prompt, launch a helper or reread keys. Use synthetic local fixtures only.",
        1, ["ServiceTests.HelperExitingDuringGreetingRequiresNewApprovalRatherThanARelayRetry"],
        FixtureFix: "d2d5117871cd80e705153dc1830a8ce184b14ca0")
};

if (args is [] or ["list"])
{
    foreach (var task in cases) Console.WriteLine($"{task.Id}: {task.Reference} (held-out results: {task.Expected})");
    return 0;
}
if (args is not ["prepare" or "score", var id, var revision] || cases.SingleOrDefault(c => c.Id == id) is not { } exercise)
{
    Console.Error.WriteLine("Usage: dotnet eng/benchmark.cs list | prepare <task> <guidance-revision> | score <task> <candidate-revision>");
    return 2;
}

var commit = GitChanges.Git("rev-parse", "--verify", "--end-of-options", $"{revision}^{{commit}}").Trim();
var scratch = Directory.CreateTempSubdirectory("devtunnelsvc-benchmark-");
try
{
    var root = scratch.CreateSubdirectory("snapshot").FullName;
    void Extract(string revision, params string[] paths)
    {
        var zip = Path.Combine(scratch.FullName, "snapshot.zip");
        GitChanges.Git(["archive", "--format=zip", $"--output={zip}", revision, "--", .. paths]);
        ZipFile.ExtractToDirectory(zip, root);
    }

    if (args[0] == "prepare")
    {
        Extract(exercise.Reference + "^");
        if (exercise.FixtureFix is { } fix)
        {
            // Apply only the later test-port migration, without revealing the held-out regression test.
            var patch = Path.Combine(scratch.FullName, "fixture.patch");
            GitChanges.Git("diff", "--no-ext-diff", $"--output={patch}", exercise.Reference, fix, "--", "DevTunnelSvc.Tests");
            GitChanges.Git("-C", root, "apply", patch);
        }
        SetGuidance(root, commit);
        var output = Directory.CreateDirectory(Path.Combine(Repository.Root, "artifacts", "benchmark"));
        var path = Path.Combine(output.FullName, $"{id}-{Guid.NewGuid():N}.zip");
        ZipFile.CreateFromDirectory(root, path);
        Console.WriteLine($"{path}\n\n{exercise.Prompt}");
        return 0;
    }

    // Freeze the evaluator's tests and build settings. Never overlay a candidate on top of the reference implementation.
    var judge = exercise.FixtureFix ?? exercise.Reference;
    var inputs = GitChanges.Git("ls-tree", "--name-only", "-z", judge).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    Extract(judge, [.. inputs.Where(item => item != "DevTunnelSvc")]);
    Extract(commit, "DevTunnelSvc");
    return Score(exercise, root);
}
finally { scratch.Delete(recursive: true); }

static void SetGuidance(string root, string revision)
{
    var source = GitChanges.Git("show", $"{revision}:AGENTS.md").ReplaceLineEndings("\n");
    const string heading = "## Coding conventions\n";
    var start = source.IndexOf(heading, StringComparison.Ordinal);
    if (start < 0) throw new InvalidDataException($"No coding conventions in {revision}.");
    var end = source.IndexOf("\n## ", start + heading.Length, StringComparison.Ordinal);
    var rules = source[start..(end < 0 ? source.Length : end)].TrimEnd();
    const string scope = """
        # Isolated exercise

        Work only in this snapshot with .NET 11 and synthetic fixtures. Do not publish, deploy, use live resources or seek the original solution.

        Only `DevTunnelSvc/` is scored against fixed external tests and top-level build files. Do not depend on changes elsewhere.
        Add your own tests for review. Preserve source compatibility for existing test-facing APIs, including internal members.
        In particular keep `Mapping.Create(bool, string, int, int)`, its port and tunnel properties, `MappingFile.Save` and
        the four-argument `AppElevation` constructor and `AttachAsync` where present. You can add overloads and helpers.
        """;
    File.WriteAllText(Path.Combine(root, "AGENTS.md"), scope.ReplaceLineEndings("\n") + "\n\n" +
        Regex.Replace(rules, @"\[([^\]]+)\]\([^)]+\)", "$1") + "\n");
}

static int Score(Exercise exercise, string root)
{
    var filter = string.Join('|', exercise.Tests.Select(test => $"FullyQualifiedName=DevTunnelSvc.Tests.{test}"));
    var results = Path.Combine(root, "results");
    var run = new ProcessStartInfo("dotnet", ["test", "DevTunnelSvc.slnx", "-c", "Release", "--filter", filter,
        "--results-directory", results, "--logger", "trx;LogFileName=score.trx", "--", "RunConfiguration.TreatNoTestsAsError=true"])
    { WorkingDirectory = root };
    var code = Process.Run(run).ExitCode;
    if (code != 0) return code;
    var tests = XElement.Load(Path.Combine(results, "score.trx")).Descendants().Where(e => e.Name.LocalName == "UnitTestResult").ToArray();
    if (tests.Length != exercise.Expected || tests.Any(t => (string?)t.Attribute("outcome") != "Passed"))
        throw new InvalidDataException($"Expected {exercise.Expected} passing results for {exercise.Id}, with no missing or skipped tests.");
    Console.WriteLine($"{exercise.Id}: {tests.Length}/{exercise.Expected} passed.");
    return 0;
}

internal sealed record Exercise(string Id, string Reference, string Prompt, int Expected, string[] Tests, string? FixtureFix = null);
