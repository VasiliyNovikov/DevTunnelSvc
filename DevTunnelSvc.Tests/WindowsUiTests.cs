using System.Diagnostics;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed class WindowsUiTests
{
    [TestMethod]
    public void CleanupWaitsForThePrivateWindowsImageToBeReleased()
    {
        var root = Directory.CreateTempSubdirectory("devtunnel-worker-image-");
        try
        {
            var worker = UpdateWorkerTests.WorkerPath(root);
            using var held = new FileStream(worker, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            UpdateWorker.CleanUp(worker, true, new AppLog(root.FullName, "update", Assert.Fail), _ => held.Dispose());
            Assert.IsEmpty(root.GetDirectories());
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void LoginUsesTheRegisteredHttpsHandlerAndSystemClipboard()
    {
        var desktop = new WindowsPlatform().Desktop;
        var page = new Uri("https://github.com/login/device");
        var launcher = desktop.Browser(page);
        Assert.IsNotNull(launcher);
        Assert.IsTrue(launcher.UseShellExecute);
        Assert.AreEqual(page.AbsoluteUri, launcher.FileName);
        Assert.IsEmpty(launcher.ArgumentList);
        Assert.AreEqual(Path.Combine(Environment.SystemDirectory, "clip.exe"), desktop.ClipboardWriters().Single().FileName);
    }

    [TestMethod]
    public async Task StartupUsesTheSignedInSessionAndWorkersSurviveIt()
    {
        const string exe = @"C:\User Programs\devtunnelsvc.exe";
        var registration = "";
        WindowsPlatform.RegisterStartup(exe, false, null, (name, value) => registration = $"{name}={value}");
        Assert.AreEqual($"DevTunnelSvc=\"{exe}\" start", registration);
        ProcessStartInfo? launched = null;
        await WindowsPlatform.LaunchAsync(exe, i => launched = i);
        Assert.IsNotNull(launched);
        Assert.AreEqual(exe, launched.FileName);
        Assert.AreEqual("run", launched.ArgumentList.Single());
        Assert.IsTrue(launched.UseShellExecute);
        Assert.AreEqual(ProcessWindowStyle.Hidden, launched.WindowStyle);
        var worker = new WindowsPlatform().AutoUpdateProcess(exe, "42");
        Assert.AreEqual(exe, worker.FileName);
        Assert.IsTrue(worker.StartDetached);
        Assert.AreEqual("__auto-update,42", string.Join(',', worker.ArgumentList));
    }

    [TestMethod]
    [DataRow("\"C:\\user programs\\devtunnelsvc.exe\"\tobsolete --flags", true)]
    [DataRow("\"C:\\User Programs\\devtunnelsvc.exe\"", true)]
    [DataRow("\"C:\\User Programs\\devtunnelsvc.exe\" start", false)]
    [DataRow("\"C:\\Other\\devtunnelsvc.exe\" start", false)]
    [DataRow("\"C:\\User Programs\\devtunnelsvc.exe\"suffix", false)]
    [DataRow(null, false)]
    public void RefreshReplacesOnlyThisInstallationsStartupArguments(string? existing, bool shouldWrite)
    {
        const string exe = @"C:\User Programs\devtunnelsvc.exe";
        string? written = null;
        WindowsPlatform.RegisterStartup(exe, true, existing, (_, value) => written = value);
        Assert.AreEqual(shouldWrite ? $"\"{exe}\" start" : null, written);
    }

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
        var result = await Process.RunAndCaptureTextAsync(Dotnet(Path.Combine("eng", "demo.cs"), "--test"));
        Assert.AreEqual(0, result.ExitStatus.ExitCode, result.StandardOutput + result.StandardError);
        Assert.Contains("Isolated WinUI tray passed.", result.StandardOutput);
    }

    [TestMethod]
    public async Task PortableLinuxHostRefusesToDispatchOnWindows()
    {
        var artifacts = Directory.CreateTempSubdirectory("devtunnel-linux-host-");
        try
        {
            // --version cannot contact the user's service, even if the OS guard regresses.
            var result = await Process.RunAndCaptureTextAsync(Dotnet("run", "--project", Path.Combine("DevTunnelSvc", "Linux", "DevTunnelSvc.Linux.csproj"),
                "--artifacts-path", artifacts.FullName, "--no-launch-profile", "--", "--version"));
            Assert.AreEqual(1, result.ExitStatus.ExitCode, result.StandardOutput + result.StandardError);
            Assert.Contains("This DevTunnelSvc executable requires Linux.", result.StandardError);
        }
        finally { artifacts.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task LinuxSolutionConfigurationIsRejectedOnWindows()
    {
        var result = await Process.RunAndCaptureTextAsync(Dotnet("msbuild", "DevTunnelSvc.slnx", "-nologo", "-t:ValidateSolutionConfiguration", "-p:Platform=Linux"));
        Assert.AreNotEqual(0, result.ExitStatus.ExitCode);
        Assert.Contains("The Linux solution configuration requires a Linux host.", result.StandardOutput + result.StandardError);
    }

    private static ProcessStartInfo Dotnet(params string[] args)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DevTunnelSvc.slnx"))) root = root.Parent;
        Assert.IsNotNull(root);
        return new ProcessStartInfo("dotnet", args) { WorkingDirectory = root.FullName, RedirectStandardOutput = true, RedirectStandardError = true };
    }
}
