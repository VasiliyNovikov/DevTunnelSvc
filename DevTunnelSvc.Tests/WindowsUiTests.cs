#if WINDOWS
using System.Diagnostics;
using DevTunnelSvc.Platform;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed class WindowsUiTests
{
    [TestMethod]
    public void NotificationIconKeepsItsExistingExplorerIdentity()
    {
        Assert.AreEqual(new Guid("0aeb5ef0-dd37-ced9-919e-610bd2a125aa"),
            ShellIconData.Identity(@"C:\Apps\DevTunnelSvc\devtunnelsvc.exe", "DevTunnelSvc"));
    }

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
