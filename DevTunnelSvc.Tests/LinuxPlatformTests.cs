using System.Diagnostics;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Updates;
using Tmds.Ssh;

namespace DevTunnelSvc.Tests;

public sealed partial class ServiceTests
{
    [TestMethod]
    public void DesktopProfileRetirementDoesNotFollowLinksOrRunForLinuxUsers()
    {
        var viewer = stateDirectory.CreateSubdirectory("viewer");
        var browser = viewer.CreateSubdirectory("EBWebView");
        var keep = Path.Combine(browser.FullName, "keep");
        File.WriteAllText(keep, "unrelated");
        UpdateMigrations.Run(stateDirectory.FullName, RecordEvent);
        Assert.IsTrue(File.Exists(keep));
        var desktop = stateDirectory.CreateSubdirectory("desktop");
        Directory.CreateSymbolicLink(Path.Combine(desktop.FullName, "viewer"), viewer.FullName);
        UpdateMigrations.Run(desktop.FullName, RecordEvent, MigrationTarget.ManagedDesktop);
        Assert.Contains("install --refresh", events.Single());
        Assert.IsTrue(File.Exists(keep));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SshBashLoadsLoginFilesOnlyWhenRequestedForShellAndExec(bool loadProfile)
    {
        using var deadline = AppDeadline();
        var ct = deadline.Token;
        var home = stateDirectory.FullName;
        File.WriteAllText(Path.Combine(home, ".bash_profile"), "export DTS_START=\"$dts_input:$DTS_INPUT\"\n");
        File.WriteAllText(Path.Combine(home, ".bashrc"), "export DTS_START=rc\n");
        await using var worker = CreateService(backend);
        string[] options = loadProfile ? ["--load-profile", "--env", "DTS_INPUT=fixture", "--env", "dts_input=login"] : [];
        var (port, identity, known) = await PublishSshAsync(worker, ct, options);
        var expected = loadProfile ? "login:fixture" : "unset";
        var check = "[[ -n $BASH_VERSION && ${DTS_START-unset} == " + expected + " ]] && exit 23; exit 71";
        using var client = await LoginAsync(port, identity, known, ct);
        using var command = await client.ExecuteAsync(check, ct);
        Assert.AreEqual(23, await command.GetExitCodeAsync(ct));
        using var next = await LoginAsync(port, identity, known, ct);
        using var shell = await next.ExecuteShellAsync(new ExecuteOptions { AllocateTerminal = true }, ct);
        await shell.WriteAsync(check + "\r", ct);
        Assert.AreEqual(23, await shell.GetExitCodeAsync(ct));
    }
}

[TestClass]
public sealed class LinuxPlatformTests
{
    [TestMethod]
    public async Task CompletionIsDiscoverableWithoutRunningAService()
    {
        var actions = Cli.NoLocalActions with { PlatformCommands = [ShellCompletion.Command()] };
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.AreEqual(0, await Cli.RunAsync(["--help"], output, error, actions: actions));
        Assert.Contains("completion", output.ToString());
        output.GetStringBuilder().Clear();
        Assert.AreEqual(0, await Cli.RunAsync(["completion", "--help"], output, error, actions: actions));
        foreach (var shell in new[] { "bash", "zsh", "fish" }) Assert.Contains(shell, output.ToString());
        Assert.IsEmpty(error.ToString());
        output.GetStringBuilder().Clear();
        Assert.AreEqual(2, await Cli.RunAsync(["completion", "unknown"], output, error, actions: actions));
        Assert.IsEmpty(output.ToString());
        Assert.Contains("Invalid arguments", error.ToString());
    }

    [TestMethod]
    public async Task BashCompletesOnlyPublicTokensInTheCurrentCommand()
    {
        const string exercise = """
            PATH=$COMPLETION_TEST_BIN
            source <(devtunnelsvc completion bash)
            read -r _ _ handler _ < <(complete -p devtunnelsvc)
            suggest() {
                COMP_CWORD=$1; shift
                COMP_WORDS=(devtunnelsvc "$@")
                "$handler" devtunnelsvc "${COMP_WORDS[COMP_CWORD]}" "${COMP_WORDS[COMP_CWORD-1]}"
                printf '<%s>\n' "${COMPREPLY[*]}"
            }
            suggest 1 au
            suggest 2 auto-update en
            suggest 2 update --f --check
            suggest 4 host-app lab/demo:22 --mode i
            suggest 1 __
            suggest 2 update --update-worker
            """;
        var bash = new ProcessStartInfo("/bin/bash", ["--noprofile", "--norc", "-euc", exercise]);
        bash.Environment.Remove("BASH_ENV");
        Assert.AreEqual("<auto-update>\n<enable>\n<--force>\n<independent>\n<>\n<>\n", await Cli.CompleteInShellAsync(bash));
    }

    private static LoginDesktop Desktop(string? x11, string? wayland, string? browser = null) =>
        LinuxDesktop.Create(key => key switch { "DISPLAY" => x11, "WAYLAND_DISPLAY" => wayland, "BROWSER" => browser, _ => null });

    [TestMethod]
    [DataRow(":0", null, null, "xdg-open")]
    [DataRow(null, "wayland-0", null, "xdg-open")]
    [DataRow(null, null, "/opt/browser bridge/open", "/opt/browser bridge/open")]
    [DataRow(":0", null, "/opt/browser", "/opt/browser")]
    [DataRow(null, null, null, null)]
    public void BrowserUsesAnAvailableHandlerOrLeavesHeadlessLoginManual(string? x11, string? wayland, string? browser, string? expected)
    {
        var page = new Uri("https://github.com/login/device");
        var launcher = Desktop(x11, wayland, browser).Browser(page);
        if (expected is null) { Assert.IsNull(launcher); return; }
        Assert.IsNotNull(launcher);
        Assert.AreEqual(expected, launcher.FileName);
        Assert.AreEqual(page.AbsoluteUri, launcher.ArgumentList.Single());
        Assert.IsFalse(launcher.UseShellExecute);
    }

    [TestMethod]
    [DataRow(null, "wayland-0", "wl-copy --type text/plain")]
    [DataRow(":0", null, "xclip -selection clipboard -in;xsel --clipboard --input")]
    [DataRow(":0", "wayland-0", "wl-copy --type text/plain;xclip -selection clipboard -in;xsel --clipboard --input")]
    [DataRow(null, null, "")]
    public void ClipboardUsesAvailableDesktopWriters(string? x11, string? wayland, string expected)
    {
        var writers = Desktop(x11, wayland).ClipboardWriters();
        Assert.AreEqual(expected, string.Join(';', writers.Select(w => string.Join(' ', w.ArgumentList.Prepend(w.FileName)))));
    }

    [TestMethod]
    public async Task StartUsesTheUserUnitAndReportsSystemctlFailures()
    {
        var exit = 0;
        var calls = 0;
        var platform = new LinuxPlatform("unused", "unused", (info, _) =>
        {
            calls++;
            Assert.AreEqual("systemctl", info.FileName);
            Assert.AreEqual("--user start devtunnelsvc.service", string.Join(' ', info.ArgumentList));
            return Task.FromResult(exit);
        });
        Task<string> Start() => ServiceLifetime.StartAsync(platform.ProbeBeforeLaunch, _ => Task.FromResult("ready"),
            platform.LaunchServiceAsync, CancellationToken.None);
        Assert.AreEqual("ready", await Start());
        exit = 17;
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(Start);
        Assert.AreEqual("systemctl --user start failed (17).", failure.Message);
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    public async Task LinuxInstallRegistersTheQuotedExecutableInTheUserManager()
    {
        var home = Directory.CreateTempSubdirectory("devtunnel-userunit-");
        try
        {
            var (platform, calls) = RecordingManager(home);
            await platform.InstallAsync("/home/me/$path/100% ready/\"tunnel\"", false, CancellationToken.None);
            var unit = await File.ReadAllTextAsync(Path.Combine(home.FullName, "config/systemd/user/devtunnelsvc.service"));
            Assert.Contains("ExecStart=\"/home/me/$$path/100%% ready/\\\"tunnel\\\"\" run", unit);
            Assert.Contains("Restart=on-failure", unit);
            Assert.Contains("WantedBy=default.target", unit);
            Assert.AreEqual("--user daemon-reload;--user enable devtunnelsvc.service", string.Join(';', calls));
            Assert.ThrowsExactly<ArgumentException>(() => LinuxPlatform.UnitFile("/tmp/path\nExecStart=bad"));
            var offline = new LinuxPlatform(home.FullName, home.FullName, (_, _) => throw new IOException("systemd not available"));
            await Assert.ThrowsExactlyAsync<IOException>(() => offline.InstallAsync("/bin/new", false, CancellationToken.None));
        }
        finally { home.Delete(true); }
    }

    [TestMethod]
    public async Task RefreshUpdatesOnlyTheOwnedExecStartWithoutEnablingTheUnit()
    {
        const string exe = "/home/me/100% ready/devtunnelsvc";
        var home = Directory.CreateTempSubdirectory("devtunnel-refresh-");
        try
        {
            var (platform, calls) = RecordingManager(home);
            Task Refresh() => platform.InstallAsync(exe, true, CancellationToken.None);
            await Refresh();
            Assert.IsFalse(Directory.Exists(Path.Combine(home.FullName, "config/systemd")));
            var unit = Path.Combine(home.CreateSubdirectory("config/systemd/user").FullName, "devtunnelsvc.service");
            File.CreateSymbolicLink(unit, "/dev/null");
            await Refresh();
            Assert.AreEqual("/dev/null", new FileInfo(unit).LinkTarget);
            File.Delete(unit);
            var custom = LinuxPlatform.UnitFile(exe).Replace("Restart=on-failure", "Environment=KEEP=1\nRestart=no", StringComparison.Ordinal);
            var foreign = custom.Replace("devtunnelsvc\"", "other\"", StringComparison.Ordinal);
            await File.WriteAllTextAsync(unit, foreign);
            await Refresh();
            Assert.AreEqual(foreign, await File.ReadAllTextAsync(unit));
            Assert.IsEmpty(calls);

            await File.WriteAllTextAsync(unit, custom.Replace("\" run", "\" obsolete --args", StringComparison.Ordinal));
            await Refresh();
            Assert.AreEqual(custom, await File.ReadAllTextAsync(unit));
            Assert.AreEqual("--user daemon-reload", calls.Single());
        }
        finally { home.Delete(true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InstallAndUpdateRefreshReplaceStaleCompletionsAndAddMissingShells(bool refreshOnly)
    {
        var home = Directory.CreateTempSubdirectory("devtunnel-completion-install-");
        try
        {
            var (platform, calls) = RecordingManager(home);
            var stale = home.CreateSubdirectory("data/bash-completion/completions");
            await File.WriteAllTextAsync(Path.Combine(stale.FullName, "devtunnelsvc.bash"), "# old release\n");
            await platform.InstallAsync("/opt/devtunnelsvc", refreshOnly, CancellationToken.None);
            if (refreshOnly) Assert.IsEmpty(calls, "Completion refresh must also work without a systemd unit.");

            var actions = Cli.NoLocalActions with { PlatformCommands = [ShellCompletion.Command()] };
            foreach (var (shell, file) in new[] { ("bash", "data/bash-completion/completions/devtunnelsvc.bash"),
                ("zsh", "data/zsh/site-functions/_devtunnelsvc"), ("fish", "config/fish/completions/devtunnelsvc.fish") })
            {
                using var expected = new StringWriter();
                Assert.AreEqual(0, await Cli.RunAsync(["completion", shell], expected, TextWriter.Null, actions: actions));
                Assert.AreEqual(expected.ToString(), await File.ReadAllTextAsync(Path.Combine(home.FullName, file)));
            }
        }
        finally { home.Delete(true); }
    }

    [TestMethod]
    public async Task CompletionRefreshPreservesSymbolicLinksAndTheirTargets()
    {
        var home = Directory.CreateTempSubdirectory("devtunnel-completion-link-");
        try
        {
            var target = Path.Combine(home.FullName, "custom.fish");
            await File.WriteAllTextAsync(target, "# custom\n");
            var link = Path.Combine(home.CreateSubdirectory("config/fish/completions").FullName, "devtunnelsvc.fish");
            File.CreateSymbolicLink(link, target);
            var (platform, _) = RecordingManager(home);
            var error = await Assert.ThrowsExactlyAsync<IOException>(() => platform.InstallAsync("/app/devtunnelsvc", true, CancellationToken.None));
            Assert.Contains("symbolic link", error.Message);
            Assert.AreEqual(target, new FileInfo(link).LinkTarget);
            Assert.AreEqual("# custom\n", await File.ReadAllTextAsync(target));
        }
        finally { home.Delete(true); }
    }

    private static (LinuxPlatform Platform, List<string> Calls) RecordingManager(DirectoryInfo home)
    {
        List<string> calls = [];
        return (new(Path.Combine(home.FullName, "config"), Path.Combine(home.FullName, "data"), (info, _) =>
        {
            calls.Add(string.Join(' ', info.ArgumentList));
            return Task.FromResult(0);
        }), calls);
    }

    [TestMethod]
    public void AutomaticWorkerUsesASeparateUserUnitWithTheServiceEnvironment()
    {
        const string exe = "/home/a $user/dev tunnel";
        var platform = new LinuxPlatform("/custom config", "/custom data", (_, _) => throw new AssertFailedException());
        var linux = platform.AutoUpdateProcess(exe, "42", "/custom tmp");
        Assert.AreEqual("systemd-run", linux.FileName);
        CollectionAssert.AreEqual(new[] { "--user", "--quiet", "--collect", "--unit=devtunnelsvc-auto-update", "--setenv=XDG_CONFIG_HOME=/custom config",
            "--setenv=XDG_DATA_HOME=/custom data", "--setenv=TMPDIR=/custom tmp", "--", exe, "__auto-update", "42" }, linux.ArgumentList.ToArray());
    }
}
