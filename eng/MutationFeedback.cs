using System.Text.Json;

internal sealed record MutationFinding(string File, int Line, string Id, string Status, string Mutator, string Report);

internal static class MutationFeedback
{
    internal static IEnumerable<MutationFinding> Find(JsonElement report, MutationTarget target, IReadOnlyDictionary<string, int[]> changed,
        Func<string, string> committedSource)
    {
        foreach (var (path, file) in target.Files(report))
        {
            if (!changed.TryGetValue(path, out var lines) || lines.Length == 0) continue;
            var source = file.GetProperty("source").GetString() ?? throw new InvalidDataException($"Missing source for {path}.");
            if (!string.Equals(Normalize(source), Normalize(committedSource(path)), StringComparison.Ordinal))
                throw new InvalidDataException($"Stale mutation source for {path}. Run the full mutation gate on the committed checkout first.");

            foreach (var mutant in file.GetProperty("mutants").EnumerateArray())
            {
                var status = mutant.GetProperty("status").GetString();
                if (status is not ("Survived" or "NoCoverage")) continue;
                var location = mutant.GetProperty("location");
                int start = location.GetProperty("start").GetProperty("line").GetInt32();
                var end = location.GetProperty("end");
                // The end position is exclusive. A span ending at column 1 doesn't touch that line.
                var last = end.GetProperty("line").GetInt32() - (end.GetProperty("column").GetInt32() == 1 ? 1 : 0);
                var line = Array.Find(lines, n => n >= start && n <= last);
                if (line != 0)
                    yield return new(path, line, mutant.GetProperty("id").GetString()!, status, mutant.GetProperty("mutatorName").GetString()!, target.Name);
            }

            static string Normalize(string text) => text.ReplaceLineEndings("\n").TrimStart('\uFEFF').TrimEnd('\n');
        }
    }

    internal static string EscapePath(string path) => path.Replace("%", "%25", StringComparison.Ordinal)
        .Replace("\r", "%0D", StringComparison.Ordinal).Replace("\n", "%0A", StringComparison.Ordinal)
        .Replace(":", "%3A", StringComparison.Ordinal).Replace(",", "%2C", StringComparison.Ordinal);
}
