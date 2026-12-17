#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
#:include GitChanges.cs
#:include MutationShards.cs
#:include MutationTarget.cs
#:include MutationScore.cs
#:include QualityTools.cs
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

if (args is ["mutation-matrix"])
{
    var components = JsonSerializer.Serialize(MutationTarget.All(sharded: true).Select(target => target.Name));
    if (Environment.GetEnvironmentVariable("GITHUB_OUTPUT") is { } output)
        File.AppendAllText(output, $"components={components}\n");
    Console.WriteLine(components);
    return 0;
}

if (args is ["mutation-check"] or ["mutation-check", "--sharded"])
    return CheckMutation(sharded: args.Length == 2);

var selected = args is ["mutation", var name]
    ? MutationTarget.All(sharded: false).Concat(MutationTarget.All(sharded: true)).FirstOrDefault(target => target.Name == name)
    : null;
if (args is not (["coverage"] or ["mutation"]) && selected is null)
{
    Console.Error.WriteLine("Usage: dotnet eng/quality.cs <coverage|mutation [component-or-shard]|mutation-matrix|mutation-check [--sharded]>");
    return 2;
}

if (args is ["coverage"]) return Coverage(Repository.Root);
if (selected is not null) return QualityTools.Mutate([selected]);
var result = QualityTools.Mutate(MutationTarget.All(sharded: false));
return result == 0 ? CheckMutation(sharded: false) : result;

static int Coverage(string root)
{
    var restore = QualityTools.Dotnet("tool", "restore");
    if (restore != 0) return restore;
    var output = Directory.CreateDirectory(Path.Combine(root, "artifacts", "coverage")).FullName;
    var cobertura = Path.Combine(output, "coverage.cobertura.xml");
    var crap = Path.Combine(output, "crap.json");
    File.Delete(cobertura);
    File.Delete(crap);
    var methodThreshold = Repository.Threshold("crapMethodThreshold").ToString(CultureInfo.InvariantCulture);

    var tests = QualityTools.Dotnet("test", "DevTunnelSvc.slnx", "-c", "Release", "-p:CollectCoverage=true");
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

    var result = QualityTools.Dotnet("tool", "run", "dotnet-crap", "--", "analyze",
        Repository.Source, "--coverage", cobertura,
        "--threshold", methodThreshold, "--output", crap);
    if (result != 0)
        return result;

    using var report = JsonDocument.Parse(File.ReadAllBytes(crap));
    if (!report.RootElement.GetProperty("methods").EnumerateArray().Any(m => m.GetProperty("coverage").GetDouble() > 0))
        throw new InvalidDataException("CRAP analysis did not match coverage to any production method.");
    return 0;
}

static int CheckMutation(bool sharded)
{
    var output = Path.Combine(Repository.MutationOutput, MutationScore.FileName);
    if (sharded) File.Delete(output);
    var (baselineDetected, baselineValid) = MutationScore.Baseline();
    var score = MutationScore.Measure(MutationTarget.All(sharded));
    var (detected, valid) = score.Total;
    if ((long)detected * baselineValid < (long)baselineDetected * valid)
        score.Failures.Add($"Detected {detected}/{valid} valid mutants, below the {baselineDetected}/{baselineValid} baseline.");
    if (sharded) File.WriteAllText(output, JsonSerializer.Serialize(score, MutationShards.Json));
    if (score.Failures.Count == 0)
        Console.WriteLine($"Detected {detected}/{valid} valid mutants (baseline {baselineDetected}/{baselineValid}).");
    return score.ReportFailures();
}
