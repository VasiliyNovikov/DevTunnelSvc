using System.Diagnostics;
using System.IO.Pipes;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Service;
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
        var desktop = Cli.Interactive.Desktop;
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
        var worker = WindowsPlatform.AutoUpdateProcess(exe, "42");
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
    public async Task RegisteredWindowsServiceHandlesStartAndStopWithoutLaunchingAnInteractiveHost()
    {
        const string image = @"C:\user bin\devtunnelsvc.exe";
        List<bool> changes = [];
        var registration = new WindowsServiceRegistration(image, (start, _) => { changes.Add(start); return Task.CompletedTask; });
        var platform = new WindowsPlatform(() => registration, _ => throw new AssertFailedException("Launched a second host."));
        Assert.IsFalse(platform.ProbeBeforeLaunch);
        Assert.ThrowsExactly<InvalidOperationException>(platform.RequireForegroundAllowed);
        var actions = Cli.NoLocalActions with
        {
            Start = ct => ServiceLifetime.StartAsync(platform.ProbeBeforeLaunch, _ => Task.FromResult("ready"), platform.LaunchServiceAsync, ct),
            Stop = ct => platform.StopAsync(_ => throw new AssertFailedException("Stopped an interactive host."), ct)
        };
        using var output = new StringWriter();
        foreach (var name in new[] { "start", "stop" })
            Assert.AreEqual(0, await Cli.RunAsync([name], output, TextWriter.Null, actions: actions));
        Assert.IsTrue(changes.SequenceEqual([true, false]));
        Assert.Contains("ready", output.ToString());
        string? value = null;
        WindowsPlatform.RegisterStartup(image, true, $"\"{image}\" start", (_, command) => value = command, desktopOnly: true);
        Assert.AreEqual($"\"{image}\" tray", value);
        Assert.ThrowsExactly<InvalidOperationException>(() => platform.IsPublished(WindowsServiceRegistration.BootExecutable));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ScmAndGuardedPipeStopsBothDrainTheTunnelWorker(bool stopFromScm)
    {
        using var link = new TestPipe(10);
        using var controls = new TestPipe(10);
        using var launcher = link.Listen();
        using var client = await ConnectLinkAsync(launcher, link);
        using var stopping = new CancellationTokenSource();
        var state = Directory.CreateTempSubdirectory("devtunnel-boot-");
        try
        {
            var worker = BootLink.RunAsync(client, ct => ServiceLifetime.RunAsync(TextWriter.Null, controls.Name, state.FullName,
                Cli.NoBackgroundUpdates, Cli.Credentials, ct, serveDesktop: true), controls.Token);
            await BootLink.ExpectReadyAsync(launcher, link.Token);
            var supervising = BootLink.SuperviseAsync(launcher, stopping.Token);
            var tray = new DesktopQueries(controls.Name);
            await tray.RefreshAsync(controls.Token);
            Assert.Contains("signed out", await controls.SendAsync(new("status")));
            if (stopFromScm) await stopping.CancelAsync();
            else await controls.SendAsync(new("shutdown-for-update", ServicePid: tray.ServicePid));
            await Task.WhenAll(supervising, worker).WaitAsync(link.Token);
            using var lease = InstanceLease.Acquire(state.FullName);
            Assert.IsTrue(lease.CanWrite);
        }
        finally { state.Delete(true); }
    }

    [TestMethod]
    public async Task LostLauncherCancelsTheWorkerAndWaitsForCleanup()
    {
        using var link = new TestPipe(8);
        using var server = link.Listen();
        using var client = await ConnectLinkAsync(server, link);
        var cleaned = false;
        var worker = BootLink.RunAsync(client, async ct =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { cleaned = true; }
        }, link.Token);
        await BootLink.ExpectReadyAsync(server, link.Token);
        server.Dispose();
        await Assert.ThrowsAsync<IOException>(() => worker.WaitAsync(link.Token));
        Assert.IsTrue(cleaned);
    }

    private static async Task<NamedPipeClientStream> ConnectLinkAsync(NamedPipeServerStream server, TestPipe link)
    {
        var client = new NamedPipeClientStream(".", link.Name, PipeDirection.InOut, Control.Options);
        try { await Task.WhenAll(server.WaitForConnectionAsync(link.Token), client.ConnectAsync(link.Token)); return client; }
        catch { client.Dispose(); throw; }
    }

    [TestMethod]
    public async Task ScheduledUpdaterReceivesOnlyTheSelectedInstanceAndOutlivesTheHandoff()
    {
        using var pipe = new TestPipe(8);
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? updating = null;
        var selected = 0;
        await WindowsScheduledUpdate.LaunchAsync(pipe.Name, 317, _ =>
        {
            updating = WindowsScheduledUpdate.ReceiveAsync(pipe.Name, (pid, _) => { selected = pid; return result.Task; }, pipe.Token);
            return Task.CompletedTask;
        }, pipe.Token);
        Assert.IsNotNull(updating);
        Assert.IsFalse(updating.IsCompleted);
        result.SetResult("updated");
        await updating;
        Assert.AreEqual(317, selected);
    }

    [TestMethod]
    public async Task OpenDesktopKeepsItsOwnBundleWhileTheInstalledWorkerChanges()
    {
        var root = Directory.CreateTempSubdirectory("devtunnel-private-tray-");
        try
        {
            var worker = Path.Combine(root.FullName, "devtunnelsvc.exe");
            var cache = Path.Combine(root.FullName, "desktop-3");
            File.WriteAllText(worker, "original bundle");
            await WindowsDesktopClient.RunPrivateImageAsync(worker, cache, (info, _) =>
            {
                Assert.AreEqual("__desktop-client", info.ArgumentList.Single());
                File.WriteAllText(worker, "replacement bundle");
                Assert.AreEqual("original bundle", File.ReadAllText(info.FileName));
                return Task.FromResult(0);
            }, CancellationToken.None);
            Assert.IsEmpty(Directory.GetFiles(cache));
            Assert.AreEqual("replacement bundle", File.ReadAllText(worker));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    [DataRow("powershell.exe", "WindowsPowerShell")]
    [DataRow("pwsh.exe", "PowerShell")]
    public async Task InstalledModuleCompletesNativeCommandsAtTheCursor(string engine, string edition)
    {
        var executable = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(dir => Path.Combine(dir.Trim('"'), engine)).FirstOrDefault(File.Exists);
        if (executable is null) Assert.Inconclusive($"{engine} is not installed.");
        var documents = Directory.CreateTempSubdirectory("devtunnel-powershell-");
        try
        {
            PowerShellCompletion.Install(documents.FullName);
            await File.WriteAllTextAsync(Path.Combine(documents.FullName, "context"), "auto-update");
            var shell = new ProcessStartInfo(executable, ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", """
                $ErrorActionPreference = 'Stop'
                if ((Get-ExecutionPolicy) -in 'Restricted','AllSigned') { 'Execution policy does not permit unsigned modules.'; exit 77 }
                $env:PATH = $env:COMPLETION_TEST_BIN
                $env:PSModulePath = $env:COMPLETION_TEST_MODULES + ';' + "$PSHOME\Modules"
                Import-Module DevTunnelSvc.Completion
                foreach ($line in 'devtunnelsvc ''auto-update'' en', 'devtunnelsvc.exe host demo.use2:443 --protocol h',
                    'echo ok; devtunnelsvc update --f --check', 'devtunnelsvc @context au') {
                    $cursor = $line.IndexOf(' --check')
                    if ($cursor -lt 0) { $cursor = $line.Length }
                    (TabExpansion2 $line $cursor).CompletionMatches.CompletionText -join ','
                }
                """]) { WorkingDirectory = documents.FullName };
            shell.Environment.Remove("PSModulePath");
            shell.Environment["COMPLETION_TEST_MODULES"] = Path.Combine(documents.FullName, edition, "Modules");
            Assert.AreEqual("enable\nhttp,https\n--force\nauto-update\n", await Cli.CompleteInShellAsync(shell));
        }
        finally { documents.Delete(true); }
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
