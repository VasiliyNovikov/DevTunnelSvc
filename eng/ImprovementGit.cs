using System.Diagnostics;

internal sealed class ImprovementGit(string root)
{
    internal string Root { get; } = root;
    internal string Head => Git("rev-parse", "HEAD").Trim();

    internal string Git(params string[] args) => GitChanges.Git(["-C", Root, .. args]);

    internal ModelProfiles Profiles(string revision) => new(Git("show", $"{revision}:{ModelProfiles.FileName}"));

    internal bool UpdateProfiles(ModelProfiles baseline, ModelCatalog catalog)
    {
        if (Git("diff", "--name-only", "--", ModelProfiles.FileName).Length != 0)
            throw new InvalidDataException("Only the controller may write model profiles.");
        var choices = Path.Combine(Root, ModelProfiles.Choices);
        var updated = baseline.Upgrade(catalog, File.Exists(choices) ? File.ReadAllText(choices) : null);
        var path = Path.Combine(Root, ModelProfiles.FileName);
        if (File.ReadAllText(path) == updated) return false;
        File.WriteAllText(path, updated);
        return true;
    }

    internal ImprovementGit Worktree(string path, string commit)
    {
        Git("worktree", "add", "--detach", path, commit);
        return new(path);
    }

    internal bool Contains(string tip, string commit) => Git("merge-base", tip, commit).Trim() == commit;

    internal bool Commit(string parent, string message)
    {
        if (Head != parent) throw new InvalidOperationException("Only the controller may commit changes.");
        Git("add", "-A");
        if (Git("diff", "--cached", "--name-only").Length == 0) return false;
        Git("commit", "-m", message);
        Verify(parent, Head);
        return true;
    }

    // A checkpoint is one unpublished commit, never a branch or an instruction to trust an earlier review.
    internal string Save(string parent, string bundle)
    {
        var candidate = Head;
        Verify(parent, candidate);
        if (Git("status", "--porcelain").Length != 0)
            throw new InvalidOperationException("Uncommitted changes in the candidate worktree.");
        Git("bundle", "create", bundle, "HEAD", "^" + parent);
        return candidate;
    }

    internal void Load(string bundle, string parent, string candidate)
    {
        Git("fetch", "--no-tags", bundle, "HEAD");
        if (Git("rev-parse", "FETCH_HEAD").Trim() != candidate)
            throw new InvalidDataException("The checkpoint does not match the requested commit.");
        Verify(parent, candidate);
    }

    private void Verify(string parent, string candidate)
    {
        if (Git("rev-list", "--parents", "-1", candidate).Trim() != $"{candidate} {parent}")
            throw new InvalidDataException("Expected exactly one commit on the specified main revision.");
        // Neither a guard waiver in the message nor a binary payload is visible in the reviewer's text diff.
        if (!string.IsNullOrWhiteSpace(Git("show", "-s", "--format=%(trailers:key=Quality-Exception)", candidate)))
            throw new InvalidDataException("An automatic proposal cannot grant itself a quality exception.");
        if (Git("diff", "--numstat", "--no-renames", "-z", parent, candidate).Split('\0')
            .Any(change => change.StartsWith("-\t-\t", StringComparison.Ordinal)))
            throw new InvalidDataException("Automatic proposals must be reviewable as text.");
        var changes = Git("diff", "--raw", "--no-renames", "-z", parent, candidate).Split('\0');
        if (changes.Length == 1) throw new InvalidDataException("Empty candidate.");
        for (var i = 0; i < changes.Length - 1; i += 2)
        {
            var modes = changes[i].Split(' ');
            if (changes[i + 1] == ModelProfiles.FileName && modes[0] == ":100644" && modes[1] == "100644")
            {
                Profiles(parent).VerifyUpgrade(Profiles(candidate));
                continue;
            }
            if (modes[0] is not (":000000" or ":100644") || modes[1] is not ("000000" or "100644") ||
                !Editable(changes[i + 1]))
                throw new InvalidDataException("Automatic changes are limited to ordinary source, tests, documentation and model upgrades.");
        }
        Git("diff", "--check", parent, candidate);
    }

    private static bool Editable(string file)
    {
        if (file.Contains('\\') || file.Split('/').Any(part => part.StartsWith('.'))) return false;
        if (file.StartsWith("DevTunnelSvc/", StringComparison.Ordinal))
            return Path.GetExtension(file) is ".cs" or ".xaml" or ".cshtml" or ".css" or ".js";
        return (file.StartsWith("DevTunnelSvc.Tests/", StringComparison.Ordinal) && file.EndsWith(".cs", StringComparison.Ordinal))
            || file is "README.md" or "ARCHITECTURE.md";
    }

    internal void Rebase(string target, Func<string[], bool> resolve)
    {
        var parent = Git("rev-parse", "HEAD^").Trim();
        if (target == parent) return;
        if (!Contains(target, parent)) throw new InvalidDataException("Main was rewritten. Manual review required.");
        if (TryGit("rebase", "--onto", target, parent).Success) return;

        var conflicts = Git("diff", "--name-only", "--diff-filter=U", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (conflicts.Length == 0 || !conflicts.All(Editable) || Head != target)
            throw new InvalidOperationException("Rebase failed outside a resolvable source conflict.");
        var index = Git("ls-files", "--stage", "-z");
        if (!resolve(conflicts) || Head != target || Git("ls-files", "--stage", "-z") != index)
            throw new InvalidOperationException("Conflict resolution was ambiguous or changed the rebase state.");
        Git(["--literal-pathspecs", "add", "-A", "--", .. conflicts]);
        Git("diff", "--cached", "--check");
        if (Git("diff", "--name-only").Length != 0 || Git("ls-files", "--others", "--exclude-standard").Length != 0)
            throw new InvalidOperationException("Conflict resolution modified unrelated files.");
        Git("-c", "core.editor=true", "rebase", "--continue");
    }

    internal bool MainAdvanced(string parent)
    {
        Git("fetch", "--no-write-fetch-head", "origin", "main");
        var tip = Git("rev-parse", "origin/main").Trim();
        if (!Contains(tip, parent)) throw new InvalidDataException("Refusing to publish over rewritten history.");
        return tip != parent;
    }

    // A rejected update can race even the final fetch. Only a proven fast-forward of main warrants another run.
    internal bool Push(string parent, string candidate)
    {
        Verify(parent, candidate);
        var push = TryGit("push", "--porcelain", "--no-follow-tags", "origin", $"{candidate}:refs/heads/main");
        var moved = MainAdvanced(parent);
        if (Contains("origin/main", candidate)) return true;
        if (!push.Success && moved && (push.Output.Contains("[rejected]", StringComparison.Ordinal)
            || push.Output.Contains("failed to update ref", StringComparison.Ordinal)
            || push.Output.Contains("cannot lock ref", StringComparison.Ordinal)))
            return false;
        throw new InvalidOperationException("Could not verify publication on main. Check remote access and repository rules.");
    }

    private (bool Success, string Output) TryGit(params string[] args)
    {
        var start = new ProcessStartInfo("git", args) { WorkingDirectory = Root, RedirectStandardError = true, RedirectStandardOutput = true };
        start.Environment["LC_ALL"] = "C";
        var result = Process.RunAndCaptureText(start);
        return (result.ExitStatus.ExitCode == 0, result.StandardOutput + result.StandardError);
    }
}
