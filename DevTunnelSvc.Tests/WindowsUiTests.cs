using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using Avalonia.Input;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;
using DevTunnelSvc.Views;
using Ghostty.Vt;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed class WindowsUiTests
{
    [TestMethod]
    public void NativeGhosttyDrawsStyledCellsAndSelectsTextAcrossWideGlyphs()
    {
        using var vt = new Terminal(20, 3);
        using var state = new RenderState();
        var frame = new GhosttyFrame();
        vt.VTWrite("\u001b[?25l\u001b[1;38;2;73;161;197mABC\u001b[0m\u6f22!\r\nsecond"u8);
        state.Update(vt);
        var runs = frame.Read(state, 20, anchor: 25, caret: 1);
        var first = runs.First();
        Assert.AreEqual(0x49a1c5, first.Ink);
        Assert.IsTrue(first.Style.HasFlag(TerminalStyle.Bold));
        var wide = runs.Single(r => r.Text == "\u6f22");
        Assert.AreEqual(2, wide.Cells);
        Assert.AreEqual(3, wide.X);
        Assert.AreNotEqual(first.Paper, wide.Paper);
        Assert.AreEqual($"BC\u6f22!{Environment.NewLine}second", frame.Selection());
        vt.VTWrite("\u001b[2J\u001b[Hnew"u8);
        state.Update(vt);
        var next = frame.Read(state, 20, anchor: -1, caret: -1);
        Assert.IsEmpty(frame.Selection());
        Assert.StartsWith("new", string.Concat(next.Select(run => run.Text)));
        Assert.AreEqual("\u6f22", wide.Text);
    }

    private static string CaptureInput(Action<Terminal, GhosttyInput> type)
    {
        using var vt = new Terminal(24, 4);
        using var input = new GhosttyInput(vt);
        var sent = new List<byte>();
        input.Ready(sent.AddRange, (_, _) => Assert.Fail("Unexpected resize."));
        type(vt, input);
        return System.Text.Encoding.UTF8.GetString([.. sent]);
    }

    [TestMethod]
    public void NativeGhosttySendsUtf8AndRespectsRemoteKeyboardAndPasteModes()
    {
        var sent = CaptureInput((vt, input) =>
        {
            void Up() => Assert.IsTrue(input.KeyDown(new() { PhysicalKey = PhysicalKey.ArrowUp }));
            input.Text("\u6f22");
            Up();
            Assert.IsTrue(input.KeyDown(new() { PhysicalKey = PhysicalKey.Enter }));
            Assert.IsTrue(input.KeyDown(new()
            {
                PhysicalKey = PhysicalKey.C,
                KeyModifiers = KeyModifiers.Control,
                KeyText = "\u0003",
                AlternateKeyText = "c"
            }));
            vt.VTWrite("\u001b[?1h\u001b[?2004h"u8);
            Up();
            input.PasteText("hello");
            input.Disconnect();
            input.Text("should not be sent");
        });
        Assert.AreEqual("\u6f22\u001b[A\r\u0003\u001bOA\u001b[200~hello\u001b[201~", sent);
    }

    [TestMethod]
    [DataRow(PhysicalKey.B, Key.B, KeyModifiers.Alt, "b", "\u001bb")]
    [DataRow(PhysicalKey.Period, Key.OemPeriod, KeyModifiers.Alt, ".", "\u001b.")]
    [DataRow(PhysicalKey.NumPadEnter, Key.Enter, KeyModifiers.None, null, "\r")]
    [DataRow(PhysicalKey.NumPad8, Key.Up, KeyModifiers.None, null, "\u001b[A")]
    public void NativeGhosttyEncodesShortcutsAndKeypadKeys(PhysicalKey physical, Key key, KeyModifiers modifiers,
        string? alternate, string expected)
    {
        var sent = CaptureInput((_, input) => Assert.IsTrue(input.KeyDown(new()
        {
            PhysicalKey = physical,
            Key = key,
            KeyModifiers = modifiers,
            AlternateKeyText = alternate
        })));
        Assert.AreEqual(expected, sent);
    }

    [TestMethod]
    [DataRow(PhysicalKey.C, KeyModifiers.Control, "\u0003", "c", "\u001b[99;5u")]
    [DataRow(PhysicalKey.B, KeyModifiers.Alt, "b", "b", "\u001b[98;3u")]
    [DataRow(PhysicalKey.A, KeyModifiers.Control | KeyModifiers.Shift, "\u0011", "Q", "\u001b[113;6u")]
    public void NativeGhosttyKeepsShortcutModifiersWhenTheApplicationEnablesKitty(PhysicalKey physical,
        KeyModifiers modifiers, string text, string alternate, string expected)
    {
        var sent = CaptureInput((vt, input) =>
        {
            vt.VTWrite("\u001b[>1u"u8);
            Assert.IsTrue(input.KeyDown(new()
            {
                PhysicalKey = physical,
                KeyModifiers = modifiers,
                KeyText = text,
                AlternateKeyText = alternate
            }));
        });
        Assert.AreEqual(expected, sent);
    }

    [TestMethod]
    public void NativeGhosttyLeavesAltGrCharactersToTextInput()
    {
        const KeyModifiers altGr = KeyModifiers.Control | KeyModifiers.Alt;
        var sent = CaptureInput((_, input) =>
        {
            Assert.IsFalse(input.KeyDown(new()
            {
                PhysicalKey = PhysicalKey.Q,
                KeyModifiers = altGr,
                ConsumedModifiers = altGr,
                KeyText = "@",
                AlternateKeyText = "@"
            }));
            input.Text("@");
        });
        Assert.AreEqual("@", sent);
    }

    [TestMethod]
    public void NativeGhosttySendsTheDeadKeyBeforeThePairedControl()
    {
        var sent = CaptureInput((_, input) =>
        {
            Assert.IsTrue(input.KeyDown(new() { Key = Key.Enter, PhysicalKey = PhysicalKey.Enter, KeyText = "~\r" }));
            Assert.IsTrue(input.KeyDown(new() { Key = Key.Back, PhysicalKey = PhysicalKey.Backspace, KeyText = "\u00b4\b" }));
            Assert.IsFalse(input.KeyDown(new() { Key = Key.D6, PhysicalKey = PhysicalKey.Digit6, KeyText = "^^" }));
            input.Text("^^");
        });
        Assert.AreEqual("~\r\u00b4\u007f^^", sent);
    }

    [TestMethod]
    public void NativeGhosttyPastesOneBreakPerWindowsLineInBothModes()
    {
        var sent = CaptureInput((vt, input) =>
        {
            const string lines = "first\r\nsecond\nthird";
            input.PasteText(lines);
            vt.VTWrite("\u001b[?2004h"u8);
            input.PasteText(lines);
        });
        Assert.AreEqual("first\rsecond\rthird\u001b[200~first\nsecond\nthird\u001b[201~", sent);
    }

    [TestMethod]
    public void NativeGhosttyLeavesAltF4ToTheWindowButSendsPlainF4()
    {
        var sent = CaptureInput((_, input) =>
        {
            var close = new KeyEventArgs { PhysicalKey = PhysicalKey.F4, Key = Key.F4, KeyModifiers = KeyModifiers.Alt };
            Assert.IsFalse(input.KeyDown(close));
            Assert.IsTrue(input.KeyDown(new() { PhysicalKey = PhysicalKey.F4, Key = Key.F4 }));
            input.Disconnect();
            Assert.IsFalse(input.KeyDown(close));
        });
        Assert.AreEqual("\u001bOS", sent);
    }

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
    public void RunningBundleKeepsOnlyItsExtractedBinariesReadableUntilShutdown()
    {
        var root = Directory.CreateTempSubdirectory("devtunnel-extraction-");
        try
        {
            var current = root.CreateSubdirectory("active");
            var library = Path.Combine(current.FullName, "lazy.DLL");
            var helper = Path.Combine(current.CreateSubdirectory("x64").FullName, "helper.exe");
            var unrelated = Path.Combine(current.FullName, "unrelated.txt");
            var image = Path.Combine(root.FullName, "installed.exe");
            foreach (var file in new[] { library, helper, unrelated, image }) File.WriteAllText(file, "fixture");
            using (WindowsBundle.PinBinaries(current.FullName))
            {
                Assert.ThrowsExactly<IOException>(() => File.Delete(library));
                Assert.ThrowsExactly<IOException>(() => File.Delete(helper));
                Assert.AreEqual("fixture", File.ReadAllText(library));
                File.Delete(unrelated);
                File.Move(image, image + ".previous");
            }
            File.Delete(library);
            File.Delete(helper);
            Assert.IsEmpty(current.GetFiles("*", SearchOption.AllDirectories));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void IncompleteExtractionReleasesLibrariesAlreadyOpened()
    {
        var root = Directory.CreateTempSubdirectory("devtunnel-partial-extraction-");
        try
        {
            var first = Path.Combine(root.FullName, "first.dll");
            File.WriteAllText(first, "fixture");
            Assert.ThrowsExactly<FileNotFoundException>(() =>
                new WindowsBundle.ExtractedBinaries([first, Path.Combine(root.FullName, "missing.dll")]));
            File.Delete(first);
            Assert.IsFalse(File.Exists(first));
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
        var worker = Cli.Interactive.AutoUpdateProcess(exe, "42");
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
        Assert.ThrowsExactly<InvalidOperationException>(() => platform.IsPublished(@"C:\other\devtunnelsvc.exe"));
    }

    [TestMethod]
    public async Task ServiceModeSwitchesTheWorkerAndTrayButStatusAndRepeatedRequestsAreReadOnly()
    {
        var host = new ModeHost();
        Assert.Contains("mode: disabled", (await host.RunAsync("status")).Output);
        Assert.AreEqual(2, (await host.RunAsync("start")).Code);
        Assert.IsEmpty(host.Changes);
        var enabled = await host.RunAsync("enable");
        Assert.AreEqual(0, enabled.Code, enabled.Error);
        Assert.Contains("interrupts active connections", enabled.Output);
        Assert.Contains("server add", enabled.Output);
        Assert.AreEqual("register,stop personal,start service,open tray", string.Join(',', host.Changes));
        host.Changes.Clear();
        Assert.Contains("Windows Service: Running", (await host.RunAsync("status")).Output);
        Assert.Contains("already enabled", (await host.RunAsync("enable")).Output);
        Assert.IsEmpty(host.Changes);

        var disabled = await host.RunAsync("disable");
        Assert.AreEqual(0, disabled.Code, disabled.Error);
        Assert.Contains("already disabled", (await host.RunAsync("disable")).Output);
        Assert.AreEqual("remove,close tray,start personal", string.Join(',', host.Changes));
    }

    [TestMethod]
    public async Task DeclinedElevationPreservesTheCurrentWorkerInBothModes()
    {
        var host = new ModeHost { Decline = true };
        Assert.AreEqual(1, (await host.RunAsync("enable")).Code);
        Assert.IsNull(host.Registration);
        Assert.IsEmpty(host.Changes);

        host.Decline = false;
        Assert.AreEqual(0, (await host.RunAsync("enable")).Code);
        Assert.DoesNotContain("login", host.Changes);
        host.Changes.Clear();
        host.Decline = true;
        var result = await host.RunAsync("disable");
        Assert.AreEqual(1, result.Code);
        Assert.Contains("approval", result.Error);
        Assert.IsNotNull(host.Registration);
        Assert.IsEmpty(host.Changes);
    }

    private sealed class ModeHost : IWindowsModeHost
    {
        internal List<string> Changes { get; } = [];
        internal bool Decline { get; set; }
        public WindowsServiceRegistration? Registration { get; private set; }

        internal Task<(int Code, string Output, string Error)> RunAsync(string verb) =>
            Cli.CaptureAsync(["service", verb], actions: Cli.NoLocalActions with { PlatformCommands = [new WindowsServiceMode(this).Command()] });

        public Task<string> WorkerStateAsync(WindowsServiceRegistration? service, CancellationToken ct) => Task.FromResult("Running");
        public IDisposable LockChanges() => new MemoryStream();

        public Task ConfigureAsync(bool enable, CancellationToken ct)
        {
            if (Decline) throw new InvalidOperationException("Administrator approval declined.");
            Changes.Add(enable ? "register" : "remove");
            Registration = enable ? new("fixture", (_, _) => throw new AssertFailedException("Unexpected SCM call.")) : null;
            return Task.CompletedTask;
        }

        public Task StopPersonalAsync() { Changes.Add("stop personal"); return Task.CompletedTask; }
        public void CloseDesktop(WindowsServiceRegistration service) => Changes.Add("close tray");
        public Task InstallAndStartAsync(WindowsServiceRegistration? service)
        {
            Changes.Add(service is null ? "start personal" : "start service");
            return Task.CompletedTask;
        }
        public Task OpenDesktopAsync(WindowsServiceRegistration service) { Changes.Add("open tray"); return Task.CompletedTask; }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ElevationUsesSystemPowerShellAndPassesTheOriginalOwnerAndClientAsData(bool enable)
    {
        var owner = new SecurityIdentifier("S-1-5-21-10-20-30-1001");
        const string client = @"C:\O'Brien $HOME (test)\devtunnelsvc.exe";
        var info = WindowsServiceSetup.Registration(owner, client, enable);
        Assert.IsTrue(info.UseShellExecute);
        Assert.AreEqual("runas", info.Verb);
        Assert.AreEqual(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), info.FileName);
        var command = info.ArgumentList[^1];
        Assert.DoesNotContain(client, command);
        // Only bind the real arguments to a harmless command. Never launch the elevated helper here.
        var parameters = command[command.LastIndexOf("} -OwnerSid", StringComparison.Ordinal)..];
        var probe = "& { param($OwnerSid, $UserExecutable, [switch]$Remove) $OwnerSid; $UserExecutable; $Remove.IsPresent " + parameters;
        var result = await Process.RunAndCaptureTextAsync(new ProcessStartInfo(info.FileName,
            ["-NoProfile", "-NonInteractive", "-Command", probe])
        { RedirectStandardOutput = true, RedirectStandardError = true });
        Assert.AreEqual(0, result.ExitStatus.ExitCode, result.StandardError);
        Assert.AreEqual($"{owner.Value}\n{client}\n{!enable}", result.StandardOutput.Trim().ReplaceLineEndings("\n"));
    }

    [TestMethod]
    public async Task AppApprovalUsesTheSystemBootstrapWithoutPassingACommandOrKeyOnTheCommandLine()
    {
        var owner = new SecurityIdentifier("S-1-5-21-10-20-30-1004");
        var info = WindowsServiceSetup.AppBroker(owner);
        Assert.AreEqual("runas", info.Verb);
        Assert.AreEqual(Environment.SystemDirectory, info.WorkingDirectory);
        var script = info.ArgumentList[^1];
        Assert.EndsWith($"-OwnerSid '{owner.Value}' -AppBroker", script);
        Assert.DoesNotContain("authorized_keys", script);
        // Parse, but never run, the embedded administrator bootstrap in the supported PowerShell version.
        var parse = new ProcessStartInfo(info.FileName, (string[])["-NoProfile", "-NonInteractive", "-Command",
            "$errors=$null; $null=[Management.Automation.Language.Parser]::ParseInput($env:REVIEW_SCRIPT,[ref]$null,[ref]$errors); if ($errors) { $errors.Message; exit 1 }"])
        { RedirectStandardOutput = true, RedirectStandardError = true };
        parse.Environment["REVIEW_SCRIPT"] = script;
        var result = await Process.RunAndCaptureTextAsync(parse);
        Assert.AreEqual(0, result.ExitStatus.ExitCode, result.StandardOutput + result.StandardError);
    }

    [TestMethod]
    public async Task AbandonedConnectionBeforeHelperAcceptDoesNotLoseTheListener()
    {
        var owner = WindowsServiceRegistration.CurrentUser();
        using var process = Process.GetCurrentProcess();
        var address = new ManagedPipe($"standby-{Guid.NewGuid():N}", owner, owner, process.SessionId);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = address.Listen();
        using (var abandoned = address.Open()) await abandoned.ConnectAsync(deadline.Token);

        var accepting = address.AcceptAsync(server, deadline.Token);
        using var next = await AppElevation.OpenAsync(address, deadline.Token);
        await accepting;
        var receive = next.ReadAsync(new byte[1], deadline.Token);
        await server.WriteAsync(new byte[] { 1 }, deadline.Token);
        Assert.AreEqual(1, await receive);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AbandonedViewerSuccessorStillAcceptsControlCommands(bool managed)
    {
        var owner = WindowsServiceRegistration.CurrentUser();
        var name = $"viewer-retire-{Guid.NewGuid():N}";
        ControlPipe address = managed ? new ManagedPipe(name, owner, owner) : new ControlPipe(name);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var failures = 0;
        void Report(string message)
        {
            // Bound the broken-listener loop if the failed accept is retried on the same instance.
            if (message.StartsWith("Control connection failed", StringComparison.Ordinal) && ++failures > 1) deadline.Cancel();
        }
        Task<string> Execute(Request request, CancellationToken ct)
        {
            if (request.Command == ViewerCommand.Name)
            {
                using var abandoned = address.Open();
                abandoned.Connect(1500);
            }
            return Task.FromResult(request.Command);
        }
        var server = ControlServer.RunAsync(address, Execute, TextWriter.Null, Report, deadline.Token);
        try
        {
            await Control.SendAsync(new(ViewerCommand.Name), address, deadline.Token);
            var result = await Control.SendAsync(new("shutdown"), address, deadline.Token);
            Assert.AreEqual("shutdown", result);
        }
        finally
        {
            await deadline.CancelAsync();
            await server;
        }
    }

    [TestMethod]
    public async Task PendingManagedViewersLeaveOneAuthenticatedListenerForControl()
    {
        var owner = WindowsServiceRegistration.CurrentUser();
        var endpoint = new ManagedPipe($"viewer-test-{Guid.NewGuid():N}", owner, owner);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var admitted = new SemaphoreSlim(0);
        async Task<string> Execute(Request request, CancellationToken ct)
        {
            if (request.Command != ViewerCommand.Name) return request.Command;
            admitted.Release();
            await release.Task.WaitAsync(ct);
            return request.Tunnel!;
        }
        var server = ControlServer.RunAsync(endpoint, Execute, TextWriter.Null, _ => { }, token);
        var waiting = new Dictionary<string, Task<string>>();
        try
        {
            for (var index = 0; index < 16; index++)
            {
                var name = $"viewer-{index}";
                waiting.Add(name, Control.SendAsync(new(ViewerCommand.Name, name), endpoint, token));
                await admitted.WaitAsync(token);
            }
            var busy = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                Control.SendAsync(new(ViewerCommand.Name), endpoint, token));
            Assert.Contains("pending viewer", busy.Message);
            Assert.AreEqual("status", await Control.SendAsync(new("status"), endpoint, token));
            release.SetResult();
            foreach (var (name, response) in waiting) Assert.AreEqual(name, await response);
            Assert.AreEqual("shutdown", await Control.SendAsync(new("shutdown"), endpoint, token));
        }
        finally
        {
            release.TrySetResult();
            await deadline.CancelAsync();
            await server;
        }
    }

    [TestMethod]
    public async Task ApprovalPipesCheckWindowsSessionAndPeerProcessOnEachConnection()
    {
        var me = WindowsServiceRegistration.CurrentUser();
        using var self = Process.GetCurrentProcess();
        var pipe = new ManagedPipe($"app-pipe-test-{Guid.NewGuid():N}", me, me, self.SessionId);
        Assert.IsFalse(ApprovalPipes.Exists(pipe.Name));
        using var server = pipe.Listen();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var wait = server.WaitForConnectionAsync(timeout.Token);
        Assert.IsTrue(ApprovalPipes.Exists(pipe.Name));
        using var connected = await AppElevation.OpenAsync(pipe, timeout.Token);
        await wait;
        ApprovalPipes.VerifyClient(server, self.Id, self.SessionId);
        ApprovalPipes.VerifyPredecessor(connected, self.Id);
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => ApprovalPipes.VerifyServer(connected, self.SessionId + 1));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => ApprovalPipes.VerifyClient(server, self.Id + 1, self.SessionId));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => ApprovalPipes.VerifyPredecessor(connected, self.Id + 1));
        using var replacement = pipe.Listen(successor: true);
        server.Dispose();
        var next = replacement.WaitForConnectionAsync(timeout.Token);
        using var afterHandoff = await AppElevation.OpenAsync(pipe, timeout.Token);
        await next;
        ApprovalPipes.VerifyServer(afterHandoff, self.SessionId);
    }

    [TestMethod]
    public async Task SwitchingBackWaitsForTheSelectedDesktopToClose()
    {
        var name = "dts-test-" + Guid.NewGuid().ToString("N");
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new DesktopExit(name, () => stop.TrySetResult());
        var request = Task.Run(() => DesktopExit.Request(name));
        try
        {
            await stop.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(request.IsCompleted);
        }
        finally { desktop.Dispose(); }
        await request.WaitAsync(TimeSpan.FromSeconds(5));
        DesktopExit.Request(name);
    }

    [TestMethod]
    public async Task ManagedPipeRejectsAnImpersonatorBeforeSendingTheGitHubGrant()
    {
        using var link = new TestPipe(10);
        using var server = link.Listen();
        var endpoint = new ManagedPipe(link.Name, new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null), WindowsServiceRegistration.CurrentUser());
        var send = Control.SendAsync(new("relay-login", SignIn: new("synthetic-grant")), endpoint, link.Token);
        await server.WaitForConnectionAsync(link.Token);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => send);
        Assert.AreEqual(0, await server.ReadAsync(new byte[1], link.Token));
    }

    [TestMethod]
    public void OpenDesktopKeepsItsOwnBundleWhileTheInstalledClientChanges()
    {
        var root = Directory.CreateTempSubdirectory("devtunnel-private-tray-");
        try
        {
            var worker = Path.Combine(root.FullName, "devtunnelsvc.exe");
            var cache = Path.Combine(root.FullName, "desktop-3");
            File.WriteAllText(worker, "original bundle");
            var copy = WindowsDesktopClient.CopyForSession(worker, cache);
            File.WriteAllText(worker, "replacement bundle");
            Assert.AreEqual("original bundle", File.ReadAllText(copy));
            Assert.AreEqual("replacement bundle", File.ReadAllText(WindowsDesktopClient.CopyForSession(worker, cache)));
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
                foreach ($line in 'devtunnelsvc ''auto-update'' en', 'devtunnelsvc.exe host-app lab/demo:22 --mode i',
                    'echo ok; devtunnelsvc update --f --check', 'devtunnelsvc @context au') {
                    $cursor = $line.IndexOf(' --check')
                    if ($cursor -lt 0) { $cursor = $line.Length }
                    (TabExpansion2 $line $cursor).CompletionMatches.CompletionText -join ','
                }
                """]) { WorkingDirectory = documents.FullName };
            shell.Environment.Remove("PSModulePath");
            shell.Environment["COMPLETION_TEST_MODULES"] = Path.Combine(documents.FullName, edition, "Modules");
            Assert.AreEqual("enable\nindependent\n--force\nauto-update\n", await Cli.CompleteInShellAsync(shell));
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
    public void ManageRestoresTheUsersLayoutAcrossInstancesAndFitsItToTheRemainingScreen()
    {
        var directory = Directory.CreateTempSubdirectory("devtunnel-window-");
        try
        {
            var saved = new TrayLayout(-1860, 140, 1060, 820, true, 0.38);
            new TrayLayoutFile(directory.FullName, Assert.Fail).Save(saved);
            var loaded = new TrayLayoutFile(directory.FullName, Assert.Fail).Read();
            Assert.IsNotNull(loaded);
            Assert.AreEqual(saved, loaded);
            var original = loaded.Fit(new(-1920, 0, 1920, 1080), new(0, 0, 1920, 1040));
            Assert.AreEqual((-1860, 140, 1060, 820), (original.X, original.Y, original.Width, original.Height));
            var adjusted = loaded.Fit(new(0, 0, 1024, 768), new(0, 48, 1024, 720));
            Assert.AreEqual((0, 48, 1024, 720), (adjusted.X, adjusted.Y, adjusted.Width, adjusted.Height));
            var log = new List<string>();
            var settings = new TrayLayoutFile(directory.FullName, log.Add);
            settings.Save(saved with { Split = 4 });
            Assert.IsNull(settings.Read());
            Assert.Contains("InvalidDataException", log.Single());
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    [DataRow(1.25, 1004, 18, 47)]
    [DataRow(1.5, 1205, 22, 56)]
    [DataRow(1.75, 923, 24, 64)]
    public void RestoringFractionalScaleDoesNotShrinkTheFrame(double scale, int width, int border, int caption)
    {
        var client = TrayFrame.ClientSize(new(width, 963), new(border, caption), scale);
        // Win32's resize request uses whole client pixels, then adds the decorations.
        Assert.AreEqual(width, (int)(client.Width * scale) + border);
        Assert.AreEqual(963, (int)(client.Height * scale) + caption);
    }

    [TestMethod]
    public void TrayAppNeverUsesTheWorkersStartupDirectory()
    {
        const string path = @"C:\Demo Tools\sample.exe";
        var app = TrayHostForm.ResolveProgram(path, "--label \"two words\"", "");
        Assert.AreEqual(@"C:\Demo Tools", app.WorkingDirectory);
        Assert.IsTrue(app.Arguments is ["--label", "two words"]);
        Assert.AreEqual(@"C:\Work", TrayHostForm.ResolveProgram(path, "", @"C:\Work").WorkingDirectory);
        Assert.ThrowsExactly<ArgumentException>(() => TrayHostForm.ResolveProgram(@".\sample.exe", "", ""));
        Assert.ThrowsExactly<ArgumentException>(() => TrayHostForm.ResolveProgram(path, "", "relative"));
    }

    [TestMethod]
    public void DesktopPreviewNavigatesToTheEncodedApplicationHost()
    {
        var address = new string('\u0430', 30) + ".invalid";
        var host = "xn--80" + new string('a', 30) + ".invalid";
        var site = PreviewSite.Create(new(DesktopAction.Connect, "web", 8443, "https", address));
        Assert.AreEqual($"https://{host}:8443/", site.AbsoluteUri);
        Assert.IsTrue(PreviewSite.Allows(site, new Uri($"wss://{host}:8443/socket")));
    }

    [TestMethod]
    public void DesktopPreviewKeepsDocumentsAndWebSocketsOnTheSelectedSite()
    {
        var site = PreviewSite.Create(new(DesktopAction.Connect, "web", 8443, "https", "app.invalid"));
        Assert.IsTrue(PreviewSite.Allows(site, new Uri("https://app.invalid:8443/path")));
        Assert.IsTrue(PreviewSite.Allows(site, new Uri("wss://app.invalid:8443/socket")));
        Assert.IsFalse(PreviewSite.Allows(site, new Uri("http://app.invalid:8443/")));
        Assert.IsFalse(PreviewSite.Allows(site, new Uri("https://app.invalid/")));
        Assert.IsFalse(PreviewSite.Allows(site, new Uri("https://other.invalid:8443/")));
        Assert.IsFalse(PreviewSite.Allows(site, new Uri("https://user@app.invalid:8443/")));
        Assert.IsFalse(PreviewSite.Allows(site, new Uri("data:text/html,inline")));
        Assert.IsTrue(PreviewSite.AllowsFrame(site, new Uri("blob:https://app.invalid:8443/frame")));
        Assert.IsFalse(PreviewSite.AllowsFrame(site, new Uri("blob:https://app.invalid:8444/frame")));
        Assert.IsFalse(PreviewSite.AllowsFrame(site, new Uri("https://other.invalid:8443/")));
        Assert.IsFalse(PreviewSite.AllowsFrame(site, new Uri("file:///sample.html")));
    }

    [TestMethod]
    public async Task PreviewRouteRequiresThePrivateBrowserProcessAndRefusesOtherPorts()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var allowed = 0;
        using var proxy = new PreviewProxy(new Uri("http://app.invalid:8080"),
            pid => Task.FromResult(pid == Volatile.Read(ref allowed)), (_, _) => throw new AssertFailedException("Unexpected stream."));
        var listening = proxy.RunAsync(ct);
        try
        {
            using var client = new HttpClient(new HttpClientHandler
            {
                Proxy = new System.Net.WebProxy(new UriBuilder(proxy.Probe) { Scheme = "socks5" }.Uri),
                UseCookies = false
            });
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync(proxy.Probe, ct));
            Assert.IsFalse(proxy.Verified);
            Volatile.Write(ref allowed, Environment.ProcessId);
            Assert.AreEqual("OK", await client.GetStringAsync(proxy.Probe, ct));
            Assert.IsTrue(proxy.Verified);
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync(new Uri("http://app.invalid:8081/"), ct));
        }
        finally
        {
            await limit.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => listening);
        }
    }

    [TestMethod]
    public void ViewerPinsTheSignedInServerAndPublishedPortInsteadOfNavigatingToTheDashboard()
    {
        var local = new LocalStatus(SignedIn: true, [])
        {
            Servers = [new("first", true, "https://other.invalid/"), new("lab", true, "https://lab.invalid:8443/")]
        };
        var port = new PortChoice("lab/web", 2222, "Already listening on localhost:5000", Enabled: false, ShowViewer: true);
        var target = ViewerAddress.Select(local, port);
        Assert.AreEqual("https://lab.invalid:8443/", target.Origin.AbsoluteUri);
        Assert.AreEqual(("lab", "web", 2222), (target.Server.Name, target.Name, target.Port));
        Assert.ThrowsExactly<InvalidOperationException>(() => ViewerAddress.Select(local, port with { Tunnel = "gone/web" }));
        foreach (var origin in new[] { "http://lab.invalid", "https://name@lab.invalid/", "mailto:test@example.invalid", "https://lab.invalid/connect" })
        {
            var invalid = local with { Servers = [new("lab", true, origin)] };
            Assert.ThrowsExactly<ArgumentException>(() => ViewerAddress.Select(invalid, port));
        }
    }

    [TestMethod]
    public async Task IsolatedTrayExercisesRealWindowsAndNeverControlsTheInstalledService()
    {
        // Avalonia has a single UI dispatcher per process. The same fixture is interactive without --test.
        var result = await RunDotnetAsync(Path.Combine("eng", "demo.cs"), "--test");
        Assert.AreEqual(0, result.ExitStatus.ExitCode, result.StandardOutput + result.StandardError);
        Assert.Contains("Isolated Avalonia tray passed.", result.StandardOutput);
    }

    [TestMethod]
    public async Task PortableLinuxHostRefusesToDispatchOnWindows()
    {
        var artifacts = Directory.CreateTempSubdirectory("devtunnel-linux-host-");
        try
        {
            // --version cannot contact the user's service, even if the OS guard regresses.
            var result = await RunDotnetAsync("run", "--project", Path.Combine("DevTunnelSvc", "Linux", "DevTunnelSvc.Linux.csproj"),
                "--artifacts-path", artifacts.FullName, "--no-launch-profile", "--", "--version");
            Assert.AreEqual(1, result.ExitStatus.ExitCode, result.StandardOutput + result.StandardError);
            Assert.Contains("This DevTunnelSvc executable requires Linux.", result.StandardError);
        }
        finally { artifacts.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task LinuxSolutionConfigurationIsRejectedOnWindows()
    {
        var result = await RunDotnetAsync("msbuild", "DevTunnelSvc.slnx", "-nologo", "-t:ValidateSolutionConfiguration", "-p:Platform=Linux");
        Assert.AreNotEqual(0, result.ExitStatus.ExitCode);
        Assert.Contains("The Linux solution configuration requires a Linux host.", result.StandardOutput + result.StandardError);
    }

    private static async Task<(ProcessExitStatus ExitStatus, string StandardOutput, string StandardError)> RunDotnetAsync(params string[] args)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DevTunnelSvc.slnx"))) root = root.Parent;
        Assert.IsNotNull(root);

        // A reused build worker can keep an inherited pipe open after dotnet exits. Capture to
        // private files so the test waits only for its command, not other worktrees' builds.
        using var output = Capture();
        using var error = Capture();
        var start = new ProcessStartInfo("dotnet", args)
        {
            WorkingDirectory = root.FullName,
            CreateNoWindow = true,
            StandardOutputHandle = output.SafeFileHandle,
            StandardErrorHandle = error.SafeFileHandle
        };
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var status = await Process.RunAsync(start, limit.Token);
        if (status.Canceled) throw new TimeoutException($"Timed out running dotnet {string.Join(' ', args)}.");
        return (status, Read(output), Read(error));

        static FileStream Capture() => new(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);

        static string Read(FileStream file)
        {
            file.Position = 0;
            using var reader = new StreamReader(file, leaveOpen: true);
            return reader.ReadToEnd();
        }
    }
}

public sealed partial class ServiceTests
{
    [TestMethod]
    public async Task WindowsRefreshRetiresTheOldViewerProfileAndRetriesLockedFiles()
    {
        var viewer = stateDirectory.CreateSubdirectory("viewer");
        var profile = viewer.CreateSubdirectory(Path.Combine("EBWebView", "Default", "Network"));
        var cookies = Path.Combine(profile.FullName, "Cookies");
        File.WriteAllText(cookies, "synthetic viewer state");
        using (File.Open(cookies, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            UpdateMigrations.Run(stateDirectory.FullName, RecordEvent);
            Assert.IsTrue(File.Exists(cookies));
            Assert.Contains("install --refresh", events.Single());
            Assert.DoesNotContain(stateDirectory.FullName, events.Single());
        }
        await UpdateInstallation.FinishInstallAsync("fixture.exe", stateDirectory.FullName, (_, _, _) => Task.CompletedTask,
            refreshOnly: true, CancellationToken.None);
        Assert.IsFalse(Directory.Exists(viewer.FullName));
        UpdateMigrations.Run(stateDirectory.FullName, RecordEvent);
        Assert.HasCount(1, events);
    }

    [TestMethod]
    public async Task ManagedLogoutPreventsAnElevatedAppReturningWithThePersonalWorker()
    {
        AuthorizeTestKey();
        await using var helper = new ApprovalFixture(this);
        var port = await helper.WithApprovedAppAsync(worker => worker.ExecuteAsync(new("shutdown"), helper.Token));
        Assert.AreEqual(1, helper.LiveApprovals);

        var platform = new WindowsPlatform(() => null, _ => throw new AssertFailedException("Unexpected worker launch."))
        { AppElevation = helper.Client };
        using var service = new TestPipe(10);
        using var server = service.Listen();
        var logout = platform.SendManagedAsync(new("logout"), service.Name, service.Token);
        Assert.AreEqual(new Request("logout"), await service.ReadRequestAsync(server));
        await Control.WriteReplyAsync(server, new(true, "Signed out."), service.Token);
        Assert.AreEqual("Signed out.", await logout);

        var restored = Task.WhenAny(NextEvent("Restored host mapping."), NextEvent("Elevated app awaiting local approval."));
        await using var resumed = helper.Worker();
        await restored.WaitAsync(helper.Token);
        Assert.Contains("Awaiting elevation", await resumed.ExecuteAsync(new("status"), helper.Token));
        AssertPortFree(port);
        Assert.AreEqual(1, helper.Launches);
        Assert.IsTrue(backend.SignedIn);
    }

    [TestMethod]
    public void ElevatedTerminalsHaveIndependentEnvironmentsOutsideTheHelpersScratchAndState()
    {
        var root = stateDirectory.FullName;
        var program = HostedApp.FromCli(InteractiveProgram);
        var terminal = new AppTerminal(() => ApprovedEnvironment.Create(root));
        Assert.IsTrue(terminal.Request(new() { Term = "vt100" }));
        var options = terminal.StartOptions(program);
        Assert.IsFalse(options.InheritEnvironment);
        var env = options.Environment;
        Assert.AreEqual("vt100", env["TERM"]);
        Assert.IsFalse(env.ContainsKey("DOTNET_BUNDLE_EXTRACT_BASE_DIR"));
        Assert.AreEqual(Path.Combine(root, "app-temp"), env["TEMP"]);
        Assert.AreEqual(env["TEMP"], env["TMP"]);
        Assert.IsTrue(Directory.Exists(env["TEMP"]));
        Assert.AreEqual(env["USERPROFILE"], env["HOMEDRIVE"] + env["HOMEPATH"]);
        Assert.IsTrue(File.Exists(env["ComSpec"]));
        Assert.IsFalse(string.IsNullOrWhiteSpace(env["PATH"]));
        env["fixture"] = "changed";
        Assert.IsFalse(terminal.StartOptions(program).Environment.ContainsKey("fixture"));
        Assert.IsTrue(new AppTerminal().StartOptions(program).InheritEnvironment);
    }

    private WindowsAppReview CaptureApproval(List<string> prompts) =>
        new(stateDirectory.FullName, Cli.Credentials, "approved user", (text, _) =>
        {
            prompts.Add(text);
            return Task.FromResult(true);
        });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SshProfileSelectsThePreferredPowerShellForBothShellAndCommands(bool elevated)
    {
        // Inspect the native launch contract without executing the developer's PowerShell profiles.
        var home = stateDirectory.FullName;
        var defaults = new NativeSshServer(home, elevated: elevated);
        Assert.Contains("-NoProfile", defaults.Shell.Arguments);
        Assert.AreEqual(Path.Combine(Environment.SystemDirectory, "cmd.exe"), defaults.Command("echo app")!.Executable);
        var server = new NativeSshServer(home, new(true, []), elevated);
        var preferred = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"PowerShell\7\pwsh.exe");
        Assert.AreEqual(File.Exists(preferred) ? "pwsh.exe" : "powershell.exe", Path.GetFileName(server.Shell.Executable));
        Assert.AreEqual(defaults.Shell.Executable, server.Shell.Executable);
        Assert.DoesNotContain("-NoProfile", server.Shell.Arguments);
        const string line = """Write-Output "a b"; exit 12""";
        var command = server.Command(line)!;
        Assert.AreEqual(server.Shell.Executable, command.Executable);
        Assert.IsFalse(command.VerbatimCommandLine);
        Assert.DoesNotContain("-NoProfile", command.Arguments);
        Assert.AreEqual("-Command", command.Arguments[^2]);
        Assert.EndsWith(line, command.Arguments[^1]);
        Assert.AreEqual(elevated, command.Arguments[^1].Contains("$env:USERPROFILE", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WindowsSshServerReviewPinsTheShellInterpreterAndAvailableFileServer(bool loadProfile)
    {
        using var limit = AppDeadline();
        var root = stateDirectory.FullName;
        AuthorizeTestKey();
        var offer = new AppOffer("relay/lab/shell", 8022, 10022, null, [.. AppAccess.ReadKeys(new(root))], loadProfile ? 3 : 2)
        { Ssh = loadProfile ? new(true, ["DTS_EXAMPLE=approved"]) : null };
        var prompts = new List<string>();
        var review = CaptureApproval(prompts);
        await using var server = await review.ReviewAsync(offer, limit.Token);
        var message = prompts.Single();
        Assert.Contains("unrestricted SSH administrator access", message);
        Assert.Contains("Interactive shell:", message);
        var interpreter = new NativeSshServer(root, offer.Ssh, elevated: true).Interpreter.Executable;
        Assert.Contains($"Command interpreter: {interpreter}", message);
        if (loadProfile) Assert.Contains("DTS_EXAMPLE=approved", message);
        var sftp = Path.Combine(Environment.SystemDirectory, "OpenSSH", "sftp-server.exe");
        Assert.Contains(File.Exists(sftp) ? sftp : "SFTP: not installed", message);
        await using var replacement = await review.AdoptAsync(server.Grant, limit.Token);
        Assert.HasCount(1, prompts);
        var changed = server.Grant with { Digest = server.Grant.Digest.Replace(interpreter, "unknown.exe", StringComparison.Ordinal) };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => review.AdoptAsync(changed, limit.Token));
    }

    [TestMethod]
    public async Task WindowsAppReviewLocksTheTrustedExecutableAndRefusesAChangedImageOnHandoff()
    {
        using var deadline = AppDeadline();
        var ct = deadline.Token;
        AuthorizeTestKey();
        var keys = AppAccess.ReadKeys(new(stateDirectory.FullName));
        var program = HostedApp.FromCli([.. InteractiveProgram, "quoted \"argument\"\nsecond line"]);
        var offer = new AppOffer("relay/lab/blue-tunnel", 8022, 10022, program, [.. keys], AppOffer.CurrentVersion);
        var prompts = new List<string>();
        var review = CaptureApproval(prompts);
        await using var approved = await review.ReviewAsync(offer, ct);
        var message = prompts.Single();
        Assert.Contains("approved user", message);
        Assert.Contains("choice.exe", message);
        Assert.Contains("8022", message);
        Assert.Contains("ssh-rsa SHA256:", message);
        Assert.Contains(approved.Grant.Digest, message);
        Assert.DoesNotContain("\nsecond line", message);
        Assert.DoesNotContain(keys.Single().Blob, message);
        Assert.AreEqual(Environment.SystemDirectory, approved.Grant.Offer.App!.WorkingDirectory);
        await using var replacement = await review.AdoptAsync(approved.Grant, ct);
        Assert.AreEqual(1, prompts.Count);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => review.AdoptAsync(approved.Grant with { Digest = "changed" }, ct));
        var other = program with { Executable = Path.Combine(stateDirectory.FullName, "user-writable.exe") };
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => review.ReviewAsync(offer with { App = other }, ct));
        var deny = new WindowsAppReview(stateDirectory.FullName, Cli.Credentials, "test", (_, _) => Task.FromResult(false));
        await Assert.ThrowsAsync<OperationCanceledException>(() => deny.ReviewAsync(offer, ct));
    }
}
