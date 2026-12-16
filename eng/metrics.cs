#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
#:include ArgumentNames.cs
#:package Microsoft.CodeAnalysis.AnalyzerUtilities
#:package Microsoft.CodeAnalysis.CSharp.Workspaces
#:package Microsoft.CodeAnalysis.Workspaces.MSBuild
using System.Diagnostics;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeMetrics;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;

var report = Repository.ReportPath("metrics");
File.Delete(report);
var maxSourceLines = Repository.Threshold("maxMethodSourceLines");
var maxExecutableLines = Repository.Threshold("maxMethodExecutableLines");

// Also enforce the four SDK analyzer thresholds when this check runs outside CI.
using var workspace = MSBuildWorkspace.Create(new Dictionary<string, string> { ["Configuration"] = "Release" });
foreach (var projectFile in Repository.Measured.Append("BrowserSsh").Select(Repository.Project))
{
    if (workspace.CurrentSolution.Projects.Any(p => p.FilePath == projectFile)) continue;
    var build = await Process.RunAsync("dotnet", ["build", projectFile, "-c", "Release"]);
    if (build.ExitCode != 0) return build.ExitCode;
    await workspace.OpenProjectAsync(projectFile);
}
var symbols = new List<CodeAnalysisMetricData>();
var ambiguous = new List<string>();
foreach (var project in workspace.CurrentSolution.Projects) symbols.AddRange(await MeasureAsync(project, ambiguous));
var failuresToLoad = workspace.Diagnostics.Where(d => d.Kind == WorkspaceDiagnosticKind.Failure).Select(d => d.Message).ToArray();
if (failuresToLoad.Length != 0) throw new InvalidDataException(string.Join(Environment.NewLine, failuresToLoad));
var types = symbols.Where(m => m.Symbol is INamedTypeSymbol)
    .Select(m => new { Name = m.Symbol.ToDisplayString(), Coupling = m.CoupledNamedTypes.Count, m.DepthOfInheritance }).ToArray();
var methods = symbols.Where(m => m.Symbol is IMethodSymbol)
    .Select(m => new { Name = m.Symbol.ToDisplayString(), m.CyclomaticComplexity, m.MaintainabilityIndex, m.SourceLines, m.ExecutableLines }).ToArray();
if (types.Length == 0 || methods.Length == 0)
    throw new InvalidDataException("No production types or methods were measured.");

File.WriteAllBytes(report, JsonSerializer.SerializeToUtf8Bytes(new { types, methods }, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"Measured {types.Length} types and {methods.Length} methods. See {report}.");
var failures = methods.Where(m => m.SourceLines > maxSourceLines || m.ExecutableLines > maxExecutableLines).ToArray();
foreach (var method in failures)
    Console.Error.WriteLine($"{method.Name}: {method.SourceLines}/{maxSourceLines} source lines, {method.ExecutableLines}/{maxExecutableLines} executable lines.");
foreach (var diagnostic in ambiguous) Console.Error.WriteLine(diagnostic);
return failures.Length == 0 && ambiguous.Count == 0 ? 0 : 1;

static async Task<CodeAnalysisMetricData[]> MeasureAsync(Project project, List<string> ambiguous)
{
    var compilation = await project.GetCompilationAsync() ?? throw new InvalidDataException($"No compilation for {project.Name}.");
    var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
    if (errors.Length != 0) throw new InvalidDataException(string.Join(Environment.NewLine, errors.Select(d => d.ToString())));
    var sources = project.Documents.Select(d => d.FilePath).ToHashSet(StringComparer.Ordinal);
    // The XAML compiler adds its generated files as ordinary MSBuildWorkspace documents.
    var obj = Path.Combine(Path.GetDirectoryName(project.FilePath!)!, "obj") + Path.DirectorySeparatorChar;
    bool IsXamlOutput(SyntaxTree tree) => tree.FilePath.StartsWith(obj, StringComparison.OrdinalIgnoreCase) &&
        (tree.FilePath.EndsWith(".g.cs", StringComparison.Ordinal) || tree.FilePath.EndsWith(".g.i.cs", StringComparison.Ordinal));
    var handwritten = compilation.SyntaxTrees.Where(t => sources.Contains(t.FilePath) && !IsXamlOutput(t) &&
        compilation.Options.SyntaxTreeOptionsProvider?.IsGenerated(t, CancellationToken.None) != GeneratedKind.MarkedGenerated).ToHashSet();
    foreach (var source in handwritten) ambiguous.AddRange(ArgumentNames.Check(compilation.GetSemanticModel(source)));
    var tree = await CodeAnalysisMetricData.ComputeAsync(new CodeMetricsAnalysisContext(compilation, CancellationToken.None));
    return Walk(tree).Where(m => !m.Symbol.IsImplicitlyDeclared && m.Symbol.DeclaringSyntaxReferences.Any(r => handwritten.Contains(r.SyntaxTree) &&
        // A primary constructor's reported source span is the entire type.
        !(m.Symbol is IMethodSymbol && r.GetSyntax() is TypeDeclarationSyntax))).ToArray();
}

static IEnumerable<CodeAnalysisMetricData> Walk(CodeAnalysisMetricData node)
{
    yield return node;
    foreach (var descendant in node.Children.SelectMany(Walk))
        yield return descendant;
}
