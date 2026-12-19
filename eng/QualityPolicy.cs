using System.Text.RegularExpressions;
using System.Xml.Linq;

internal static class QualityPolicy
{
    internal static bool Inspect(string path) => Path.GetExtension(path) is
        ".cs" or ".csproj" or ".props" or ".targets" or ".editorconfig" or ".globalconfig" or ".runsettings" ||
        path.EndsWith("stryker-config.json", StringComparison.Ordinal) || path == ".github/workflows/ci.yml";

    internal static string? Risk(string path, string text, bool removed = false)
    {
        var line = text.TrimStart();
        if (path == ".github/workflows/ci.yml")
        {
            if (removed && Matches(@"^(test|mutation|policy|needs|if|DEVTUNNELSVC_TEST_SSHD):|^-\s*\{\s*os:|^for test in\b|\bdotnet\s+(test\b|build\b|eng/[\w-]+\.cs\b|format\b.*--verify-no-changes)"))
                return "changed CI gate";
            if (!removed && Matches(@"^continue-on-error:\s*(?!false\b)\S|\|\|\s*true\b|^if:\s*(\$\{\{\s*)?false\b"))
                return "ignored CI failure";
            if (!removed && Matches(@"(?:^|\s)--filter\b")) return "test selection";
            return null;
        }
        if (path.EndsWith(".cs", StringComparison.Ordinal))
        {
            if (removed) return null;
            if (Matches(@"^#\s*(pragma\s+warning\s+disable|nullable\s+disable)\b|^\[.*\b(?:Unconditional)?SuppressMessage(?:Attribute)?\b"))
                return "analyzer suppression";
            if (Matches(@"^\[.*\bIgnore(?:Attribute)?\b|^(?!//).*(?:^|[\s;{])Assert\.Inconclusive\s*\(")) return "ignored test";
            if (Matches(@"^\[.*\bExcludeFromCodeCoverage(?:Attribute)?\b|(?:^|\s)(?://|/\*|\*)\s*Stryker\s+disable\b")) return "test exclusion";
            return null;
        }
        if (removed)
            return Matches(@"^dotnet_.*\.severity\s*=\s*(error|warning)\b|<(Nullable|(?:CodeAnalysis)?TreatWarningsAsErrors|EnableNETAnalyzers|AnalysisMode|Threshold\w*|RunAnalyzers\w*)\b|CA15(01|02|05|06)\(|<AdditionalFiles\b.*_MetricsConfig")
                ? "changed gate configuration" : null;
        if (Matches(@"^dotnet_.*\.severity\s*=\s*(none|silent|suggestion|default)\b|<(NoWarn|WarningsNotAsErrors)\b")
            || Matches(@"<(EnableNETAnalyzers|(?:CodeAnalysis)?TreatWarningsAsErrors|RunAnalyzers\w*)\b[^>]*>\s*false")
            || Matches(@"<Nullable\b[^>]*>\s*(disable|annotations)|<AnalysisMode\w*\b[^>]*>(?!\s*(Recommended|All)\s*<)"))
            return "disabled diagnostic";
        else if (Matches("""<(Exclude|ExcludeByFile|ExcludeByAttribute|Compile\s+Remove)\b|"(mutate|ignore-methods|ignore-mutations|excluded-linq-expressions)"\s*:"""))
            return "test or measurement exclusion";
        return null;

        bool Matches(string pattern) => Regex.IsMatch(line, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    internal static bool PreservesDependencies(string original, IEnumerable<GitChanges.ChangedLine> changes)
    {
        const string needs = "needs:";
        static string[] Jobs(string line) => line.TrimStart()[needs.Length..].Split([',', ' ', '[', ']'], StringSplitOptions.RemoveEmptyEntries);
        return original.TrimStart().StartsWith(needs, StringComparison.Ordinal) && changes.Any(line =>
            !line.Removed && line.Text.TrimStart().StartsWith(needs, StringComparison.Ordinal) &&
            !Jobs(original).Except(Jobs(line.Text), StringComparer.Ordinal).Any());
    }

    internal static IEnumerable<string> Relaxed(XElement before, XElement after)
    {
        foreach (var name in new[] { "minLineCoverage", "minBranchCoverage", "minMethodMaintainabilityIndex" })
            if (Value(after, name) < Value(before, name)) yield return name;
        foreach (var name in new[] { "maxClassCoupling", "maxTypeDepthOfInheritance", "maxMethodCyclomaticComplexity",
                     "maxMethodSourceLines", "maxMethodExecutableLines", "crapMethodThreshold", "minCloneTokens" })
            if (Value(after, name) > Value(before, name)) yield return name;
        if (Value(after, "detectedMutants") * Value(before, "validMutants") < Value(before, "detectedMutants") * Value(after, "validMutants"))
            yield return "mutation";

        static long Value(XElement xml, string name) => (int)xml.Descendants(name).Single();
    }

    // Browser fixtures use the real hosted-app server, core relay client and helpers across partial test classes.
    internal static bool AffectsViewers(string path) => path.StartsWith("DevTunnelSvc/Relay", StringComparison.Ordinal)
        || path.StartsWith("DevTunnelSvc/BrowserSsh/", StringComparison.Ordinal)
        || path.StartsWith("DevTunnelSvc/Views/", StringComparison.Ordinal)
        || path.StartsWith("DevTunnelSvc/Core/", StringComparison.Ordinal)
        || path.StartsWith("DevTunnelSvc.Tests/", StringComparison.Ordinal)
        || path is "DevTunnelSvc.slnx" or "DevTunnelSvc/.globalconfig" or ".editorconfig" or Repository.BaselineFile
            or "Directory.Packages.props" or "Directory.Build.props" or "Directory.Solution.props"
            or "DevTunnelSvc/Directory.Build.props" or "DevTunnelSvc/Directory.Build.targets" or "eng/relay-assets.cs" or "eng/BrowserFixture.cs" or "eng/Repository.cs"
            or ".github/workflows/ci.yml" or ".github/workflows/relay.yml";
}
