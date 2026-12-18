#!/usr/bin/env dotnet
#:property PublishAot=false
#:property CopilotSkipCliDownload=true
#:package Microsoft.Copilot.SDK
#:include Repository.cs
#:include GitChanges.cs
#:include FixtureFiles.cs
#:include MutationShards.cs
#:include MutationBalance.cs
#:include MutationTarget.cs
#:include MutationScore.cs
#:include MutationRepair.cs
#:include ImprovementGit.cs
#:include ImprovementModels.cs
#:include ImprovementAgent.cs
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Copilot.Rpc;

_ = new ModelProfiles(File.ReadAllText(Path.Combine(Repository.Root, ModelProfiles.FileName)));
_ = MutationShards.Load();

const string initialShards = """{"Counts":{"Core":4,"Relay":2},"Files":{}}""";
const string success = "\n{\"type\":\"result\",\"exitCode\":0}";
const string review = """
    {"type":"assistant.message","data":{"content":"Checking files","toolRequests":[{"name":"view"}]}}
    {"type":"assistant.message","data":{"content":"REVISE\nMissing regression test","toolRequests":[]}}
    {"type":"assistant.message","agentId":"nested","data":{"content":"APPROVED","toolRequests":[]}}
    """;
if (ImprovementAgent.ReadAnswer(review + success, autopilot: false) != "REVISE\nMissing regression test")
    throw new InvalidDataException("Only the foreground reviewer's final answer determines the verdict.");
Reject<InvalidDataException>(() => ImprovementAgent.ReadAnswer(review, autopilot: false));
const string premature = """{"type":"assistant.message","data":{"content":"APPROVED","toolRequests":[{"name":"view"}]}}""";
Reject<InvalidDataException>(() => ImprovementAgent.ReadAnswer(premature + success, autopilot: false));
const string continuation = """
    {"type":"assistant.message","data":{"content":"Fixed and tested\nREADY","toolRequests":[]}}
    {"type":"assistant.message","data":{"content":"","toolRequests":[{"name":"task_complete","arguments":{"summary":"Done."}}]}}
    """;
const string summaryOnly = """
    {"type":"assistant.message","data":{"content":"","toolRequests":[{"name":"task_complete","arguments":{"summary":"Nothing actionable\nNO_CHANGE"}}]}}
    """;
if (ImprovementAgent.ReadAnswer(continuation + success, autopilot: true) != "Fixed and tested\nREADY" ||
    ImprovementAgent.ReadAnswer(summaryOnly + success, autopilot: true) != "Nothing actionable\nNO_CHANGE")
    throw new InvalidDataException("Autopilot may finish in a separate turn or provide only a task completion summary.");
Reject<InvalidDataException>(() => ImprovementAgent.ReadAnswer(continuation.Replace("Done.", "BLOCKED") + success, autopilot: true));

var scratch = Directory.CreateTempSubdirectory("devtunnelsvc-improvement-");
try
{
    FixtureFiles.IsolateGit(scratch);
    CheckMutationRepair(scratch.CreateSubdirectory("mutation").FullName);
    foreach (var role in new[] { "AUTHOR", "COMMITTER" })
    {
        Environment.SetEnvironmentVariable($"GIT_{role}_NAME", "Local fixture");
        Environment.SetEnvironmentVariable($"GIT_{role}_EMAIL", "fixture@example.invalid");
    }

    string PathIn(string name) => Path.Combine(scratch.FullName, name);
    var remote = PathIn("remote");
    GitChanges.Git("init", "--bare", "--initial-branch=main", remote);
    string Remote(params string[] args) => GitChanges.Git(["--git-dir", remote, .. args]).Trim();
    var writer = new ImprovementGit(scratch.CreateSubdirectory("maintainer").FullName);
    writer.Git("init", "--initial-branch=main");
    writer.Git("config", "core.autocrlf", "false");
    writer.Git("remote", "add", "origin", remote);
    string Advance(string name, string text)
    {
        File.WriteAllText(Path.Combine(writer.Root, name), text);
        writer.Git("add", name);
        writer.Git("commit", "-m", "Concurrent change");
        writer.Git("push", "origin", "main");
        return writer.Head;
    }

    var original = Advance("README.md", "Original\n");
    GitChanges.Git("clone", "--no-hardlinks", remote, PathIn("controller"));
    var controller = new ImprovementGit(PathIn("controller"));
    controller.Git("config", "core.autocrlf", "false");
    var bundle = PathIn("candidate.bundle");
    var draft = writer.Worktree(PathIn("draft"), original);
    File.WriteAllText(Path.Combine(draft.Root, "README.md"), "Proposed\n");
    draft.Commit(original, "Maintenance");
    var first = draft.Save(original, bundle);
    Reject<InvalidDataException>(() => controller.Load(bundle, original, original));
    controller.Load(bundle, original, first);

    if (controller.MainAdvanced(original)) throw new InvalidDataException("Unexpected change before the race.");
    var next = Advance("ARCHITECTURE.md", "Independent work\n");
    if (controller.Push(original, first) || Remote("rev-parse", "HEAD") != next || !controller.MainAdvanced(original))
        throw new InvalidDataException("A push race must leave concurrent work intact and require a retry.");

    var retry = controller.Worktree(PathIn("retry"), first);
    retry.Rebase(next, _ => throw new InvalidOperationException("A clean rebase must not need Copilot."));
    var rebased = retry.Save(next, PathIn("rebased.bundle"));
    Reject<InvalidDataException>(() => controller.Push(original, rebased));
    var latest = Advance("README.md", "Concurrent work\n");
    if (controller.Push(next, rebased)) throw new InvalidDataException("Second push race was ignored.");

    var blocked = controller.Worktree(PathIn("blocked"), rebased);
    Reject<InvalidOperationException>(() => blocked.Rebase(latest, _ => false));
    var markers = controller.Worktree(PathIn("unresolved"), rebased);
    Reject<InvalidOperationException>(() => markers.Rebase(latest, _ => true));
    if (Remote("rev-parse", "HEAD") != latest) throw new InvalidDataException("An ambiguous resolution changed main.");
    var resolved = controller.Worktree(PathIn("resolved"), rebased);
    const string combined = "Concurrent work and proposal\n";
    resolved.Rebase(latest, files =>
    {
        if (!files.SequenceEqual(["README.md"])) throw new InvalidDataException("Unexpected conflict scope.");
        File.WriteAllText(Path.Combine(resolved.Root, files.Single()), combined);
        return true;
    });
    var final = resolved.Save(latest, PathIn("resolved.bundle"));
    controller.Git("tag", "-a", "v0.0.0", "-m", "Never publish this", final);
    controller.Git("config", "push.followTags", "true");
    controller.Git("remote", "set-url", "--push", "origin", PathIn("unavailable"));
    Reject<InvalidOperationException>(() => controller.Push(latest, final));
    controller.Git("remote", "set-url", "--push", "origin", remote);
    if (!controller.Push(latest, final) || Remote("rev-parse", "HEAD") != final || Remote("tag").Length != 0 ||
        Remote("show", "HEAD:README.md") != combined.Trim() || Remote("rev-parse", "HEAD^") != latest)
        throw new InvalidDataException("Publish only the resolved commit, with both changes and no tags.");

    var forbidden = controller.Worktree(PathIn("forbidden"), final);
    File.WriteAllText(Path.Combine(forbidden.Root, "AGENTS.md"), "Change the rules\n");
    Reject<InvalidDataException>(() => forbidden.Commit(final, "Unauthorized"));

    var exception = controller.Worktree(PathIn("exception"), final);
    Directory.CreateDirectory(Path.Combine(exception.Root, "DevTunnelSvc.Tests"));
    File.WriteAllText(Path.Combine(exception.Root, "DevTunnelSvc.Tests", "Example.cs"), "[Ignore]\n");
    Reject<InvalidDataException>(() => exception.Commit(final, "Skip\n\nQuality-Exception: DevTunnelSvc.Tests/Example.cs:1 skip"));
    var binary = controller.Worktree(PathIn("binary"), final);
    File.WriteAllBytes(Path.Combine(binary.Root, "README.md"), [0, 1, 2]);
    Reject<InvalidDataException>(() => binary.Commit(final, "Not reviewable as text"));

    CheckModels(controller.Worktree(PathIn("models"), final), scratch.FullName);
}
finally { FixtureFiles.DeleteGitFixture(scratch); }

static void CheckMutationRepair(string directory)
{
    const string jobs = """
        [{"jobs":[{"conclusion":"success"},{"conclusion":"skipped"}]},
         {"jobs":[{"conclusion":"failure","steps":[
            {"name":"Check the combined mutation score","conclusion":"failure"},
            {"name":"Upload mutation reports","conclusion":"success"}]},
            {"conclusion":null}]}]
        """;
    MutationRepair.RequireIsolatedFailure(JsonElement.Parse(jobs));
    foreach (var unrelated in new[] { jobs.Replace("combined mutation score", "installer"), jobs.Replace("skipped", "failure"),
        jobs.Replace("success", "cancelled"), jobs.Replace("failure", "success") })
        Reject<InvalidDataException>(() => MutationRepair.RequireIsolatedFailure(JsonElement.Parse(unrelated)));

    File.WriteAllText(Path.Combine(directory, "changed-lines.json"), """{"base":"main","head":"rejected","findings":[]}""");
    var report = Path.Combine(directory, MutationScore.FileName);
    var score = new MutationScore("Linux", [], []);
    score.Add("Missed.cs", JsonElement.Parse("""{"mutants":[{"status":"Timeout"}]}"""));
    File.WriteAllText(report, JsonSerializer.Serialize(score));
    var feedback = MutationRepair.Findings(directory, "main", "rejected");
    if (!feedback.Contains("Missed.cs", StringComparison.Ordinal))
        throw new InvalidDataException("A per-file failure needs actionable evidence even without changed-line survivors.");
    Reject<InvalidDataException>(() => MutationRepair.Findings(directory, "main", "different"));
    Reject<InvalidDataException>(() => MutationRepair.Findings(directory, "older", "rejected"));
    score.Failures.Clear();
    File.WriteAllText(report, JsonSerializer.Serialize(score));
    Reject<InvalidDataException>(() => MutationRepair.Findings(directory, "main", "rejected"));
}

static void CheckModels(ImprovementGit tree, string scratch)
{
    const string initial = """
        {
          "implement": {"model":"gpt-6.9-astra","reasoningEffort":"max","longContext":true},
          "review": {"model":"claude-opus-5.5","reasoningEffort":"max","longContext":true},
          "report": {"model":"gpt-4-report","reasoningEffort":"high","longContext":false},
          "resolve": {"model":"gpt-5-merge","reasoningEffort":"max","longContext":true}
        }
        """;
    Directory.CreateDirectory(Path.Combine(tree.Root, "eng"));
    var path = Path.Combine(tree.Root, ModelProfiles.FileName);
    File.WriteAllText(path, initial);
    File.WriteAllText(Path.Combine(tree.Root, MutationShards.FileName), initialShards + "\n");
    File.WriteAllText(Path.Combine(tree.Root, ".gitignore"), "/artifacts/\n");
    tree.Git("add", "-A");
    tree.Git("commit", "-m", "Configure roles");
    var parent = tree.Head;
    var baseline = tree.Profiles(parent);
    Reject<InvalidDataException>(() => _ = new ModelProfiles(initial.Replace("claude-opus-5.5", "gpt-6.9-astra")));
    Reject<InvalidDataException>(() => _ = new ModelProfiles(initial.Replace("\"resolve\"", "\"extra\"")));
    Reject<JsonException>(() => _ = new ModelProfiles(initial.Replace("\"report\":", "\"report\":null,\"report\":")));

    var catalog = new ModelCatalog([
        Listing("gpt-4-report"), Listing("gpt-5-merge"), Listing("gpt-6.9-astra"), Listing("gpt-6.10-astra", "Azure OpenAI"),
        Listing("gpt-7-astra", enabled: false), Listing("gpt-8-astra", max: false), Listing("gpt-9-astra", longContext: false),
        Listing("gpt-10-astra", "Anthropic"), Listing("gpt-8-other"), Listing("gpt-11-other"), Listing("claude-opus-5.5", "Anthropic"),
        new Model
        {
            Id = "claude-opus-6", Name = "New Opus", Vendor = "Anthropic", SupportedReasoningEfforts = ["max"],
            Billing = new() { TokenPrices = new() { LongContext = new() } }
        }
    ]);
    var summary = Path.Combine(scratch, "summary");
    ImprovementAgent Agent(Func<ProcessStartInfo, string> run) => new(tree, summary, baseline, catalog, run);
    var report = Agent(start => Reply(start, "gpt-4-report", "NO_CHANGE", readOnly: true, effort: "high", context: "default"));
    if (report.Audit(reportOnly: true, revision: false, []) || tree.Git("status", "--porcelain").Length != 0)
        throw new InvalidDataException("Report mode must not apply model upgrades.");
    var implement = Agent(start => Reply(start, "gpt-6.9-astra", "NO_CHANGE", readOnly: false));
    if (!implement.Audit(reportOnly: false, revision: false, []) || !tree.Commit(parent, "Models only"))
        throw new InvalidDataException("A model-only upgrade must reach review even without product changes.");
    var candidate = tree.Profiles(tree.Head);
    if (candidate[Role.Implement].Model != "gpt-6.10-astra" || candidate[Role.Review].Model != "claude-opus-6" ||
        candidate[Role.Report] != baseline[Role.Report] || candidate.Upgrade(catalog, null) != File.ReadAllText(path))
        throw new InvalidDataException("Choose the newest eligible release numerically within each family, without churn.");
    var reviewer = Agent(start => Reply(start, "claude-opus-5.5", "APPROVED", readOnly: true));
    var resolver = Agent(start => Reply(start, "gpt-5-merge", "RESOLVED", readOnly: false));
    if (!reviewer.Review(Path.Combine(scratch, "feedback"), []) || !resolver.Resolve(["README.md"]))
        throw new InvalidDataException("A candidate must not select its own agents.");

    CheckDuplicateReview(tree.Worktree(Path.Combine(scratch, "duplicates"), parent), catalog, scratch);
    CheckBalance(tree.Worktree(Path.Combine(scratch, "balance"), tree.Head), catalog, scratch);
    CheckNominations(tree, scratch, catalog);
    Reject<InvalidDataException>(() => candidate.VerifyUpgrade(baseline));
    Reject<InvalidDataException>(() => baseline.VerifyUpgrade(new ModelProfiles(initial.Replace("\"max\"", "\"low\""))));
    var reviewed = tree.Head;
    File.Delete(path);
    Reject<InvalidDataException>(() => tree.Commit(reviewed, "Remove model policy"));
}

static void CheckDuplicateReview(ImprovementGit tree, ModelCatalog catalog, string scratch)
{
    foreach (var file in new[] { "Directory.Build.props", "Directory.Packages.props", Repository.BaselineFile, "eng/Repository.cs", "eng/duplication.cs" })
        File.Copy(Path.Combine(Repository.Root, file), Path.Combine(tree.Root, file));
    tree.Git("add", "-A");
    tree.Git("commit", "-m", "Install the duplication gate");
    var tests = Directory.CreateDirectory(Path.Combine(tree.Root, "DevTunnelSvc.Tests"));
    var source = Path.Combine(tests.FullName, "Status.cs");
    const string assertions = """
        Assert.Contains(mapping.OpenMapping().Name, await pipe.SendAsync(new("status")));
        Assert.IsFalse(backend.Sessions.Single().Disposed);
        """;
    File.WriteAllText(source, assertions + "\n" + assertions);
    tree.Commit(tree.Head, "Repeat assertions");

    var feedback = Path.Combine(scratch, "duplicate-feedback");
    var reviews = 0;
    var reviewer = new ImprovementAgent(tree, Path.Combine(scratch, "duplicate-summary"), tree.Profiles("HEAD"), catalog, start =>
    {
        reviews++;
        return Reply(start, "claude-opus-5.5", "APPROVED", readOnly: true);
    });
    if (reviewer.Review(feedback, []) || reviews != 0)
        throw new InvalidDataException("Send duplicates back for revision before spending a model review.");
    var findings = File.ReadAllText(feedback);
    var report = Repository.ReportPath("duplication", tree.Root);
    var clones = File.ReadAllText(report);
    if (!findings.StartsWith("REVISE\n", StringComparison.Ordinal) || !findings.Contains(clones, StringComparison.Ordinal))
        throw new InvalidDataException("The revision needs the complete report with both copy locations.");

    File.WriteAllText(source, assertions);
    tree.Commit(tree.Head, "Share the assertions");
    if (!reviewer.Review(feedback, []) || reviews != 1)
        throw new InvalidDataException("A clean revision still requires independent review.");

    File.WriteAllText(report, clones);
    File.WriteAllText(Path.Combine(tree.Root, "eng", "duplication.cs"), "return 1;\n");
    Reject<InvalidDataException>(() => reviewer.Review(feedback, []));
}

static void CheckNominations(ImprovementGit tree, string scratch, ModelCatalog catalog)
{
    const string choice = """{"implement":{"model":"gpt-11-other","evidence":"Catalog designates a stronger successor."}}""";
    var parent = tree.Head;
    var baseline = tree.Profiles(parent);
    foreach (var invalid in new[] { "claude-opus-6", "gpt-7-astra", "gpt-12-unknown", "gpt-6.9-astra", "gpt-8-other" })
        Reject<InvalidDataException>(() => baseline.Upgrade(catalog, choice.Replace("gpt-11-other", invalid)));
    Reject<InvalidDataException>(() => baseline.Upgrade(catalog, choice.Replace("Catalog designates a stronger successor.", "")));

    var summary = Path.Combine(scratch, "nominations");
    var proposer = new ImprovementAgent(tree, summary, baseline, catalog, Submit(tree, ModelProfiles.Choices, choice));
    if (!proposer.Audit(reportOnly: false, revision: false, []) || !tree.Commit(parent, "Family switch"))
        throw new InvalidDataException("Missing model nomination.");
    var cross = tree.Profiles(tree.Head);
    if (cross[Role.Implement].Model != "gpt-11-other" || cross[Role.Review] != baseline[Role.Review])
        throw new InvalidDataException("A justified family choice applies only to its nominated role.");

    var retry = tree.Worktree(Path.Combine(scratch, "withdraw"), parent);
    retry.Git("cherry-pick", "--no-commit", tree.Head);
    var revision = new ImprovementAgent(retry, summary, baseline, catalog,
        start => Reply(start, "gpt-6.10-astra", "NO_CHANGE", readOnly: false));
    if (!revision.Audit(reportOnly: false, revision: true, []) || retry.Commit(parent, "Withdraw"))
        throw new InvalidDataException("Dropping a disputed nomination must restore the existing family without an empty commit.");
}

static Func<ProcessStartInfo, string> Submit(ImprovementGit tree, string file, string choice) => start =>
{
    if (!start.ArgumentList.Contains($"--allow-tool=write({file})"))
        throw new InvalidDataException($"The implementer needs permission to submit {file}.");
    File.WriteAllText(Path.Combine(tree.Root, file), choice);
    return Reply(start, "gpt-6.10-astra", "READY", readOnly: false);
};

static MutationBalance CheckTimings()
{
    static JsonElement Timings(int first, int second, string conclusion = "success")
    {
        var start = DateTimeOffset.UnixEpoch;
        return JsonSerializer.SerializeToElement(new[] { first, second }.Select((duration, index) => new
        {
            name = $"Mutation (Relay-{index + 1})", conclusion,
            steps = new[] { new { name = "Run mutation tests", conclusion, started_at = start, completed_at = start.AddSeconds(duration) } }
        }));
    }

    var slow = Timings(960, 360);
    var noisy = Timings(3600, 360);
    var failed = Timings(900, 480, "failure");
    var missing = Timings(900, 0);
    var recent = MutationBalance.Measure("Relay", 2, [(8, failed), (7, missing), (6, slow), (5, slow), (4, noisy)]);
    bool NeedsWork(JsonElement pair) => MutationBalance.Measure("Relay", 2, [(3, pair), (2, pair), (1, noisy)]).NeedsReport;
    if (!recent.NeedsReport || !recent.Runs.SequenceEqual([6L, 5L, 4L]) ||
        MutationBalance.Measure("Relay", 2, [(4, failed), (3, slow), (2, slow)]).NeedsReport ||
        !NeedsWork(Timings(900, 895)) || NeedsWork(Timings(899, 300)) ||
        NeedsWork(Timings(600, 300)) || !NeedsWork(Timings(599, 300)))
        throw new InvalidDataException("Use the slowest median of complete runs, not relative skew or a single slow runner.");
    return recent;
}

static void CheckBalance(ImprovementGit tree, ModelCatalog catalog, string scratch)
{
    var recent = CheckTimings();
    const string file = "DevTunnelSvc/Relay/Browser/Move.cs";
    const string stay = "DevTunnelSvc/Relay/Browser/Stay.cs";
    const string other = "DevTunnelSvc/Relay/Other.cs";
    HashSet<string> tracked = [file, stay, other];
    const string choice = """{"Relay":2}""";
    Reject<InvalidDataException>(() => MutationBalance.Rebalance(initialShards, choice, [recent], tracked));
    var data = JsonElement.Parse("""{"mutants":[{"status":"Killed","coveredBy":["a","b"]},{"status":"Timeout"},{"status":"Ignored"}]}""");
    recent.AddReport(6, 1, [(file, data)]);
    recent.AddReport(6, 2, [(other, data)]);
    if (recent.Proposal != null) throw new InvalidDataException("An indivisible slow file cannot justify an empty shard.");
    recent.AddReport(6, 1, [(stay, data)]);
    if (recent.Files[file] != new MutationBalance.Workload(1, 2, 1, 2))
        throw new InvalidDataException("Only tested mutants and their covering tests should contribute to file costs.");
    Reject<InvalidDataException>(() => MutationBalance.Rebalance(initialShards, """{"Relay":3}""", [recent], tracked));
    Reject<InvalidDataException>(() => MutationBalance.Rebalance(initialShards, """{"Core":4}""", [recent], tracked));
    if (MutationBalance.Rebalance(initialShards, choice, [recent], new HashSet<string> { stay, other }) != initialShards)
        throw new InvalidDataException("Defer a plan if the product edit removes measured work.");
    Reject<InvalidDataException>(() => _ = new MutationShards(initialShards.Replace("{}", """{"DevTunnelSvc/Relay/Other.cs":3}""")));
    Directory.CreateDirectory(Path.Combine(tree.Root, "DevTunnelSvc", "Relay", "Browser"));
    foreach (var source in tracked)
        File.WriteAllText(Path.Combine(tree.Root, source), "class Fixture {}\n");
    File.WriteAllText(Path.Combine(tree.Root, MutationShards.FileName),
        initialShards.Replace("{}", """{"DevTunnelSvc/Relay/Browser/Retired.cs":2}"""));
    tree.Git("add", "-A");
    tree.Git("commit", "-m", "Set up tracked sources");
    var parent = tree.Head;
    CheckResizing(tree, scratch, recent);
    var profiles = tree.Profiles(parent);
    var agent = new ImprovementAgent(tree, Path.Combine(scratch, "timings"), profiles, catalog, Submit(tree, MutationBalance.Choices, choice));
    if (!agent.Audit(reportOnly: false, revision: false, [recent]) || !tree.Commit(parent, "Rebalance"))
        throw new InvalidDataException("A shard-only proposal must be reviewable.");
    var candidate = tree.Head;
    var settings = tree.Git("show", $"HEAD:{MutationShards.FileName}");
    var layout = new MutationShards(settings);
    if (layout.Count("Relay") != 2 || layout.Owner(file) != 2 || layout.Owner(stay) != 1 ||
        !layout.Overrides.SequenceEqual([file]) || tree.SameMutationLayout(parent, candidate))
        throw new InvalidDataException("Prefer a measured move over growth and invalidate the old timings.");
    tree.VerifyShards(parent, candidate, MutationBalance.Load(agent.Evidence));
    Reject<InvalidDataException>(() => tree.VerifyShards(parent, candidate, []));
    CheckSourceRename(tree.Worktree(Path.Combine(scratch, "source-rename"), candidate), catalog, file, scratch);
    CheckChangedLayout(tree, Path.Combine(scratch, "repartition"), parent, agent.Evidence, rename: false);
    CheckChangedLayout(tree, Path.Combine(scratch, "rename"), parent, agent.Evidence, rename: true);
    File.WriteAllText(Path.Combine(tree.Root, MutationShards.FileName), settings.Replace("Move.cs", "Untracked.cs"));
    Reject<InvalidDataException>(() => tree.Commit(candidate, "Untracked shard assignment"));
}

static void CheckSourceRename(ImprovementGit draft, ModelCatalog catalog, string source, string scratch)
{
    var parent = draft.Head;
    var edit = new ImprovementAgent(draft, Path.Combine(scratch, "rename-summary"), draft.Profiles(parent), catalog, start =>
    {
        var path = Path.Combine(draft.Root, source);
        File.Move(path, Path.ChangeExtension(path, "Renamed.cs"));
        return Reply(start, "gpt-6.10-astra", "READY", readOnly: false);
    });
    if (!edit.Audit(reportOnly: false, revision: false, []) || !draft.Commit(parent, "Rename a source") ||
        draft.Git("show", $"HEAD:{MutationShards.FileName}").Contains(source, StringComparison.Ordinal))
        throw new InvalidDataException("The controller must retire deleted source overrides even without a timing plan.");
    draft.VerifyShards(parent, draft.Head, []);
}

static void CheckResizing(ImprovementGit tree, string scratch, MutationBalance recent)
{
    MutationBalance WithTimings(int first, int second) => recent with { MedianSeconds = new() { [1] = first, [2] = second } };
    if (WithTimings(590, 550).Proposal != null || WithTimings(450, 450).Proposal != null)
        throw new InvalidDataException("Do not consolidate if the smaller matrix would reach the 15-minute budget.");
    var incomplete = WithTimings(960, 850) with { Files = recent.Files.Where(pair => pair.Value.Part == 1).ToDictionary() };
    if (incomplete.Proposal != null) throw new InvalidDataException("Resizing needs measured work from every shard.");
    var swap = WithTimings(960, 720) with { Files = new(recent.Files) { ["DevTunnelSvc/Relay/Extra.cs"] = new(2, 2, 1, 2) } };
    if (swap.Proposal is not { Count: 2, EstimatedPeakSeconds: 840 })
        throw new InvalidDataException("Try swapping files before growing when a single transfer cannot fit.");

    var parent = tree.Head;
    var tracked = recent.Files.Keys.ToHashSet(StringComparer.Ordinal);
    foreach (var (evidence, count) in new[] { (WithTimings(960, 850), 3), (WithTimings(420, 360), 1) })
    {
        var draft = tree.Worktree(Path.Combine(scratch, $"resize-{count}"), parent);
        var settings = MutationBalance.Rebalance(initialShards, $$"""{"Relay":{{count}}}""", [evidence], tracked);
        var layout = new MutationShards(settings);
        if (layout.Count("Relay") != count || evidence.Files.Keys.Select(layout.Owner).Distinct().Count() != count ||
            layout.Count("Core") != 4)
            throw new InvalidDataException("Resize only the requested component, leaving measured work in every part.");
        File.WriteAllText(Path.Combine(draft.Root, MutationShards.FileName), settings);
        if (!draft.Commit(parent, "Resize") || draft.SameMutationLayout(parent, draft.Head))
            throw new InvalidDataException("A resize requires fresh evidence.");
        draft.VerifyShards(parent, draft.Head, [evidence]);
        Reject<InvalidDataException>(() => draft.VerifyShards(parent, draft.Head, [recent]));
        if (count == 1)
        {
            var hot = recent with
            {
                MedianSeconds = new() { [1] = 960 },
                Files = recent.Files.ToDictionary(pair => pair.Key, pair => pair.Value with { Part = 1 })
            };
            var split = new MutationShards(MutationBalance.Rebalance(settings, """{"Relay":2}""", [hot], tracked));
            if (hot.Files.Keys.Select(split.Owner).Distinct().Count() != 2)
                throw new InvalidDataException("A consolidated component must still be able to split again.");
        }
    }
}

static void CheckChangedLayout(ImprovementGit tree, string scratch, string parent, string checkpoint, bool rename)
{
    var main = tree.Worktree(Path.Combine(scratch, "new-layout"), parent);
    var moves = tree.Git("show", $"HEAD:{MutationShards.FileName}");
    if (rename)
        main.Git("mv", "DevTunnelSvc/Relay/Browser/Move.cs", "DevTunnelSvc/Relay/Browser/Renamed.cs");
    else
        File.WriteAllText(Path.Combine(main.Root, MutationShards.FileName), moves.Replace("Move.cs", "Stay.cs"));
    main.Commit(parent, "Concurrent layout change");
    var concurrent = main.Git("show", $"HEAD:{MutationShards.FileName}");
    if (main.PrepareRetry(Path.Combine(scratch, "stale-only"), tree.Head, checkpoint, revise: false).Draft != null)
        throw new InvalidDataException("A stale move on its own must not create an empty proposal.");

    var mixed = tree.Worktree(Path.Combine(scratch, "mixed"), parent);
    File.WriteAllText(Path.Combine(mixed.Root, MutationShards.FileName), moves);
    File.WriteAllText(Path.Combine(mixed.Root, "README.md"), "Preserve this improvement\n");
    mixed.Commit(parent, "Mixed candidate");
    foreach (var revise in new[] { false, true })
    {
        var (draft, balances, dropped) = main.PrepareRetry(Path.Combine(scratch, $"retry-{revise}"), mixed.Head, checkpoint, revise);
        if (!dropped || balances.Length != 0 || draft == null || !draft.Commit(parent, "Still useful"))
            throw new InvalidDataException("Withdraw only stale moves before revising or rebasing the rest.");
        draft.Rebase(main.Head, _ => throw new InvalidOperationException("A stale move must not cause a conflict."));
        draft.Save(main.Head, Path.Combine(scratch, $"replayed-{revise}.bundle"));
        if (draft.Git("show", $"HEAD:{MutationShards.FileName}") != concurrent ||
            draft.Git("show", "HEAD:README.md") != "Preserve this improvement\n")
            throw new InvalidDataException("A stale move lost the concurrent layout or unrelated proposal.");
    }
}

static Model Listing(string id, string vendor = "OpenAI", bool enabled = true, bool max = true, bool longContext = true) => new()
{
    Id = id, Name = id, Vendor = vendor,
    Policy = new() { State = enabled ? ModelPolicyState.Enabled : ModelPolicyState.Disabled },
    SupportedReasoningEfforts = max ? ["high", "max"] : ["high"],
    SupportedContextTiers = longContext ? ["long_context"] : ["default"]
};

static string Reply(ProcessStartInfo start, string model, string text, bool readOnly, string effort = "max", string context = "long_context")
{
    var args = start.ArgumentList;
    string Option(string key) => args[args.IndexOf(key) + 1];
    var permissions = args.Where(arg => arg.StartsWith("--allow-tool=shell(dotnet eng/", StringComparison.Ordinal));
    string[] drivers = args.Contains("--autopilot")
        ? ["--allow-tool=shell(dotnet eng/duplication.cs)", "--allow-tool=shell(dotnet eng/mutation-scope.cs)"] : [];
    if (!permissions.SequenceEqual(drivers))
        throw new InvalidDataException("Only the implementer may run the duplication and scoped mutation drivers.");
    if (Option("--model") != model || Option("--reasoning-effort") != effort || Option("--context") != context ||
        args.Contains("--deny-tool=write") != readOnly || args.Contains("--deny-tool=shell") != readOnly)
        throw new InvalidDataException("Wrong role profile or tool permissions.");
    return JsonSerializer.Serialize(new { type = "assistant.message", data = new { content = text } }) + success;
}

static void Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidDataException($"Expected {typeof(T).Name}.");
}
