using System.Text.Json;

internal static class MutationRepair
{
    internal static void RequireIsolatedFailure(JsonElement pages)
    {
        var failed = pages.EnumerateArray().SelectMany(page => page.GetProperty("jobs").EnumerateArray())
            .Where(job => job.GetProperty("conclusion").GetString() is not (null or "success" or "skipped")).ToArray();
        if (failed is not [var job] || job.GetProperty("conclusion").GetString() != "failure")
            throw new InvalidDataException("Only an isolated mutation failure can be sent back for repair.");
        var steps = job.GetProperty("steps").EnumerateArray()
            .Where(step => step.GetProperty("conclusion").GetString() is not ("success" or "skipped")).ToArray();
        if (steps is not [var gate] || gate.GetProperty("name").GetString() != "Check the combined mutation score" ||
            gate.GetProperty("conclusion").GetString() != "failure")
            throw new InvalidDataException("The failure was not confined to the mutation score gate.");
    }

    internal static string Findings(string directory, string parent, string candidate)
    {
        var changes = JsonElement.Parse(File.ReadAllBytes(Path.Combine(directory, "changed-lines.json")));
        if (changes.GetProperty("base").GetString() != parent || changes.GetProperty("head").GetString() != candidate)
            throw new InvalidDataException("Mutation feedback does not match the rejected candidate.");
        var score = MutationScore.Load(Path.Combine(directory, MutationScore.FileName));
        if (score.Host != "Linux" || score.Failures.Count == 0)
            throw new InvalidDataException("Missing evidence of a failed Linux mutation gate.");
        return $"CI mutation gate rejected {candidate}. Detected {score.Total.Detected}/{score.Total.Valid} valid mutants.\n" +
            string.Join('\n', score.Failures);
    }
}
