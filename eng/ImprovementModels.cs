using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

internal enum Role { Report, Implement, Resolve, Review }

internal sealed record ModelProfile(string Model, string ReasoningEffort, bool LongContext)
{
    internal ModelRelease Release => ModelRelease.Parse(Model) ?? throw new InvalidDataException("Invalid Copilot model ID.");
    internal string[] Arguments =>
        ["--model", Model, "--reasoning-effort", ReasoningEffort, "--context", LongContext ? "long_context" : "default"];
}

internal sealed record ModelRelease(string Vendor, string Family, Version Number)
{
    // The version appears before the family in GPT IDs and after it in Claude IDs.
    internal static ModelRelease? Parse(string id)
    {
        var match = Regex.Match(id, @"\A(?:gpt-(?<v>[0-9]+(?:\.[0-9]+)?)(?:-[a-z][a-z0-9-]*)?|claude-[a-z][a-z0-9-]*-(?<v>[0-9]+(?:\.[0-9]+)?))\z");
        if (!match.Success) return null;
        var version = match.Groups["v"];
        if (!Version.TryParse(version.Value.Contains('.') ? version.Value : version.Value + ".0", out var number))
            return null;
        return new(id.StartsWith("gpt-", StringComparison.Ordinal) ? "OpenAI" : "Anthropic",
            id.Remove(version.Index, version.Length), number);
    }
}

internal sealed class ModelProfiles
{
    internal const string FileName = "eng/model-profiles.json";
    internal const string Choices = "artifacts/audit/model-choices.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Strict)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        NewLine = "\n"
    };
    private readonly Dictionary<string, ModelProfile> profiles;
    private readonly string original;

    internal ModelProfiles(string json)
    {
        original = json;
        profiles = JsonSerializer.Deserialize<Dictionary<string, ModelProfile>>(json, Json)
            ?? throw new InvalidDataException($"Missing {FileName} profiles.");
        var roles = Enum.GetValues<Role>();
        if (profiles.Count != roles.Length) throw new InvalidDataException($"Expected exactly one profile per role in {FileName}.");
        foreach (var role in roles)
        {
            var name = Key(role);
            if (!profiles.TryGetValue(name, out var profile) || profile == null ||
                profile.Release.Vendor != (role == Role.Review ? "Anthropic" : "OpenAI") ||
                profile.ReasoningEffort is not ("none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max"))
                throw new InvalidDataException($"Invalid {name} profile in {FileName}.");
        }
    }

    private static string Key(Role role) => role.ToString().ToLowerInvariant();
    internal ModelProfile this[Role role] => profiles[Key(role)];

    internal void VerifyUpgrade(ModelProfiles proposal)
    {
        var changed = false;
        foreach (var (name, current) in profiles)
        {
            var next = proposal.profiles[name];
            if (current == next) continue;
            changed = true;
            var before = current.Release;
            var after = next.Release;
            if (next.ReasoningEffort != current.ReasoningEffort || next.LongContext != current.LongContext ||
                (before.Family == after.Family && after.Number <= before.Number))
                throw new InvalidDataException($"Only model upgrades are allowed for {name}.");
        }
        if (!changed) throw new InvalidDataException("A profile change must upgrade at least one model.");
    }

    internal void RequireAvailable(ModelCatalog catalog)
    {
        foreach (var profile in profiles.Values) catalog.Require(profile.Model);
    }

    internal void Describe(ModelCatalog catalog, string directory)
    {
        var sameFamily = profiles.ToDictionary(pair => pair.Key, pair => catalog.Latest(pair.Value));
        var evidence = new { current = profiles, sameFamily, eligible = catalog.Evidence };
        File.WriteAllText(Path.Combine(directory, "models.json"), JsonSerializer.Serialize(evidence, Json));
    }

    internal string Upgrade(ModelCatalog catalog, string? choices)
    {
        var nominations = choices == null ? [] : JsonSerializer.Deserialize<Dictionary<string, Nomination>>(choices, Json)
            ?? throw new InvalidDataException("Expected a model choice object.");
        var updated = new Dictionary<string, ModelProfile>();
        foreach (var (name, current) in profiles)
        {
            var model = catalog.Latest(current);
            if (nominations.Remove(name, out var choice))
            {
                if (choice == null || string.IsNullOrWhiteSpace(choice.Evidence))
                    throw new InvalidDataException($"Missing evidence for {name} model change.");
                var selected = catalog.Require(choice.Model);
                var baseline = current.Release;
                if (selected.Vendor != baseline.Vendor || selected.Family == baseline.Family ||
                    catalog.Latest(current with { Model = choice.Model }) != choice.Model)
                    throw new InvalidDataException($"Expected the newest eligible release of another {baseline.Vendor} family for {name}.");
                model = choice.Model;
            }
            updated.Add(name, current with { Model = model });
        }
        if (nominations.Count != 0) throw new InvalidDataException("Unknown model choice role.");
        return updated.All(pair => pair.Value == profiles[pair.Key]) ? original : JsonSerializer.Serialize(updated, Json) + "\n";
    }

    private sealed record Nomination(string Model, string Evidence);
}

internal sealed class ModelCatalog
{
    private readonly Dictionary<string, ModelRelease> releases = [];
    private readonly List<Model> eligible = [];
    internal IEnumerable<object> Evidence => eligible.Select(m => new
    {
        m.Id, m.Vendor, m.Name, m.ModelPickerCategory, m.Metadata, m.InfoMessages, m.WarningMessages
    });

    internal ModelCatalog(IEnumerable<Model> models)
    {
        foreach (var model in models)
        {
            if (ModelRelease.Parse(model.Id) is not { } release || !Eligible(model, release.Vendor)) continue;
            releases.Add(model.Id, release);
            eligible.Add(model);
        }
    }

    private static bool Eligible(Model model, string vendor)
    {
        var reported = string.Equals(model.Vendor, "Azure OpenAI", StringComparison.OrdinalIgnoreCase) ? "OpenAI" : model.Vendor;
        // Copilot advertises long context through tiered token pricing or an explicit tier list.
        var longContext = model.SupportedContextTiers?.Contains("long_context") == true || model.Billing?.TokenPrices?.LongContext != null;
        return vendor.Equals(reported, StringComparison.OrdinalIgnoreCase) && model.CustomModel == null &&
            model.Utility != true && model.Issues is not { Count: > 0 } &&
            (model.Policy == null || model.Policy.State == ModelPolicyState.Enabled) &&
            model.SupportedReasoningEfforts?.Contains("max") == true && longContext;
    }

    internal static async Task<ModelCatalog> DiscoverAsync(string token, string temp)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var home = Directory.CreateDirectory(Path.Combine(temp, "model-catalog"));
        await using var client = new CopilotClient(new CopilotClientOptions
        {
            Mode = CopilotClientMode.Empty,
            Runtime = RuntimeConnection.ForSpawnedStdio("copilot", baseDirectory: home.FullName),
            GitHub = new() { Token = token }
        });
        try
        {
            await client.StartAsync(deadline.Token);
            return new(await client.ListModelsAsync(deadline.Token));
        }
        catch (RemoteRpcException)
        {
            throw new InvalidOperationException("Copilot model discovery failed. Check runner access and CLI compatibility.");
        }
    }

    internal ModelRelease Require(string id)
    {
        if (releases.TryGetValue(id, out var release)) return release;
        if (ModelRelease.Parse(id) == null) throw new InvalidDataException("Invalid model nomination.");
        throw new InvalidDataException($"Copilot model {id} unavailable or not enabled for max reasoning and long context.");
    }

    internal string Latest(ModelProfile profile)
    {
        var current = profile.Release;
        return releases.Where(pair => pair.Value.Family == current.Family && pair.Value.Number > current.Number)
            .OrderByDescending(pair => pair.Value.Number).Select(pair => pair.Key).FirstOrDefault(profile.Model);
    }
}
