using System.Text.Json;

internal sealed class MutationShards
{
    internal const string FileName = "eng/mutation-shards.json";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Strict) { WriteIndented = true, NewLine = "\n" };
    private readonly Dictionary<string, int> overrides;

    internal static int Count(string component) => component switch { "Core" => 4, "Relay" => 2, _ => 1 };

    internal MutationShards(string json)
    {
        overrides = JsonSerializer.Deserialize<Dictionary<string, int>>(json, Json)
            ?? throw new InvalidDataException($"Expected a file-to-shard map in {FileName}.");
        foreach (var (file, part) in overrides)
        {
            if (part < 1 || part > Count(Component(file)) || part == DefaultPart(file))
                throw new InvalidDataException($"Invalid or redundant shard assignment for {file}.");
        }
    }

    internal static string Component(string file)
    {
        var parts = file.Split('/');
        if (parts is not ["DevTunnelSvc", var component, _, ..] || Count(component) == 1 ||
            !file.EndsWith(".cs", StringComparison.Ordinal) || file.Contains('\\') || parts.Any(p => p.Length == 0 || p.StartsWith('.')))
            throw new InvalidDataException("Expected a source path in a sharded component.");
        return component;
    }

    // New files stay in their directory's partition unless explicitly moved.
    private static int DefaultPart(string file) => file.Split('/') switch
    {
        ["DevTunnelSvc", "Core", "Apps" or "Auth", ..] => 2,
        ["DevTunnelSvc", "Core", "Service" or "Tunnels", ..] => 3,
        ["DevTunnelSvc", "Core", "Relay" or "Updates", ..] => 4,
        ["DevTunnelSvc", "Core", ..] or ["DevTunnelSvc", "Relay", "Browser", ..] => 1,
        ["DevTunnelSvc", "Relay", ..] => 2,
        _ => throw new InvalidDataException("No mutation partition for this file.")
    };

    internal int Owner(string file) => overrides.TryGetValue(file, out var part) ? part : DefaultPart(file);

    internal IEnumerable<string> Changes(MutationShards next) =>
        overrides.Keys.Union(next.overrides.Keys).Where(file => Owner(file) != next.Owner(file));

    internal string Move(IReadOnlyDictionary<string, int> moves)
    {
        var updated = new SortedDictionary<string, int>(overrides, StringComparer.Ordinal);
        foreach (var (file, destination) in moves)
        {
            if (destination == DefaultPart(file)) updated.Remove(file);
            else updated[file] = destination;
        }
        return JsonSerializer.Serialize(updated, Json) + "\n";
    }
}
