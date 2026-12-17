using System.Text.Json;

internal sealed record MutationScore(string Host, Dictionary<string, MutationScore.Counts> Files, List<string> Failures)
{
    internal const string FileName = "score.json";
    internal sealed record Counts(int Killed, int Detected, int Valid);

    internal static MutationScore Load(string path) =>
        JsonSerializer.Deserialize<MutationScore>(File.ReadAllBytes(path), MutationShards.Json)
        ?? throw new InvalidDataException("Missing mutation score.");

    internal static (int Detected, int Valid) Baseline()
    {
        var valid = Repository.Threshold("validMutants");
        return (Repository.Threshold("detectedMutants", valid), valid);
    }

    internal static MutationScore Measure(IEnumerable<MutationTarget> targets)
    {
        var score = new MutationScore(Repository.NativeHost, [], []);
        foreach (var target in targets)
        {
            if (new FileInfo(Path.ChangeExtension(target.Report, "html")).Length == 0)
                throw new InvalidDataException($"Empty mutation report for {target.Name}.");
            using var report = JsonDocument.Parse(File.ReadAllBytes(target.Report));
            var killed = 0;
            foreach (var (path, file) in target.Files(report.RootElement))
                killed += score.Add(path, file);
            if (!target.Scoped && killed == 0)
                score.Failures.Add($"No production mutant was killed in {target.Name}; check mutation scope and test discovery.");
        }
        return score;
    }

    internal int ReportFailures()
    {
        foreach (var failure in Failures) Console.Error.WriteLine(failure);
        return Failures.Count == 0 ? 0 : 1;
    }

    internal (int Detected, int Valid) Total => Sum(Files.Values);

    private static (int Detected, int Valid) Sum(IEnumerable<Counts> files) =>
        (files.Sum(file => file.Detected), files.Sum(file => file.Valid));

    internal int Add(string path, JsonElement file)
    {
        var statuses = file.GetProperty("mutants").EnumerateArray()
            .Select(m => m.GetProperty("status").GetString()).ToArray();
        if (statuses.Any(s => s is not ("Killed" or "Survived" or "NoCoverage" or "Timeout" or "Ignored" or "CompileError" or "RuntimeError")))
            throw new InvalidDataException($"Unrecognized mutant status in {path}.");
        var killed = statuses.Count(s => s == "Killed");
        var detected = killed + statuses.Count(s => s == "Timeout");
        var valid = detected + statuses.Count(s => s is "Survived" or "NoCoverage");
        if (valid > 0 && killed == 0) Failures.Add($"No mutant was killed in {path}.");
        Files.Add(path, new(killed, detected, valid));
        return killed;
    }

    internal (int Detected, int Valid)? Estimate(MutationScore reference, IReadOnlySet<string> sources)
    {
        if (Host != reference.Host || !sources.All(path => Files.ContainsKey(path) || reference.Files.ContainsKey(path)))
            return null;
        // Replacing whole files also accounts for additions, deletions and renames without mixing reports in the gate.
        return Sum(sources.Select(path => Files.TryGetValue(path, out var measured) ? measured : reference.Files[path]));
    }
}
