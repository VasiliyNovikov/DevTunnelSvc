using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed record MutationBalance(string Component, long[] Runs, Dictionary<int, double> MedianSeconds)
{
    internal const string Evidence = "mutation-balance.json";
    internal const string Choices = "artifacts/audit/mutation-choices.json";
    private const int TargetSeconds = 15 * 60;
    private const int ConsolidateBelowSeconds = 10 * 60;

    internal static void Save(string directory, MutationBalance[] balances) =>
        File.WriteAllText(Path.Combine(directory, Evidence), JsonSerializer.Serialize(balances, MutationShards.Json));

    internal static MutationBalance[] Load(string directory) =>
        JsonSerializer.Deserialize<MutationBalance[]>(File.ReadAllText(Path.Combine(directory, Evidence)), MutationShards.Json)
        ?? throw new InvalidDataException("Missing mutation timing evidence.");

    public double PeakSeconds => MedianSeconds.Values.Max();
    public bool NeedsReport => Runs.Length >= 3 && (PeakSeconds >= TargetSeconds ||
        (MedianSeconds.Count > 1 && PeakSeconds < ConsolidateBelowSeconds));
    [JsonInclude]
    public long? ReportRun { get; private set; }
    public Dictionary<string, Workload> Files { get; init; } = [];

    internal sealed record Workload(int Part, int Tested, int Timeouts, int CoveringTests);
    internal sealed record Plan(int Count, double EstimatedPeakSeconds, Dictionary<string, int> Moves, double? PeakBeforeGrowth = null);

    public Plan? Proposal
    {
        get
        {
            if (!NeedsReport || ReportRun is not { } run || !Runs.Contains(run) ||
                !Files.Values.Select(work => work.Part).ToHashSet().SetEquals(MedianSeconds.Keys)) return null;

            var count = MedianSeconds.Count;
            var costs = EstimateSeconds();
            if (PeakSeconds < ConsolidateBelowSeconds)
            {
                var smaller = Pack(count - 1, costs);
                return smaller.EstimatedPeakSeconds < TargetSeconds ? smaller : null;
            }

            var balanced = TrySingleMove(costs) ?? Pack(count, costs);
            if (balanced.EstimatedPeakSeconds < TargetSeconds) return balanced;
            if (Files.Count > count)
            {
                var larger = Pack(count + 1, costs);
                if (larger.EstimatedPeakSeconds < Math.Min(balanced.EstimatedPeakSeconds, PeakSeconds))
                    return larger with { PeakBeforeGrowth = balanced.EstimatedPeakSeconds };
            }
            return balanced.EstimatedPeakSeconds < PeakSeconds ? balanced : null;
        }
    }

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

    // Stryker has no file clock. Split each median by the average of the available workload shares.
    private Dictionary<string, double> EstimateSeconds()
    {
        var seconds = new Dictionary<string, double>();
        foreach (var part in Files.GroupBy(pair => pair.Value.Part))
        {
            var tested = part.Sum(pair => pair.Value.Tested);
            var timeouts = part.Sum(pair => pair.Value.Timeouts);
            var coverage = part.Sum(pair => pair.Value.CoveringTests);
            var signals = 1 + (timeouts > 0 ? 1 : 0) + (coverage > 0 ? 1 : 0);
            foreach (var (file, work) in part)
            {
                var share = (double)work.Tested / tested;
                if (timeouts > 0) share += (double)work.Timeouts / timeouts;
                if (coverage > 0) share += (double)work.CoveringTests / coverage;
                seconds.Add(file, MedianSeconds[part.Key] * share / signals);
            }
        }
        return seconds;
    }

    private Plan? TrySingleMove(Dictionary<string, double> costs)
    {
        var slow = MedianSeconds.MaxBy(pair => pair.Value);
        var fast = MedianSeconds.MinBy(pair => pair.Value);
        if (fast.Value >= TargetSeconds) return null;
        var halfGap = (slow.Value - fast.Value) / 2;
        var move = costs.Where(pair => Files[pair.Key].Part == slow.Key)
            .OrderBy(pair => Math.Abs(pair.Value - halfGap)).ThenBy(pair => pair.Key, StringComparer.Ordinal).First();
        var loads = new Dictionary<int, double>(MedianSeconds);
        loads[slow.Key] -= move.Value;
        loads[fast.Key] += move.Value;
        var peak = Math.Round(loads.Values.Max(), 3);
        return peak < TargetSeconds ? new(loads.Count, peak, new() { [move.Key] = fast.Key }) : null;
    }

    // Place expensive files first, preferring their existing owners when loads tie.
    private Plan Pack(int count, Dictionary<string, double> costs)
    {
        var loads = Enumerable.Range(1, count).ToDictionary(part => part, _ => 0d);
        var moves = new Dictionary<string, int>();
        foreach (var (file, seconds) in costs.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var owner = Files[file].Part;
            var destination = loads.MinBy(pair => (pair.Value, pair.Key != owner, pair.Key)).Key;
            loads[destination] += seconds;
            if (destination != owner) moves.Add(file, destination);
        }
        return new(count, Math.Round(loads.Values.Max(), 3), moves);
    }

    internal static string Rebalance(string original, string? nominations, MutationBalance[] balances, IReadOnlySet<string> retained)
    {
        var layout = new MutationShards(original);
        var choices = nominations == null ? [] : JsonSerializer.Deserialize<Dictionary<string, int>>(nominations, MutationShards.Json);
        if (choices == null || (nominations != null && choices.Count == 0)) throw new InvalidDataException("Expected at least one mutation plan.");
        foreach (var balance in balances)
            if (balance.Files.Keys.Any(file => !retained.Contains(file)) && choices.Remove(balance.Component))
                Console.WriteLine($"Deferring {balance.Component} shard plan: the proposal removed measured sources.");
        return Apply(layout, choices, balances, retained);
    }

    internal static string Apply(MutationShards layout, IReadOnlyDictionary<string, int> choices, MutationBalance[] balances,
        IReadOnlySet<string> retained)
    {
        var assignments = new Dictionary<string, int>();
        foreach (var (component, count) in choices)
        {
            var balance = balances.SingleOrDefault(b => b.Component == component);
            if (balance?.Proposal is not { } plan || plan.Count != count || layout.Count(component) != balance.MedianSeconds.Count)
                throw new InvalidDataException($"No matching mutation plan for {component}.");
            foreach (var (file, work) in balance.Files)
            {
                if (!retained.Contains(file) || MutationShards.Component(file) != component || layout.Owner(file) != work.Part || work.Tested <= 0)
                    throw new InvalidDataException("Mutation workload does not match the current partition.");
                assignments.Add(file, plan.Moves.GetValueOrDefault(file, work.Part));
            }
        }
        return layout.Apply(choices, assignments, retained);
    }

    internal static MutationBalance Measure(string component, int count, IEnumerable<(long Run, JsonElement Jobs)> history)
    {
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
