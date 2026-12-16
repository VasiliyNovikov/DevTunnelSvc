#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
using System.Diagnostics;
using System.Text.Json;

var fixture = Directory.CreateTempSubdirectory("devtunnel-mutation-");
try
{
    var eng = fixture.CreateSubdirectory("eng");
    foreach (var file in new[] { "Repository.cs", "quality.cs" })
        File.Copy(Path.Combine(Repository.Root, "eng", file), Path.Combine(eng.FullName, file));
    File.WriteAllText(Path.Combine(fixture.FullName, Repository.BaselineFile), """
        <Project><PropertyGroup><detectedMutants>4</detectedMutants><validMutants>5</validMutants></PropertyGroup></Project>
        """);

    foreach (var component in Repository.Measured)
    {
        var path = JsonPath(component);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(Path.ChangeExtension(path, "html"), "<html></html>");
        WriteReport(component, "Killed", "Timeout");
    }

    WriteReport("Core", "Killed", "Timeout", "Survived", "NoCoverage");
    Check(success: true, "A component below the threshold must pass when the aggregate meets it exactly.");
    WriteReport("Core", "Killed", "Timeout", "Survived", "NoCoverage", "Survived");
    Check(success: false, "Average component percentages would pass, but the aggregate is only 8/11.");
    File.WriteAllText(JsonPath("Core"), """
        {"files":{"covered":{"mutants":[{"status":"Killed"}]},"missed":{"mutants":[{"status":"Timeout"}]}}}
        """);
    Check(success: false, "A timeout alone cannot satisfy the per-file kill requirement.");
    File.Delete(JsonPath("Core"));
    Check(success: false, "A missing component must fail even when all the other reports are perfect.");

    string JsonPath(string component) =>
        Path.Combine(fixture.FullName, "artifacts", "mutation", component, "reports", "mutation-report.json");

    void WriteReport(string component, params string[] statuses)
    {
        var mutants = statuses.Select(status => new { status });
        File.WriteAllText(JsonPath(component), JsonSerializer.Serialize(new { files = new { example = new { mutants } } }));
    }

    void Check(bool success, string message)
    {
        var result = Process.RunAndCaptureText(new ProcessStartInfo("dotnet", [Path.Combine(eng.FullName, "quality.cs"), "mutation-check"])
        {
            WorkingDirectory = fixture.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if ((result.ExitStatus.ExitCode == 0) != success)
            throw new InvalidDataException($"{message} {result.StandardOutput}{result.StandardError}");
    }
}
finally { fixture.Delete(true); }
