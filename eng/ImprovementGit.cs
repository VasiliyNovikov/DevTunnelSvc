using System.Diagnostics;

internal sealed class ImprovementGit(string root)
{
    internal string Root { get; } = root;
    internal string Head => Git("rev-parse", "HEAD").Trim();

    internal string Git(params string[] args) => GitChanges.Git(["-C", Root, .. args]);

    internal ModelProfiles Profiles(string revision) => new(Git("show", $"{revision}:{ModelProfiles.FileName}"));

    internal bool SameMutationLayout(string first, string second)
    {
        if (Git("diff", "--name-only", first, second, "--", MutationShards.FileName, "eng/MutationShards.cs", "eng/MutationTarget.cs",
            "eng/quality.cs", "eng/QualityTools.cs", "eng/MutationScore.cs", "DevTunnelSvc.Tests/stryker-config.json",
            "dotnet-tools.json", ".github/workflows/ci.yml").Length != 0)
            return false;

        // File paths determine ownership. Count renames as a removal and addition, but allow content edits.
        var sources = MutationShards.Components.Select(component => $":(glob)DevTunnelSvc/{component}/**/*.cs");
        return Git(["diff", "--no-renames", "--diff-filter=ADT", "--name-only", first, second, "--", .. sources]).Length == 0;
    }

    internal static bool IsSetting(string file) => file is ModelProfiles.FileName or MutationShards.FileName;

    internal bool UpdateSettings(ModelProfiles baseline, ModelCatalog catalog, MutationBalance[] balances)
    {
        var profiles = baseline.Upgrade(catalog, Read(ModelProfiles.Choices));
        var retained = Tracked("HEAD");
        retained.ExceptWith(Git("diff", "--no-renames", "--diff-filter=D", "--name-only", "-z", "HEAD", "--", "DevTunnelSvc").Split('\0'));
        var shards = MutationBalance.Rebalance(Git("show", $"HEAD:{MutationShards.FileName}"), Read(MutationBalance.Choices), balances, retained);
        var modelsChanged = Update(ModelProfiles.FileName, profiles);
        var shardsChanged = Update(MutationShards.FileName, shards);
        return modelsChanged || shardsChanged;

        string? Read(string file) => File.Exists(Path.Combine(Root, file)) ? File.ReadAllText(Path.Combine(Root, file)) : null;

        bool Update(string file, string content)
        {
            if (Git("diff", "--name-only", "--", file).Length != 0)
                throw new InvalidDataException($"Only the controller may write {file}.");
            var path = Path.Combine(Root, file);
            if (File.ReadAllText(path) == content) return false;
            File.WriteAllText(path, content);
            return true;
        }
    }

    internal ImprovementGit Worktree(string path, string commit)
    {
        Git("worktree", "add", "--detach", path, commit);
        return new(path);
    }

    internal (ImprovementGit? Draft, MutationBalance[] Balances, bool DroppedMoves) PrepareRetry(
        string path, string candidate, string checkpoint, bool revise)
    {
        var previous = Git("rev-parse", $"{candidate}^").Trim();
        var comparable = SameMutationLayout(previous, Head);
        var balances = comparable ? MutationBalance.Load(checkpoint) : [];
        var stale = !comparable && ChangesShards(previous, candidate);
        if (!stale) VerifyShards(previous, candidate, balances);
        if (!revise && !stale) return (Worktree(path, candidate), balances, false);

        var draft = Worktree(path, previous);
        draft.Git("cherry-pick", "--no-commit", candidate);
        if (stale)
        {
            // Remove the shard plan from the unpublished diff, so rebase inherits main's current layout.
            draft.Git("restore", "--source=HEAD", "--staged", "--worktree", "--", MutationShards.FileName);
            if (draft.Git("diff", "--cached", "--name-only").Length == 0) return (null, [], true);
        }
        return (draft, balances, stale);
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
            var file = changes[i + 1];
            if (IsSetting(file) && modes[0] == ":100644" && modes[1] == "100644")
            {
                if (file == ModelProfiles.FileName) Profiles(parent).VerifyUpgrade(Profiles(candidate));
                else VerifyShards(parent, candidate);
                continue;
            }
            if (modes[0] is not (":000000" or ":100644") || modes[1] is not ("000000" or "100644") ||
                !Editable(file))
                throw new InvalidDataException("Automatic changes are limited to ordinary source, tests, documentation, model upgrades and shard plans.");
        }
        Git("diff", "--check", parent, candidate);
    }

    private bool ChangesShards(string parent, string candidate) =>
        Git("diff", "--name-only", parent, candidate, "--", MutationShards.FileName).Length != 0;

    private HashSet<string> Tracked(string revision) => Git("ls-tree", "-r", "--name-only", "-z", revision, "--", "DevTunnelSvc")
        .Split('\0').Where(file => file.EndsWith(".cs", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);

    internal void VerifyShards(string parent, string candidate, MutationBalance[]? balances = null)
    {
        if (!ChangesShards(parent, candidate)) return;
        var before = new MutationShards(Git("show", $"{parent}:{MutationShards.FileName}"));
        var settings = Git("show", $"{candidate}:{MutationShards.FileName}");
        var after = new MutationShards(settings);
        var retained = Tracked(parent);
        retained.IntersectWith(Tracked(candidate));
        if (!after.Overrides.All(retained.Contains))
            throw new InvalidDataException("Rebalance only existing tracked mutation sources.");

        // Changing a count can also move directory defaults without changing any file override.
        var choices = new Dictionary<string, int>();
        foreach (var component in MutationShards.Components)
        {
            var files = retained.Where(file => file.StartsWith($"DevTunnelSvc/{component}/", StringComparison.Ordinal)).ToArray();
            var moved = files.Any(file => before.Owner(file) != after.Owner(file));
            var count = after.Count(component);
            if (count == before.Count(component) && !moved) continue;
            if (Math.Abs(count - before.Count(component)) > 1 || !moved || files.Select(after.Owner).Distinct().Count() != count)
                throw new InvalidDataException("Change at most one shard per component and keep tracked work in every part.");
            choices.Add(component, count);
        }
        // Without a timing plan, only retire overrides for sources removed by the proposal.
        if ((choices.Count == 0 || balances != null) && MutationBalance.Apply(before, choices, balances ?? [], retained) != settings)
            throw new InvalidDataException("The candidate must match the measured mutation plans.");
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
