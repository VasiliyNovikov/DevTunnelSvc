using DevTunnelSvc.Platform;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed class LinuxPlatformTests
{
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
        var platform = new LinuxPlatform("unused", (info, _) =>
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
        var config = Directory.CreateTempSubdirectory("devtunnel-userunit-");
        try
        {
            var (platform, calls) = RecordingManager(config);
            await platform.InstallAsync("/home/me/$path/100% ready/\"tunnel\"", false, CancellationToken.None);
            var unit = await File.ReadAllTextAsync(Path.Combine(config.FullName, "systemd", "user", "devtunnelsvc.service"));
            Assert.Contains("ExecStart=\"/home/me/$$path/100%% ready/\\\"tunnel\\\"\" run", unit);
            Assert.Contains("Restart=on-failure", unit);
            Assert.Contains("WantedBy=default.target", unit);
            Assert.AreEqual("--user daemon-reload;--user enable devtunnelsvc.service", string.Join(';', calls));
            Assert.ThrowsExactly<ArgumentException>(() => LinuxPlatform.UnitFile("/tmp/path\nExecStart=bad"));
            var offline = new LinuxPlatform(config.FullName, (_, _) => throw new IOException("systemd not available"));
            await Assert.ThrowsExactlyAsync<IOException>(() => offline.InstallAsync("/bin/new", false, CancellationToken.None));
        }
        finally { config.Delete(true); }
    }

    [TestMethod]
    public async Task RefreshUpdatesOnlyTheOwnedExecStartWithoutEnablingTheUnit()
    {
        const string exe = "/home/me/100% ready/devtunnelsvc";
        var config = Directory.CreateTempSubdirectory("devtunnel-refresh-");
        try
        {
            var (platform, calls) = RecordingManager(config);
            Task Refresh() => platform.InstallAsync(exe, true, CancellationToken.None);
            await Refresh();
            Assert.IsEmpty(config.GetFileSystemInfos());
            var unit = Path.Combine(config.CreateSubdirectory("systemd/user").FullName, "devtunnelsvc.service");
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
        finally { config.Delete(true); }
    }

    private static (LinuxPlatform Platform, List<string> Calls) RecordingManager(DirectoryInfo config)
    {
        List<string> calls = [];
        return (new(config.FullName, (info, _) =>
        {
            calls.Add(string.Join(' ', info.ArgumentList));
            return Task.FromResult(0);
        }), calls);
    }

    [TestMethod]
    public void AutomaticWorkerUsesASeparateUserUnitWithTheServiceEnvironment()
    {
        const string exe = "/home/a $user/dev tunnel";
        var linux = LinuxPlatform.AutoUpdateProcess(exe, "42", "/custom data", "/custom tmp");
        Assert.AreEqual("systemd-run", linux.FileName);
        CollectionAssert.AreEqual(new[] { "--user", "--quiet", "--collect", "--unit=devtunnelsvc-auto-update", "--setenv=XDG_DATA_HOME=/custom data",
            "--setenv=TMPDIR=/custom tmp", "--", exe, "__auto-update", "42" }, linux.ArgumentList.ToArray());
    }
}
