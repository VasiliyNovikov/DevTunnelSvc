using System.Text.Json;

internal sealed record MutationTarget(string Component, int Part = 0)
{
    internal string Name => Part == 0 ? Component : $"{Component}-{Part}";
    internal string Report => Repository.MutationReport(Name);

    internal static IEnumerable<MutationTarget> All(bool sharded)
    {
        foreach (var component in Repository.Measured)
        {
            var count = component switch { "Core" => 4, "Relay" => 2, _ => 1 };
            if (!sharded || count == 1) yield return new(component);
            else
                for (var part = 1; part <= count; part++)
                    yield return new(component, part);
        }
    }

    internal IEnumerable<string> Filters()
    {
        if (Part == 0) return [];
        var files = Sources().Where(Owns).ToArray();
        if (files.Length == 0) throw new InvalidDataException($"No sources assigned to {Name}.");
        return files;
    }

    private string[] Sources() => GitChanges.Git("-C", Path.Combine("DevTunnelSvc", Component), "ls-files", "-z", "--", "*.cs")
        .Split('\0', StringSplitOptions.RemoveEmptyEntries);

    // Keep new files in their directory's group. The exceptions balance tested mutants,
    // timeouts and covering tests from CI 144 without fetching past runs in CI.
    private bool Owns(string file) => Part == (Component switch
    {
        "Core" => file switch
        {
            "Apps/AppHandoff.cs" or "Apps/AppTerminal.cs" => 1,
            "Service/MappingSession.cs" or "Service/StateFile.cs" => 4,
            "Updates/UpdateWorker.cs" => 3,
            _ => file.Split('/')[0] switch
            {
                "Apps" or "Auth" => 2,
                "Service" or "Tunnels" => 3,
                "Relay" or "Updates" => 4,
                _ => 1
            }
        },
        "Relay" => file.StartsWith("Browser/", StringComparison.Ordinal) ? 1 : 2,
        _ => throw new InvalidOperationException($"No mutation partition for {Component}.")
    });

    internal IEnumerable<(string Path, JsonElement Data)> Files(JsonElement report)
    {
        var remaining = Part == 0 ? null : Sources().ToHashSet(StringComparer.Ordinal);
        var root = report.TryGetProperty("projectRoot", out var project) ? project.GetString()?.Replace('\\', '/').TrimEnd('/') : null;
        foreach (var entry in report.GetProperty("files").EnumerateObject())
        {
            // Stryker.NET uses absolute keys; the report schema also permits project-relative keys.
            var file = entry.Name.Replace('\\', '/');
            if (root is not null && file.StartsWith(root + "/", StringComparison.Ordinal)) file = file[(root.Length + 1)..];
            if (file.StartsWith('/') || file.Contains(':') || file.Split('/').Contains(".."))
                throw new InvalidDataException($"Mutation file outside the reported {Component} root: {entry.Name}");
            if (file.StartsWith("./", StringComparison.Ordinal)) file = file[2..];
            if (remaining is not null)
            {
                if (!remaining.Remove(file)) throw new InvalidDataException($"Unexpected or duplicate file in {Name}: {file}");
                var owned = Owns(file);
                CheckFilter(file, entry.Value.GetProperty("mutants").EnumerateArray(), owned);
                if (!owned) continue;
            }
            yield return ($"DevTunnelSvc/{Component}/{file}", entry.Value);
        }
        if (remaining is { Count: > 0 })
            throw new InvalidDataException($"Missing files in {Name}: {string.Join(", ", remaining)}");
    }

    private void CheckFilter(string file, JsonElement.ArrayEnumerator mutants, bool owned)
    {
        // Stryker reports all files. Compile failures precede its file filter and appear in every shard.
        foreach (var mutant in mutants)
        {
            var status = mutant.GetProperty("status").GetString();
            if (status == "CompileError") continue;
            var filtered = status == "Ignored" && mutant.TryGetProperty("statusReason", out var reason) &&
                reason.GetString() == "Removed by mutate filter";
            if (filtered == owned)
                throw new InvalidDataException($"Expected {Name} to {(owned ? "mutate" : "filter out")} {file}.");
        }
    }
}
