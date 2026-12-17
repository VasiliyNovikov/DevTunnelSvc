using System.Diagnostics;
using System.Globalization;

internal static class QualityTools
{
    internal static int Dotnet(params string[] arguments) =>
        Process.Run(new ProcessStartInfo("dotnet", arguments) { WorkingDirectory = Repository.Root }).ExitCode;

    internal static int Mutate(IEnumerable<MutationTarget> targets)
    {
        var restore = Dotnet("tool", "restore");
        if (restore != 0) return restore;
        foreach (var target in targets)
        {
            var result = RunStryker(target);
            if (result != 0) return result;
        }
        return 0;
    }

    private static int RunStryker(MutationTarget target)
    {
        var (baselineDetected, baselineValid) = MutationScore.Baseline();
        // Stryker accepts only whole percentages and requires high >= low >= break.
        var percent = 100L * baselineDetected / baselineValid;
        var floor = percent.ToString(CultureInfo.InvariantCulture);
        var high = Math.Max(percent, Repository.Threshold("mutationReportHigh", 100)).ToString(CultureInfo.InvariantCulture);
        var directory = Path.Combine(Repository.MutationOutput, target.Name);
        var json = target.Report;
        Directory.CreateDirectory(Path.GetDirectoryName(json)!);
        File.Delete(json);
        File.Delete(Path.ChangeExtension(json, "html"));

        // Only the combined counts determine whether the score passes.
        var process = new ProcessStartInfo("dotnet", ["tool", "run", "dotnet-stryker", "--",
            "--skip-version-check", "--project", Path.GetFileName(Repository.Project(target.Component)), "--output", directory,
            "--break-at", "0", "--threshold-low", floor, "--threshold-high", high])
        {
            WorkingDirectory = Path.Combine(Repository.Root, "DevTunnelSvc.Tests")
        };
        foreach (var file in target.Filters())
        {
            process.ArgumentList.Add("--mutate");
            process.ArgumentList.Add(file);
        }
        if (target.Component == "Relay")
        {
            // Stryker's Roslyn host can't load the SDK's newer Razor generator. Compile views
            // separately, without waiting for the Razor server's idle timeout during analysis.
            process.Environment["UseRazorSourceGenerator"] = "false";
            process.Environment["UseRazorBuildServer"] = "false";
        }
        return Process.Run(process).ExitCode;
    }
}
