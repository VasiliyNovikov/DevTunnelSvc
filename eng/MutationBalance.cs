using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed record MutationBalance(string Component, long[] Runs, Dictionary<int, double> MedianSeconds)
{
    internal const string Evidence = "mutation-balance.json";
    internal const string Moves = "artifacts/audit/mutation-moves.json";
    internal static IEnumerable<string> Components => Repository.Measured.Where(component => MutationShards.Count(component) > 1);

    internal static void Save(string directory, MutationBalance[] balances) =>
        File.WriteAllText(Path.Combine(directory, Evidence), JsonSerializer.Serialize(balances, MutationShards.Json));

    internal static MutationBalance[] Load(string directory) =>
        JsonSerializer.Deserialize<MutationBalance[]>(File.ReadAllText(Path.Combine(directory, Evidence)), MutationShards.Json)
        ?? throw new InvalidDataException("Missing mutation timing evidence.");

    public int Slowest => MedianSeconds.MaxBy(pair => pair.Value).Key;
    public int Fastest => MedianSeconds.MinBy(pair => pair.Value).Key;
    public bool Unbalanced => Runs.Length >= 3 &&
        MedianSeconds[Slowest] >= MedianSeconds[Fastest] * 1.25 &&
        MedianSeconds[Slowest] - MedianSeconds[Fastest] >= 120;
    [JsonInclude]
    public long? ReportRun { get; private set; }
    public Dictionary<string, Workload> Files { get; init; } = [];

    internal sealed record Workload(int Part, int Tested, int Timeouts, int CoveringTests);

    internal void AddReport(long run, int part, IEnumerable<(string Path, JsonElement Data)> files)
    {
        if (!Runs.Contains(run) || (ReportRun != null && ReportRun != run))
            throw new InvalidDataException("Use mutation reports from one comparable run.");
        ReportRun = run;
        foreach (var (path, data) in files)
        {
            var tested = data.GetProperty("mutants").EnumerateArray()
                .Where(m => m.GetProperty("status").GetString() is "Killed" or "Survived" or "Timeout").ToArray();
            if (tested.Length == 0) continue;
            var timeouts = tested.Count(m => m.GetProperty("status").GetString() == "Timeout");
            var coverage = tested.Sum(m => m.TryGetProperty("coveredBy", out var tests) && tests.ValueKind == JsonValueKind.Array
                ? tests.GetArrayLength() : 0);
            Files.Add(path, new(part, tested.Length, timeouts, coverage));
        }
    }

    internal static string Rebalance(string original, string? nominations, MutationBalance[] balances)
    {
        if (nominations == null) return original;
        var moves = JsonSerializer.Deserialize<Dictionary<string, int>>(nominations, MutationShards.Json);
        if (moves is not { Count: > 0 }) throw new InvalidDataException("Expected at least one file to rebalance.");
        var layout = new MutationShards(original);
        VerifyMoves(layout, moves, balances);
        return layout.Move(moves);
    }

    internal static void VerifyMoves(MutationShards layout, IReadOnlyDictionary<string, int> moves, MutationBalance[] balances)
    {
        foreach (var group in moves.GroupBy(pair => MutationShards.Component(pair.Key)))
        {
            var balance = balances.SingleOrDefault(b => b.Component == group.Key);
            if (balance is not { Unbalanced: true, ReportRun: { } run } || !balance.Runs.Contains(run))
                throw new InvalidDataException($"Missing evidence of a persistent mutation imbalance in {group.Key}.");
            foreach (var (file, destination) in group)
                if (layout.Owner(file) != balance.Slowest || destination != balance.Fastest ||
                    !balance.Files.TryGetValue(file, out var work) || work.Part != balance.Slowest || work.Tested <= 0)
                    throw new InvalidDataException("Move only measured work from a slow shard to its fastest sibling.");
            if (!balance.Files.Any(pair => pair.Value.Part == balance.Slowest && !moves.ContainsKey(pair.Key)))
                throw new InvalidDataException("Rebalancing would empty a mutation shard.");
        }
    }

    internal static MutationBalance Measure(string component, IEnumerable<(long Run, JsonElement Jobs)> history)
    {
        var count = MutationShards.Count(component);
        var parts = Enumerable.Range(1, count).ToArray();
        var samples = new List<(long Run, double[] Seconds)>();
        foreach (var (run, jobs) in history)
        {
            var seconds = parts.Select(part => Duration(jobs, $"Mutation ({component}-{part})")).ToArray();
            if (seconds.All(duration => duration > 0)) samples.Add((run, seconds));
            if (samples.Count == 5) break;
        }
        var medians = parts.ToDictionary(part => part, part => Median(samples.Select(sample => sample.Seconds[part - 1])));
        return new(component, samples.Select(sample => sample.Run).ToArray(), medians);
    }

    // Compare the mutation step, not time queued, checkout, tool setup or artifact uploads.
    private static double Duration(JsonElement jobs, string name)
    {
        foreach (var job in jobs.EnumerateArray())
        {
            if (job.GetProperty("name").GetString() != name || job.GetProperty("conclusion").GetString() != "success" ||
                !job.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array) continue;
            foreach (var step in steps.EnumerateArray())
            {
                if (step.GetProperty("name").GetString() != "Run mutation tests" || step.GetProperty("conclusion").GetString() != "success")
                    continue;
                if (Timestamp("started_at", out var start) && Timestamp("completed_at", out var end)) return (end - start).TotalSeconds;

                bool Timestamp(string key, out DateTimeOffset value)
                {
                    value = default;
                    return step.TryGetProperty(key, out var time) && time.ValueKind == JsonValueKind.String &&
                        time.TryGetDateTimeOffset(out value);
                }
            }
        }
        return 0;
    }

    private static double Median(IEnumerable<double> seconds)
    {
        var ordered = seconds.Order().ToArray();
        if (ordered.Length == 0) return 0;
        return (ordered[(ordered.Length - 1) / 2] + ordered[ordered.Length / 2]) / 2;
    }
}
