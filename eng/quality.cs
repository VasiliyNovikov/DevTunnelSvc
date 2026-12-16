#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

if (args is ["mutation-check"])
    return CheckMutation();

if (args is not (["coverage"] or ["mutation"]) &&
    !(args is ["mutation", var target] && Repository.Measured.Contains(target)))
{
    Console.Error.WriteLine("Usage: dotnet eng/quality.cs <coverage|mutation [component]|mutation-check>");
    return 2;
}

var root = Repository.Root;
var restore = Dotnet(root, "tool", "restore");
if (restore != 0)
    return restore;

if (args is ["coverage"]) return Coverage(root);
if (args is ["mutation", var selected]) return Mutate(selected);

foreach (var component in Repository.Measured)
{
    var result = Mutate(component);
    if (result != 0) return result;
}
return CheckMutation();

static int Coverage(string root)
{
    var output = Directory.CreateDirectory(Path.Combine(root, "artifacts", "coverage")).FullName;
    var cobertura = Path.Combine(output, "coverage.cobertura.xml");
    var crap = Path.Combine(output, "crap.json");
    File.Delete(cobertura);
    File.Delete(crap);
    var methodThreshold = Repository.Threshold("crapMethodThreshold").ToString(CultureInfo.InvariantCulture);

    var tests = Dotnet(root, "test", "DevTunnelSvc.slnx", "-c", "Release", "-p:CollectCoverage=true");
    if (tests != 0)
        return tests;

    var coverage = XDocument.Load(cobertura).Root!;
    foreach (var project in Repository.Measured)
    {
        var assembly = project == Repository.NativeHost ? "devtunnelsvc" : $"DevTunnelSvc.{project}";
        if (!coverage.Descendants("package").Any(p => (string?)p.Attribute("name") == assembly &&
            p.Descendants("line").Any(line => (int)line.Attribute("hits")! > 0)))
            throw new InvalidDataException($"Cobertura did not measure {assembly}.");
    }

    var result = Dotnet(root, "tool", "run", "dotnet-crap", "--", "analyze",
        Repository.Source, "--coverage", cobertura,
        "--threshold", methodThreshold, "--output", crap);
    if (result != 0)
        return result;

    using var report = JsonDocument.Parse(File.ReadAllBytes(crap));
    if (!report.RootElement.GetProperty("methods").EnumerateArray().Any(m => m.GetProperty("coverage").GetDouble() > 0))
        throw new InvalidDataException("CRAP analysis did not match coverage to any production method.");
    return 0;
}

static (int Detected, int Valid) MutationBaseline()
{
    var valid = Repository.Threshold("validMutants");
    return (Repository.Threshold("detectedMutants", valid), valid);
}

static int Mutate(string component)
{
    var (baselineDetected, baselineValid) = MutationBaseline();
    // Stryker accepts only whole percentages and requires high >= low >= break.
    var percent = 100L * baselineDetected / baselineValid;
    var floor = percent.ToString(CultureInfo.InvariantCulture);
    var high = Math.Max(percent, Repository.Threshold("mutationReportHigh", 100)).ToString(CultureInfo.InvariantCulture);
    var directory = Path.Combine(Repository.MutationOutput, component);
    var json = Repository.MutationReport(component);
    Directory.CreateDirectory(Path.GetDirectoryName(json)!);
    File.Delete(json);
    File.Delete(Path.ChangeExtension(json, "html"));

    // Only the combined counts determine whether the score passes.
    var process = new ProcessStartInfo("dotnet", ["tool", "run", "dotnet-stryker", "--",
        "--skip-version-check", "--project", Path.GetFileName(Repository.Project(component)), "--output", directory,
        "--break-at", "0", "--threshold-low", floor, "--threshold-high", high])
    {
        WorkingDirectory = Path.Combine(Repository.Root, "DevTunnelSvc.Tests")
    };
    if (component == "Relay")
    {
        // Stryker's Roslyn host can't load the SDK's newer Razor generator. Compile views
        // separately, without waiting for the Razor server's idle timeout during analysis.
        process.Environment["UseRazorSourceGenerator"] = "false";
        process.Environment["UseRazorBuildServer"] = "false";
    }
    return Process.Run(process).ExitCode;
}

static int CheckMutation()
{
    var (baselineDetected, baselineValid) = MutationBaseline();
    int detected = 0, valid = 0;
    foreach (var component in Repository.Measured)
    {
        var json = Repository.MutationReport(component);
        if (new FileInfo(Path.ChangeExtension(json, "html")).Length == 0)
            throw new InvalidDataException($"Empty mutation report for {component}.");
        var counts = CountMutants(json);
        detected += counts.Detected;
        valid += counts.Valid;
    }
    if ((long)detected * baselineValid < (long)baselineDetected * valid)
    {
        Console.Error.WriteLine($"Detected {detected}/{valid} valid mutants, below the {baselineDetected}/{baselineValid} baseline.");
        return 1;
    }
    Console.WriteLine($"Detected {detected}/{valid} valid mutants (baseline {baselineDetected}/{baselineValid}).");
    return 0;
}

static (int Detected, int Valid) CountMutants(string json)
{
    using var report = JsonDocument.Parse(File.ReadAllBytes(json));
    int totalKilled = 0, detected = 0, valid = 0;
    foreach (var file in report.RootElement.GetProperty("files").EnumerateObject())
    {
        var statuses = file.Value.GetProperty("mutants").EnumerateArray()
            .Select(m => m.GetProperty("status").GetString()).ToArray();
        if (statuses.Any(s => s is not ("Killed" or "Survived" or "NoCoverage" or "Timeout" or "Ignored" or "CompileError" or "RuntimeError")))
            throw new InvalidDataException($"Unrecognized mutant status in {file.Name}.");
        var killed = statuses.Count(s => s == "Killed");
        var found = killed + statuses.Count(s => s == "Timeout");
        var fileValid = found + statuses.Count(s => s is "Survived" or "NoCoverage");
        if (fileValid > 0 && killed == 0)
            throw new InvalidDataException($"No mutant was killed in {file.Name}.");
        totalKilled += killed;
        detected += found;
        valid += fileValid;
    }

    if (totalKilled == 0)
        throw new InvalidDataException($"No production mutant was killed in {json}; check mutation scope and test discovery.");
    return (detected, valid);
}

static int Dotnet(string directory, params string[] arguments) =>
    Process.Run(new ProcessStartInfo("dotnet", arguments) { WorkingDirectory = directory }).ExitCode;
