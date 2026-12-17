#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
#:include GitChanges.cs
#:include MutationShards.cs
#:include MutationTarget.cs
#:include MutationScore.cs
#:include QualityTools.cs

if (args is [] or ["--reference"] or ["--reference", _])
{
    Console.Error.WriteLine("Usage: dotnet eng/mutation-scope.cs [--reference score.json] source.cs ...");
    return 2;
}

var reference = args is ["--reference", var path, ..] ? MutationScore.Load(path) : null;
var sources = MutationTarget.Sources();
var scope = MutationTarget.Scope(reference == null ? args : args[2..], sources);
var result = QualityTools.Mutate(scope);
if (result != 0) return result;

var score = MutationScore.Measure(scope);
foreach (var (file, counts) in score.Files)
    Console.WriteLine($"{file}: {counts.Detected}/{counts.Valid} detected, {counts.Killed} killed.");
if (reference != null && score.Estimate(reference, sources) is { } estimate)
{
    var (detected, valid) = MutationScore.Baseline();
    Console.WriteLine($"Estimated full score: {estimate.Detected}/{estimate.Valid} (baseline {detected}/{valid}). Only CI verifies the gate.");
}
else Console.WriteLine("No comparable full score for this host and source inventory. Await CI.");
return score.ReportFailures();
