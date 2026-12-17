using System.Text.Json;

internal sealed record MutationTarget(string Component, int Part = 0)
{
    private static readonly Lazy<MutationShards> layout = new(MutationShards.Load);
    private HashSet<string>? Selection { get; init; }

    internal bool Scoped => Selection != null;
    internal string Name => Scoped ? $"{Component}-scope" : Part == 0 ? Component : $"{Component}-{Part}";
    internal string Report => Repository.MutationReport(Name);

    internal static HashSet<string> Sources() =>
        GitChanges.Git("ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", "DevTunnelSvc")
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(path => path.EndsWith(".cs", StringComparison.Ordinal) && path.Split('/') is [_, var component, ..] &&
                Repository.Measured.Contains(component) && File.Exists(Path.Combine(Repository.Root, path)))
            .ToHashSet(StringComparer.Ordinal);

    internal static MutationTarget[] Scope(string[] paths, IReadOnlySet<string> sources)
    {
        if (paths.Length == 0) throw new ArgumentException("Specify at least one affected production source.");
        var filters = new Dictionary<string, HashSet<string>>();
        foreach (var input in paths)
        {
            var path = input.Replace('\\', '/');
            if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
            if (!sources.Contains(path) || path.IndexOfAny(['*', '?', '!', '[', ']', '{', '}']) >= 0)
                throw new ArgumentException($"Expected a literal, measured production source: {input}");
            var parts = path.Split('/', 3);
            if (!filters.TryGetValue(parts[1], out var files))
                filters.Add(parts[1], files = new(StringComparer.Ordinal));
            files.Add(parts[2]);
        }
        return filters.Select(pair => new MutationTarget(pair.Key) { Selection = pair.Value }).ToArray();
    }

    internal static IEnumerable<MutationTarget> All(bool sharded)
    {
        foreach (var component in Repository.Measured)
        {
            // Even one numbered part keeps its source checks and comparable timing history.
            var count = sharded ? layout.Value.Count(component) : 0;
            if (count == 0) yield return new(component);
            else
                for (var part = 1; part <= count; part++)
                    yield return new(component, part);
        }
    }

    internal IEnumerable<string> Filters()
    {
        if (Selection != null) return Selection;
        if (Part == 0) return [];
        var files = MutationShards.Sources(Component).Where(Owns).ToArray();
        if (files.Length == 0) throw new InvalidDataException($"No sources assigned to {Name}.");
        return files;
    }

    private bool Owns(string file) => Part == layout.Value.Owner($"DevTunnelSvc/{Component}/{file}");

    internal IEnumerable<(string Path, JsonElement Data)> Files(JsonElement report)
    {
        var remaining = Part == 0 ? Selection?.ToHashSet(StringComparer.Ordinal) : MutationShards.Sources(Component).ToHashSet(StringComparer.Ordinal);
        var root = report.TryGetProperty("projectRoot", out var project) ? project.GetString()?.Replace('\\', '/').TrimEnd('/') : null;
        foreach (var entry in report.GetProperty("files").EnumerateObject())
        {
            // Stryker.NET uses absolute keys; the report schema also permits project-relative keys.
            var file = entry.Name.Replace('\\', '/');
            if (root is not null && file.StartsWith(root + "/", StringComparison.Ordinal)) file = file[(root.Length + 1)..];
            if (file.StartsWith('/') || file.Contains(':') || file.Split('/').Contains(".."))
                throw new InvalidDataException($"Mutation file outside the reported {Component} root: {entry.Name}");
            if (file.StartsWith("./", StringComparison.Ordinal)) file = file[2..];
            var path = $"DevTunnelSvc/{Component}/{file}";
            if (remaining is not null)
            {
                var owned = Selection?.Contains(file) ?? Owns(file);
                if ((!Scoped || owned) && !remaining.Remove(file))
                    throw new InvalidDataException($"Unexpected or duplicate file in {Name}: {file}");
                VerifyOwnership(path, entry.Value, owned);
                if (!owned) continue;
            }
            yield return (path, entry.Value);
        }
        if (remaining is { Count: > 0 })
            throw new InvalidDataException($"Missing files in {Name}: {string.Join(", ", remaining)}");
    }

    private void VerifyOwnership(string path, JsonElement file, bool owned)
    {
        var mutants = file.GetProperty("mutants").EnumerateArray();
        if (!owned)
        {
            // Compilation and other exclusions can precede the file filter.
            if (mutants.Any(m => m.GetProperty("status").GetString() is not ("Ignored" or "CompileError")))
                throw new InvalidDataException($"{Name} unexpectedly measured {path}.");
            return;
        }

        // Filtered subdirectories get placeholder source and no mutants. Root files keep
        // their source and explicitly mark individual mutants as filtered.
        VerifySource(path, file, File.ReadAllText(Path.Combine(Repository.Root, path)));
        if (mutants.Any(m => m.GetProperty("status").GetString() == "Ignored" &&
            m.TryGetProperty("statusReason", out var reason) && reason.GetString() == "Removed by mutate filter"))
            throw new InvalidDataException($"{Name} filtered out its own file {path}.");
    }

    internal static void VerifySource(string path, JsonElement file, string expected)
    {
        var source = file.GetProperty("source").GetString() ?? throw new InvalidDataException($"Missing source for {path}.");
        if (!string.Equals(Normalize(source), Normalize(expected), StringComparison.Ordinal))
            throw new InvalidDataException($"Stale or filtered mutation source for {path}. Rerun mutation testing on the committed checkout.");

        static string Normalize(string text) => text.ReplaceLineEndings("\n").TrimStart('\uFEFF').TrimEnd('\n');
    }
}
