#!/usr/bin/env dotnet
#:property PublishAot=false
#:property CopilotSkipCliDownload=true
#:package Microsoft.Copilot.SDK
#:include Repository.cs
#:include GitChanges.cs
#:include MutationShards.cs
#:include MutationTarget.cs
#:include MutationBalance.cs
#:include MutationScore.cs
#:include MutationRepair.cs
#:include ImprovementGit.cs
#:include ImprovementModels.cs
#:include ImprovementAgent.cs
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

const string api = "repos/{owner}/{repo}";
var main = new ImprovementGit(Repository.Root);
var parent = Required("GITHUB_SHA");
if (Required("GITHUB_REF") != "refs/heads/main" || main.Head != parent)
    throw new InvalidOperationException("Self-improvement requires the triggering main revision.");
var temp = Required("RUNNER_TEMP");
var tree = Path.Combine(temp, "improvement");
var summary = Required("GITHUB_STEP_SUMMARY");
// A proposal cannot select its own reviewer, revision writer or conflict resolver.
var profiles = main.Profiles(parent);

if (args is ["propose"])
{
    var models = await ModelCatalog.DiscoverAsync(Required("GITHUB_TOKEN"), temp);
    var proposal = Required("GITHUB_EVENT_NAME") == "repository_dispatch" ? Resume(models) : Audit(models);
    if (proposal is not null && proposal.Head != parent)
        Output("candidate", proposal.Save(parent, Path.Combine(temp, "candidate.bundle")));
    else File.AppendAllText(summary, "No changes to publish.\n");
    return;
}

var candidate = Required("CANDIDATE_SHA");
main.Load(Path.Combine(temp, "proposal", "candidate.bundle"), parent, candidate);
switch (args)
{
    case ["checkout"]:
        main.Git("checkout", "--detach", candidate);
        if (main.Head != candidate || main.Git("status", "--porcelain").Length != 0)
            throw new InvalidDataException("Validation needs a clean checkout of the proposed commit.");
        break;
    case ["review"]:
        var reviewer = new ImprovementAgent(main.Worktree(tree, candidate), summary, profiles,
            await ModelCatalog.DiscoverAsync(Required("GITHUB_TOKEN"), temp), Copilot);
        var approved = reviewer.Review(Path.Combine(temp, "findings.txt"), MutationBalance.Load(Path.Combine(temp, "proposal")));
        // Don't spend the full mutation run on a commit that is already stale after the audit.
        if (!approved) Output("decision", "revise");
        else Output("decision", Gh("api", $"{api}/git/ref/heads/main", "--jq", ".object.sha").Trim() == parent ? "approved" : "rebase");
        break;
    case ["publish"]:
        Publish();
        break;
    case ["repair"]:
        if (Required("DECISION") != "approved" || Required("CHECKS_RESULT") != "failure")
            throw new InvalidOperationException("Only a reviewed candidate rejected by CI can need mutation repair.");
        MutationFindings(Required("GITHUB_RUN_ID"), parent, candidate, Path.Combine(temp, "rejection"));
        QueueRetry(revise: true);
        break;
    default:
        throw new ArgumentException("Expected propose, review, checkout, publish or repair.");
}

ImprovementGit? Audit(ModelCatalog models)
{
    var draft = main.Worktree(tree, parent);
    var agent = new ImprovementAgent(draft, summary, profiles, models, Copilot);
    File.WriteAllText(Path.Combine(agent.Evidence, "tracked.txt"), draft.Git("ls-files"));
    var balances = CollectEvidence(agent.Evidence);
    var reportOnly = bool.Parse(Required("REVIEW_ONLY"));
    if (!agent.Audit(reportOnly, revision: false, balances)) return null;
    MutationBalance.Save(temp, balances);
    return Commit(draft, parent, allowWithdrawal: false);
}

ImprovementGit? Commit(ImprovementGit draft, string start, bool allowWithdrawal)
{
    var message = $"Apply reviewed maintenance from run {Required("GITHUB_RUN_ID")}\n\n" +
        "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>";
    if (draft.Commit(start, message)) return draft;
    if (allowWithdrawal) return null;
    throw new InvalidDataException("Copilot reported changes without producing a patch.");
}

ImprovementGit? Resume(ModelCatalog models)
{
    using var trigger = JsonDocument.Parse(File.ReadAllBytes(Required("GITHUB_EVENT_PATH")));
    var payload = trigger.RootElement.GetProperty("client_payload");
    var run = payload.GetProperty("run").GetInt64().ToString(CultureInfo.InvariantCulture);
    var sha = payload.GetProperty("candidate").GetString()!;
    var revise = payload.GetProperty("revise").GetBoolean();
    using var response = JsonDocument.Parse(Gh("api", $"{api}/actions/runs/{run}"));
    var source = response.RootElement;
    var conclusion = source.GetProperty("conclusion").GetString();
    var repair = revise && conclusion == "failure";
    if (source.GetProperty("path").GetString() != ".github/workflows/self-improvement.yml" ||
        source.GetProperty("head_repository").GetProperty("full_name").GetString() != Required("GITHUB_REPOSITORY") ||
        source.GetProperty("head_branch").GetString() != "main" || (conclusion != "success" && !repair) ||
        source.GetProperty("event").GetString() is not ("schedule" or "workflow_dispatch" or "repository_dispatch") ||
        sha.Length != 40 || !sha.All(char.IsAsciiHexDigit))
        throw new InvalidDataException("Expected a completed main self-improvement checkpoint.");

    var previous = source.GetProperty("head_sha").GetString()!;
    var checkpoint = Path.Combine(temp, "checkpoint");
    Gh("run", "download", run, "-n", "candidate-" + sha, "-D", checkpoint);
    main.Load(Path.Combine(checkpoint, "candidate.bundle"), previous, sha);
    if (main.Contains(parent, sha)) return null;
    var (draft, balances, droppedMoves) = main.PrepareRetry(tree, sha, checkpoint, revise);
    if (droppedMoves) File.AppendAllText(summary, "The mutation layout changed on main. Dropped the stale shard plans.\n");
    if (draft == null) return null;
    var agent = new ImprovementAgent(draft, summary, profiles, models, Copilot);
    if (revise)
    {
        if (repair)
        {
            // A dispatch is not proof of a repairable failure. Recheck the run and both ends of the rejected diff.
            var findings = MutationFindings(run, previous, sha, Path.Combine(agent.Evidence, "mutation"));
            File.WriteAllText(Path.Combine(agent.Evidence, "findings.txt"), findings);
        }
        else Gh("run", "download", run, "-n", "feedback-" + sha, "-D", agent.Evidence);
        if (!agent.Audit(reportOnly: false, revision: true, balances))
            throw new InvalidDataException("Revision findings were not addressed.");
    }
    if (revise || droppedMoves)
    {
        var files = main.Git("diff", "--no-renames", "--name-only", "-z", previous, sha).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (Commit(draft, previous, allowWithdrawal: files.All(ImprovementGit.IsSetting)) == null) return null;
        if (draft.Git("diff", "--name-only", sha, "HEAD").Length == 0)
            throw new InvalidDataException("The revision is identical to the rejected proposal.");
    }
    File.AppendAllText(summary, $"Continuing run {run}, candidate `{sha}` on `{parent}`.\n");
    draft.Rebase(parent, agent.Resolve);
    MutationBalance.Save(temp, balances);
    return draft;
}

static string MutationFindings(string run, string previous, string sha, string directory)
{
    var jobs = Gh("api", $"{api}/actions/runs/{run}/jobs?per_page=100", "--paginate", "--slurp");
    MutationRepair.RequireIsolatedFailure(JsonElement.Parse(jobs));
    Gh("run", "download", run, "-n", "mutation", "-D", directory);
    return MutationRepair.Findings(directory, previous, sha);
}

void Publish()
{
    var decision = Required("DECISION");
    if (decision is not ("approved" or "revise" or "rebase"))
        throw new InvalidOperationException("Independent review is required.");
    if (decision == "approved" && Required("CHECKS_RESULT") != "success")
        throw new InvalidOperationException("Publication requires successful full candidate CI.");
    var moved = main.MainAdvanced(parent);
    if (decision == "rebase" && !moved) throw new InvalidDataException("Main no longer matches the observed advance.");
    if (decision == "approved" && !moved && main.Push(parent, candidate))
    {
        File.AppendAllText(summary, $"Published `{candidate}` to main without tags.\n");
        // A GITHUB_TOKEN push does not fire push workflows. Explicitly start normal main CI.
        Gh("api", "--method", "POST", $"{api}/dispatches", "-f", "event_type=self-improvement-published");
        return;
    }

    QueueRetry(revise: decision == "revise");
}

// One attempt per run gives every new SHA its own full review and CI time budget.
void QueueRetry(bool revise)
{
    Gh("api", "--method", "POST", $"{api}/dispatches", "-f", "event_type=self-improvement-retry",
        "-F", $"client_payload[run]={Required("GITHUB_RUN_ID")}", "-f", $"client_payload[candidate]={candidate}",
        "-F", $"client_payload[revise]={(revise ? "true" : "false")}");
    File.AppendAllText(summary, $"Queued a {(revise ? "revision" : "rebase")} of `{candidate}`. Nothing was pushed.\n");
}

MutationBalance[] CollectEvidence(string directory)
{
    var runs = Gh("run", "list", "--workflow", "ci.yml", "--branch", "main", "--status", "completed", "--limit", "20",
        "--json", "databaseId,headSha,conclusion,createdAt,event,url", "--jq", """map(select(.event == "push" or .event == "repository_dispatch"))""");
    File.WriteAllText(Path.Combine(directory, "runs.json"), runs);
    using var history = JsonDocument.Parse(runs);
    var comparable = new List<(long Run, JsonElement Jobs)>();
    long? mutationRun = null;
    var reports = new HashSet<string>(["code-quality", "mutation"], StringComparer.Ordinal);
    foreach (var entry in history.RootElement.EnumerateArray())
    {
        var id = entry.GetProperty("databaseId").GetInt64();
        var run = id.ToString(CultureInfo.InvariantCulture);
        var folder = Directory.CreateDirectory(Path.Combine(directory, run)).FullName;
        var jobs = Gh("api", $"{api}/actions/runs/{run}/jobs?per_page=100", "--jq",
            "[.jobs[] | {name,conclusion,started_at,completed_at,steps,check_run_url}]");
        File.WriteAllText(Path.Combine(folder, "jobs.json"), jobs);
        using var results = JsonDocument.Parse(jobs);
        var matches = entry.GetProperty("conclusion").GetString() == "success" &&
            main.SameMutationLayout(entry.GetProperty("headSha").GetString()!, parent);
        if (matches) comparable.Add((id, results.RootElement.Clone()));
        CollectFailures(results.RootElement, folder);
        if (reports.Count == 0 && (!matches || mutationRun != null)) continue;
        var available = Gh("api", $"{api}/actions/runs/{run}/artifacts", "--jq", ".artifacts[] | select(.expired == false) | .name");
        foreach (var name in available.Split('\n', StringSplitOptions.TrimEntries))
        {
            var reference = name == "mutation" && matches && mutationRun == null;
            if (!reports.Remove(name) && !reference) continue;
            Gh("run", "download", run, "-n", name, "-D", Path.Combine(folder, name));
            if (reference) mutationRun = id;
        }
    }
    if (reports.Count != 0)
        File.WriteAllText(Path.Combine(directory, "unavailable.txt"), $"No recent unexpired reports for {string.Join(", ", reports)}.");
    var layout = MutationShards.Load();
    var balances = MutationShards.Components.Select(component => MutationBalance.Measure(component, layout.Count(component), comparable)).ToArray();
    if (mutationRun is { } sample)
    {
        var folder = Path.Combine(directory, sample.ToString(CultureInfo.InvariantCulture), "mutation");
        foreach (var balance in balances.Where(b => b.NeedsReport && b.Runs.Contains(sample)))
            AddWorkloads(balance, sample, folder);
    }
    return balances;
}

static void CollectFailures(JsonElement jobs, string folder)
{
    foreach (var job in jobs.EnumerateArray().Where(j => j.GetProperty("conclusion").GetString() == "failure"))
    {
        var check = long.Parse(job.GetProperty("check_run_url").GetString()!.Split('/')[^1], CultureInfo.InvariantCulture);
        var annotations = Gh("api", $"{api}/check-runs/{check}/annotations?per_page=100", "--jq",
            "[.[] | {path,start_line,title,message}]");
        File.WriteAllText(Path.Combine(folder, $"{check}.json"), annotations);
    }
}

static void AddWorkloads(MutationBalance balance, long run, string directory)
{
    var reports = balance.MedianSeconds.Keys.ToDictionary(part => part,
        part => Path.Combine(directory, new MutationTarget(balance.Component, part).Name, "reports", "mutation-report.json"));
    if (!reports.Values.All(File.Exists))
    {
        Console.WriteLine($"Deferring {balance.Component} shard planning: missing mutation reports in run {run}.");
        return;
    }
    // Historical reports describe earlier source text. Inspect tested mutants, not today's source snapshots.
    var component = new MutationTarget(balance.Component);
    foreach (var (part, path) in reports)
    {
        using var report = JsonDocument.Parse(File.ReadAllBytes(path));
        balance.AddReport(run, part, component.Files(report.RootElement));
    }
}

static string Copilot(ProcessStartInfo start)
{
    var result = Process.RunAndCaptureText(start);
    if (result.ExitStatus.ExitCode != 0)
        throw new InvalidOperationException($"Copilot failed ({result.ExitStatus.ExitCode}). Check Copilot access, model availability and budget.");
    return result.StandardOutput;
}

static string Gh(params string[] args)
{
    var result = Process.RunAndCaptureText(new ProcessStartInfo("gh", args) { RedirectStandardError = true, RedirectStandardOutput = true });
    if (result.ExitStatus.ExitCode != 0)
        throw new InvalidOperationException($"GitHub CLI {args[0]} failed ({result.ExitStatus.ExitCode}). Check Actions permissions and artifact availability.");
    return result.StandardOutput;
}

static void Output(string name, string value) => File.AppendAllText(Required("GITHUB_OUTPUT"), $"{name}={value}\n");

static string Required(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value
    ? value : throw new InvalidOperationException($"Missing {key}.");
