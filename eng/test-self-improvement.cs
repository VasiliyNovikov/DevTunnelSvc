#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
#:include GitChanges.cs
#:include ImprovementGit.cs
#:include ImprovementAgent.cs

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
    Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", Path.Combine(scratch.FullName, "gitconfig"));
    Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
    Environment.SetEnvironmentVariable("GIT_ALLOW_PROTOCOL", "file");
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
}
finally
{
    if (OperatingSystem.IsWindows())
    {
        // Git marks loose objects read-only. This fixture never shares objects with another checkout.
        foreach (var file in scratch.EnumerateFiles("*", SearchOption.AllDirectories).Where(file => file.IsReadOnly))
            file.IsReadOnly = false;
    }
    scratch.Delete(recursive: true);
}

static void Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidDataException($"Expected {typeof(T).Name}.");
}
