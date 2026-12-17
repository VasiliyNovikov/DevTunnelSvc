using System.Text.Json;

internal sealed class MutationShards
{
    internal const string FileName = "eng/mutation-shards.json";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Strict) { WriteIndented = true, NewLine = "\n" };
    internal static readonly string[] Components = ["Core", "Relay"];
    private static readonly Lazy<Dictionary<string, string[]>> sources = new(() => Components.ToDictionary(component => component,
        component => GitChanges.Git("-C", Path.Combine("DevTunnelSvc", component), "ls-files", "-z", "--", "*.cs")
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)));
    private sealed record Layout(Dictionary<string, int> Counts, Dictionary<string, int> Files);
    private readonly Layout layout;
    private readonly string original;

    internal static IEnumerable<string> Sources(string component) => sources.Value[component];

    internal static MutationShards Load()
    {
        var current = new MutationShards(File.ReadAllText(Path.Combine(Repository.Root, FileName)));
        var missing = current.layout.Files.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var (component, files) in sources.Value)
        {
            var paths = files.Select(file => $"DevTunnelSvc/{component}/{file}").ToArray();
            missing.ExceptWith(paths);
            if (paths.Select(current.Owner).Distinct().Count() != current.Count(component))
                throw new InvalidDataException($"Every {component} mutation shard must own a tracked source.");
        }
        if (missing.Count != 0)
            Console.Error.WriteLine($"Inactive overrides in {FileName}: {string.Join(", ", missing)}");
        return current;
    }

    internal int Count(string component) => layout.Counts.GetValueOrDefault(component);

    internal MutationShards(string json)
    {
        original = json;
        layout = JsonSerializer.Deserialize<Layout>(json, Json)
            ?? throw new InvalidDataException($"Missing mutation layout in {FileName}.");
        if (layout.Counts.Count != Components.Length || Components.Any(c => Count(c) < 1) ||
            Repository.Measured.Sum(c => Math.Max(1L, Count(c))) > 256)
            throw new InvalidDataException($"Expected positive shard counts for Core and Relay within the Actions matrix limit in {FileName}.");
        foreach (var (file, part) in layout.Files)
        {
            var count = Count(Component(file));
            if (part < 1 || part > count || part == DefaultPart(file, count))
                throw new InvalidDataException($"Invalid or redundant shard assignment for {file}.");
        }
    }

    internal static string Component(string file)
    {
        var parts = file.Split('/');
        if (parts is not ["DevTunnelSvc", var component, _, ..] || !Components.Contains(component) ||
            !file.EndsWith(".cs", StringComparison.Ordinal) || file.Contains('\\') || parts.Any(p => p.Length == 0 || p.StartsWith('.')))
            throw new InvalidDataException("Expected a source path in a sharded component.");
        return component;
    }

    // A directory whose original partition was retired falls back to the last remaining part.
    private static int DefaultPart(string file, int count) => Math.Min(count, file.Split('/') switch
    {
        ["DevTunnelSvc", "Core", "Apps" or "Auth", ..] => 2,
        ["DevTunnelSvc", "Core", "Service" or "Tunnels", ..] => 3,
        ["DevTunnelSvc", "Core", "Relay" or "Updates", ..] => 4,
        ["DevTunnelSvc", "Core", ..] or ["DevTunnelSvc", "Relay", "Browser", ..] => 1,
        ["DevTunnelSvc", "Relay", ..] => 2,
        _ => throw new InvalidDataException("No mutation partition for this file.")
    });

    internal int Owner(string file) => layout.Files.TryGetValue(file, out var part) ? part : DefaultPart(file, Count(Component(file)));

    internal IEnumerable<string> Overrides => layout.Files.Keys;

    internal string Apply(IReadOnlyDictionary<string, int> counts, IReadOnlyDictionary<string, int> assignments, IReadOnlySet<string> retained)
    {
        if (counts.Count == 0 && Overrides.All(retained.Contains)) return original;
        var updated = new Layout(new(layout.Counts), []);
        foreach (var (component, count) in counts) updated.Counts[component] = count;
        foreach (var file in Overrides.Where(retained.Contains).Union(assignments.Keys).Order(StringComparer.Ordinal))
        {
            var count = updated.Counts[Component(file)];
            var destination = assignments.TryGetValue(file, out var part) ? part : Math.Min(count, layout.Files[file]);
            if (destination != DefaultPart(file, count)) updated.Files.Add(file, destination);
        }
        return JsonSerializer.Serialize(updated, Json) + "\n";
    }
}
