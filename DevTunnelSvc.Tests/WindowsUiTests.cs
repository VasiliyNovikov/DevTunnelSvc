#if WINDOWS
using System.Diagnostics;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed class WindowsUiTests
{
    [TestMethod]
    public async Task IsolatedTrayExercisesRealWindowsAndNeverControlsTheInstalledService()
    {
        // WinUI has one Application per process and needs the executable's activation manifest,
        // not vstest's. The same fixture is interactive when started without --test.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DevTunnelSvc.slnx"))) root = root.Parent;
        Assert.IsNotNull(root);
        var driver = Path.Combine(root.FullName, "eng", "demo.cs");
        var result = await Process.RunAndCaptureTextAsync(new ProcessStartInfo("dotnet", new[] { driver, "--test" })
        {
            WorkingDirectory = root.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        Assert.AreEqual(0, result.ExitStatus.ExitCode, result.StandardOutput + result.StandardError);
        Assert.Contains("Isolated WinUI tray passed.", result.StandardOutput);
    }
}
#endif
