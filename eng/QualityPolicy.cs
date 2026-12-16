using System.Text.RegularExpressions;
using System.Xml.Linq;

internal static class QualityPolicy
{
    internal static bool Inspect(string path) => Path.GetExtension(path) is
        ".cs" or ".csproj" or ".props" or ".targets" or ".editorconfig" or ".globalconfig" or ".runsettings" ||
        path.EndsWith("stryker-config.json", StringComparison.Ordinal);

    internal static string? Risk(string path, string text, bool removed = false)
    {
        var line = text.TrimStart();
        if (removed)
            return Matches(@"^dotnet_.*\.severity\s*=\s*(error|warning)\b|<(TreatWarningsAsErrors|EnableNETAnalyzers|AnalysisMode|Threshold\w*|RunAnalyzers\w*)\b")
                ? "changed gate configuration" : null;
        if (path.EndsWith(".cs", StringComparison.Ordinal))
        {
            if (Matches(@"^#\s*pragma\s+warning\s+disable\b|^\[.*\b(?:Unconditional)?SuppressMessage(?:Attribute)?\b"))
                return "analyzer suppression";
            if (Matches(@"^\[.*\bIgnore(?:Attribute)?\b|^(?!//).*(?:^|[\s;{])Assert\.Inconclusive\s*\(")) return "ignored test";
            if (Matches(@"^\[.*\bExcludeFromCodeCoverage(?:Attribute)?\b|(?:^|\s)(?://|/\*|\*)\s*Stryker\s+disable\b")) return "test exclusion";
        }
        else if (Matches(@"^dotnet_.*\.severity\s*=\s*(none|silent|suggestion|default)\b|<(NoWarn|WarningsNotAsErrors)\b|<(EnableNETAnalyzers|TreatWarningsAsErrors|RunAnalyzers\w*)>\s*false"))
            return "disabled diagnostic";
        else if (Matches("""<(Exclude|ExcludeByFile|ExcludeByAttribute|Compile\s+Remove)\b|"(mutate|ignore-methods|ignore-mutations|excluded-linq-expressions)"\s*:"""))
            return "test or measurement exclusion";
        return null;

        bool Matches(string pattern) => Regex.IsMatch(line, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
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

    internal static bool AffectsViewers(string path) => path.StartsWith("DevTunnelSvc/Relay", StringComparison.Ordinal)
        || path.StartsWith("DevTunnelSvc/BrowserSsh/", StringComparison.Ordinal)
        || path.StartsWith("DevTunnelSvc/Core/Relay/", StringComparison.Ordinal)
        || path is "DevTunnelSvc/Core/Apps/Ed25519ClientKey.cs" or "DevTunnelSvc.Tests/RelayBrowserTests.cs"
            or "DevTunnelSvc.Tests/LoopbackRelay.cs" or "DevTunnelSvc.Tests/BrowserAccessTests.cs" or "DevTunnelSvc.Tests/SshRelayTests.cs"
            or "DevTunnelSvc.Tests/RelayVaultTests.cs" or "DevTunnelSvc.Tests/TestPorts.cs" or "DevTunnelSvc.slnx"
            or "DevTunnelSvc.Tests/RelayTests.cs" or "DevTunnelSvc/.globalconfig" or ".editorconfig" or Repository.BaselineFile
            or "DevTunnelSvc.Tests/DevTunnelSvc.Tests.csproj" or "Directory.Packages.props" or "Directory.Build.props"
            or "DevTunnelSvc/Directory.Build.props" or "DevTunnelSvc/Directory.Build.targets" or "eng/relay-assets.cs"
            or ".github/workflows/ci.yml" or ".github/workflows/relay.yml";
}
