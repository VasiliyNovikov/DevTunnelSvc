#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
#:include GitChanges.cs
#:include QualityPolicy.cs
using System.Xml.Linq;

var lines = GitChanges.Parse("--- a/a.cs\n+++ b/a.cs\n@@ -1 +1 @@\n-old\n+new\n@@ -7,0 +8,2 @@\n+++i;\n+last\n").ToArray();
if (!lines.SequenceEqual([new GitChanges.ChangedLine(1, "old", Removed: true), new(1, "new"), new(8, "++i;"), new(9, "last")]))
    throw new InvalidDataException("Use original coordinates for deletions, destination coordinates for additions and exclude diff headers.");

var baseline = XElement.Load(Path.Combine(Repository.Root, Repository.BaselineFile));
var proposed = new XElement(baseline);
void Change(string key, int delta) => proposed.Descendants(key).Single().SetValue(Repository.Threshold(key) + delta);
Change("maxMethodSourceLines", -1);
Change("minBranchCoverage", -1);
Change("minCloneTokens", 1);
Change("validMutants", 1);
Change("mutationReportHigh", -1);
if (!QualityPolicy.Relaxed(baseline, proposed).Order(StringComparer.Ordinal).SequenceEqual(["minBranchCoverage", "minCloneTokens", "mutation"]))
    throw new InvalidDataException("Check threshold direction, exact mutation fraction and report-only values.");

foreach (var (file, line) in new[]
{
    ("test.cs", "[Ignore(\"waiting\")]"), ("sample.cs", "#pragma warning disable CA1502"),
    ("x.cs", "[ExcludeFromCodeCoverage]"), ("code.cs", "// Stryker disable once all"),
    ("test.cs", "Assert.Inconclusive(\"flaky\");"), ("sample.cs", "/* Stryker disable all */"),
    (".globalconfig", "dotnet_diagnostic.CA1502.severity = suggestion"),
    ("code.cs", "#nullable disable warnings"), ("core.csproj", "<AnalysisMode>None</AnalysisMode>"),
    ("x.props", "<AnalysisMode>Default</AnalysisMode>"),
    ("test.csproj", "<CodeAnalysisTreatWarningsAsErrors>false</CodeAnalysisTreatWarningsAsErrors>"),
    ("build.props", "<Nullable>annotations</Nullable>"),
    (".editorconfig", "dotnet_diagnostic.CA2016.severity = none"), ("x.props", "<NoWarn>CS1000</NoWarn>"),
    ("app.csproj", "<ExcludeByFile>foo</ExcludeByFile>"), ("stryker-config.json", "\"ignore-methods\": []")
})
    if (!QualityPolicy.Inspect(file) || QualityPolicy.Risk(file, line) is null)
        throw new InvalidDataException($"Missed a quality exception in {file}: {line}");
if (QualityPolicy.Risk("build.props", "<Nullable>enable</Nullable>", removed: true) is null ||
    QualityPolicy.Risk("build.props", "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", removed: true) is null ||
    QualityPolicy.Risk("tests.csproj", "<ThresholdType>line,branch</ThresholdType>", removed: true) is null ||
    QualityPolicy.Risk(".globalconfig", "dotnet_diagnostic.CA1506.severity = warning", removed: true) is null)
    throw new InvalidDataException("Removing an enabled gate must be reported.");
const string workflow = ".github/workflows/ci.yml";
const string dependencies = "needs: [test, mutation]";
foreach (var step in new[] { "run: dotnet test DevTunnelSvc.slnx", "for test in Dashboard GhosttyConnects; do",
    "if: matrix.rid != 'linux-x64'", "DEVTUNNELSVC_TEST_SSHD: '1'" })
    if (QualityPolicy.Risk(workflow, step, removed: true) is null) throw new InvalidDataException($"Lost test selection: {step}");
if (!QualityPolicy.Inspect(workflow) || QualityPolicy.Risk(workflow, "run: dotnet eng/metrics.cs", removed: true) is null ||
    QualityPolicy.Risk(workflow, "if: false") is null || QualityPolicy.Risk(workflow, "dotnet test --filter SomeTest") is null ||
    QualityPolicy.Risk(workflow, "continue-on-error: true") is null || QualityPolicy.Risk(workflow, dependencies, removed: true) is null ||
    QualityPolicy.PreservesDependencies(dependencies, [new(1, "needs: [test, policy]")]) ||
    !QualityPolicy.PreservesDependencies(dependencies, [new(1, "needs: [test, policy, mutation]")]) ||
    QualityPolicy.Risk("Directory.Build.targets", "CA1502(Method): $(maxMethodCyclomaticComplexity);", removed: true) is null)
    throw new InvalidDataException("Detect lost CI gates and analyzer wiring without blocking additional prerequisites.");
if (QualityPolicy.Risk("test.cs", "// [Ignore] is not permitted") != null ||
    QualityPolicy.Risk("build.props", "<AnalysisMode>Recommended</AnalysisMode>") != null ||
    QualityPolicy.Risk("example.cs", "var example = \"// Stryker disable once all\";") != null ||
    !QualityPolicy.AffectsViewers("DevTunnelSvc/Core/Apps/AppAccess.cs") ||
    !QualityPolicy.AffectsViewers("DevTunnelSvc/BrowserSsh/Terminal.cs") ||
    !QualityPolicy.AffectsViewers("DevTunnelSvc/Views/Workspace.axaml") ||
    !QualityPolicy.AffectsViewers("eng/BrowserFixture.cs") || QualityPolicy.AffectsViewers("README.md"))
    throw new InvalidDataException("Unexpected suppression or browser test scope.");
