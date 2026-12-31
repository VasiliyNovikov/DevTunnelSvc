using System.Collections.Specialized;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Tests;

internal sealed class HttpStub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpClientHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    internal static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    internal static HttpClient Respond(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new HttpStub((request, _) => Task.FromResult(respond(request))));
    internal static readonly string RelayToken = new('a', 64);
    internal static HttpResponseMessage RelayAccess() => Json($$"""{"token":"{{RelayToken}}","expiresIn":900}""");
    internal static HttpClient OfflineRelay() => Respond(request => request.RequestUri!.AbsolutePath == RelayApi.Exchange
        ? RelayAccess() : throw new AssertFailedException("Unexpected relay request."));
    internal static HttpClient ReleaseMetadata(Func<string> metadata) => Respond(request =>
    {
        Assert.AreEqual("api.github.com", request.RequestUri!.Host, "No asset should be downloaded.");
        return Json(metadata());
    });

    internal static async Task<NameValueCollection> GitHubFormAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.AreEqual(HttpMethod.Post, request.Method);
        var fields = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
        Assert.AreEqual(RelayApi.ClientId, fields["client_id"]);
        return fields;
    }
}

[TestClass]
public sealed class HttpTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LoginDisplaysOnlyTheUserCodeAndHonorsPollingBackoff(bool clipboardAvailable)
    {
        Queue<string> replies = new(["""{"device_code":"private-code","user_code":"ABCD-1234","verification_uri":"https://untrusted.invalid/","interval":2,"expires_in":900}""",
            """{"error":"authorization_pending"}""", """{"error":"slow_down"}""",
            """{"access_token":"private-token","expires_in":28800,"refresh_token":"private-refresh","refresh_token_expires_in":15897600}"""]);
        using var http = new HttpClient(new HttpStub(async (r, ct) =>
        {
            var form = await HttpStub.GitHubFormAsync(r, ct);
            Assert.AreEqual("github.com", r.RequestUri!.Host);
            Assert.AreEqual("application/json", r.Headers.Accept.Single().MediaType);
            if (r.RequestUri.AbsolutePath.EndsWith("/access_token", StringComparison.Ordinal))
            {
                Assert.AreEqual("private-code", form["device_code"]);
                Assert.AreEqual("urn:ietf:params:oauth:grant-type:device_code", form["grant_type"]);
            }
            else
            {
                Assert.AreEqual("/login/device/code", r.RequestUri.AbsolutePath);
                Assert.AreEqual("offline_access", form["scope"]);
            }
            return HttpStub.Json(replies.Dequeue());
        }));
        List<double> delays = [];
        using var output = new StringWriter();
        CancellationToken browserWait = default;
        List<string> clipboardWrites = [];
        var oauth = new DeviceLogin(http, (d, _) => { delays.Add(d.TotalSeconds); return Task.CompletedTask; }, (page, ct) =>
        {
            Assert.AreEqual("ABCD-1234", clipboardWrites.Single(), "Only the user code should reach the clipboard, before browser launch.");
            Assert.Contains("ABCD-1234", output.ToString());
            Assert.Contains(clipboardAvailable ? "Code copied to the clipboard" : "Clipboard unavailable", output.ToString());
            Assert.AreEqual("https://github.com/login/device", page.AbsoluteUri);
            browserWait = ct;
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }, (value, _) =>
        {
            clipboardWrites.Add(value);
            return Task.FromResult(clipboardAvailable);
        });
        var before = DateTimeOffset.UtcNow;
        var signIn = await oauth.SignInAsync(output, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("private-token", signIn.AccessToken);
        Assert.AreEqual("private-refresh", signIn.RefreshToken);
        Assert.IsTrue(signIn.ExpiresAt >= before.AddHours(8) && signIn.ExpiresAt <= DateTimeOffset.UtcNow.AddHours(8));
        Assert.IsTrue(signIn.RefreshExpiresAt >= before.AddSeconds(15897600) && signIn.RefreshExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(15897600));
        Assert.IsTrue(browserWait.IsCancellationRequested, "Login must finish without waiting for the user to close the browser.");
        AssertManualLogin(output);
        Assert.HasCount(1, clipboardWrites);
        CollectionAssert.AreEqual(new double[] { 2, 2, 7 }, delays);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnavailableOrFailingBrowserLeavesManualLoginUsable(bool missingLauncher)
    {
        using var http = DeviceFlow("""{"device_code":"private-code","user_code":"ABCD-1234","expires_in":900}""", """{"access_token":"private-token"}""");
        using var output = new StringWriter();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oauth = new DeviceLogin(http, (_, ct) => attempted.Task.WaitAsync(ct), async (page, ct) =>
        {
            var launcher = missingLauncher ? new ProcessStartInfo(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")))
                : PlatformTests.ExitWithSeven();
            var desktop = new LoginDesktop(_ => launcher, () => throw new AssertFailedException("Unexpected clipboard access."));
            try { await desktop.OpenAsync(page, ct); }
            finally { attempted.SetResult(); }
        });
        Assert.AreEqual(new GitHubCredential("private-token"), await oauth.SignInAsync(output, limit.Token));
        AssertManualLogin(output);
        Assert.Contains("Could not open the browser", output.ToString());
    }

    private static void AssertManualLogin(StringWriter output)
    {
        var text = output.ToString();
        Assert.Contains("https://github.com/login/device", text);
        Assert.Contains("ABCD-1234", text);
        Assert.DoesNotContain("private", text);
    }

    private static HttpClient DeviceFlow(string code, string token) =>
        HttpStub.Respond(r => HttpStub.Json(r.RequestUri!.AbsolutePath.EndsWith("/code", StringComparison.Ordinal) ? code : token));

    [TestMethod]
    [DataRow("""{"error":"access_denied"}""")]
    [DataRow("""{"error":"expired_token"}""")]
    public async Task LoginFailsOnDenialOrExpiry(string reply)
    {
        using var http = DeviceFlow("""{"device_code":"code","user_code":"ABCD","expires_in":900}""", reply);
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            new DeviceLogin(http, (_, _) => Task.CompletedTask).SignInAsync(TextWriter.Null, CancellationToken.None));
        Assert.Contains(JsonElement.Parse(reply).GetProperty("error").GetString()!, failure.Message);
    }

    [TestMethod]
    public async Task FreshHelperImageIsVerifiedAndNeverOverwritesAnExistingBundle()
    {
        var stage = Directory.CreateTempSubdirectory("devtunnel-helper-");
        try
        {
            var image = Path.Combine(stage.FullName, "devtunnelsvc.exe");
            var payload = "isolated helper fixture"u8.ToArray();
            var asset = Package(payload);
            var hash = "sha256:mismatch";
            using var http = ReleaseClient(() => Metadata("v3.2.1", asset, hash), _ => Download(asset));
            var releases = new ReleaseUpdate(http);
            async Task StageAsync()
            {
                var release = await releases.LatestAsync(CancellationToken.None);
                await releases.DownloadImageAsync(release, image, true, CancellationToken.None);
            }
            await Assert.ThrowsExactlyAsync<InvalidDataException>(StageAsync);
            Assert.IsEmpty(stage.GetFiles());
            hash = Digest(asset);
            await StageAsync();
            CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(image));
            await Assert.ThrowsExactlyAsync<IOException>(StageAsync);
            Assert.HasCount(1, stage.GetFiles());
        }
        finally { stage.Delete(true); }
    }

    [TestMethod]
    public async Task UpdaterVerifiesAssetsBeforeReplacingAnExecutable()
    {
        var directory = Directory.CreateTempSubdirectory("devtunnel-update-");
        var exe = Path.Combine(directory.FullName, "installed");
        var content = Encoding.UTF8.GetBytes("replacement binary");
        var download = Package(content);
        var digest = "wrong";
        var downloads = 0;
        using var http = ReleaseClient(() => Metadata("v1.2.3", download, digest), uri =>
        {
            Assert.AreEqual($"https://github.com/VasiliyNovikov/DevTunnelSvc/releases/download/v1.2.3/{AssetName}", uri.AbsoluteUri);
            downloads++;
            return Download(download);
        });
        var update = new ReleaseUpdate(http);
        var refreshes = 0;
        var target = new ReleaseTarget(exe, () => new MemoryStream(), async _ =>
        {
            CollectionAssert.AreEqual(content, await File.ReadAllBytesAsync(exe));
            refreshes++;
        });
        try
        {
            await File.WriteAllTextAsync(exe, "original");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var check = await update.RunAsync("1.2.3-rc.1", NoInstallation, true, CancellationToken.None);
            Assert.Contains("v1.2.3", check);
            Assert.AreEqual(0, downloads);
            await Assert.ThrowsExactlyAsync<IOException>(() => update.RunAsync("1.2.2", target with { AcquireLease = () => throw new IOException("in use") }, false, CancellationToken.None));
            Assert.AreEqual(0, downloads);
            Assert.Contains("SHA-256", (await Assert.ThrowsExactlyAsync<InvalidDataException>(() => update.RunAsync("1.2.2", target, false, CancellationToken.None))).Message);
            Assert.AreEqual("original", await File.ReadAllTextAsync(exe));
            Assert.HasCount(1, directory.GetFiles());
            digest = Digest(download);
            var result = await update.RunAsync("1.2.2", target, false, CancellationToken.None);
            Assert.Contains("Installed v1.2.3", result);
            CollectionAssert.AreEqual(content, await File.ReadAllBytesAsync(exe));
            if (!OperatingSystem.IsWindows())
                Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserExecute, File.GetUnixFileMode(exe));
            Assert.AreEqual(2, downloads);
            Assert.Contains("up to date", await update.RunAsync("1.3.0", NoInstallation, false, CancellationToken.None));
            Assert.AreEqual(1, refreshes);
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    [DataRow(true, true, true)]
    [DataRow(true, true, false)]
    [DataRow(false, true, true)]
    [DataRow(false, true, false)]
    [DataRow(false, false, true)]
    [DataRow(false, false, false)]
    public async Task UpdatesInstallTheSelectedVerifiedReleaseAndLeaveTheServiceRunning(bool tray, bool initiallyRunning, bool validDigest)
    {
        var directory = Directory.CreateTempSubdirectory("devtunnel-tray-update-");
        var exe = Path.Combine(directory.FullName, "installed");
        var bytes = "replacement"u8.ToArray();
        var archive = Package(bytes);
        var digest = validDigest ? Digest(archive) : "sha256:wrong";
        var running = initiallyRunning;
        var checks = 0;
        var confirms = 0;
        var starts = 0;
        var leases = 0;
        using var http = ReleaseClient(() =>
        {
            Assert.AreEqual(initiallyRunning, running);
            checks++;
            return Metadata("v2.0.0", archive, digest);
        }, uri =>
        {
            Assert.IsFalse(running);
            Assert.AreEqual($"https://github.com/VasiliyNovikov/DevTunnelSvc/releases/download/v2.0.0/{AssetName}", uri.AbsoluteUri);
            return Download(archive);
        });
        try
        {
            await File.WriteAllTextAsync(exe, "original");
            bool Confirm(string question) { Assert.IsTrue(running); Assert.Contains("v2.0.0", question); confirms++; return true; }
            async Task Start()
            {
                using var lease = InstanceLease.Acquire(directory.FullName);
                Assert.AreEqual(validDigest ? "replacement" : "original", await File.ReadAllTextAsync(exe));
                starts++;
                running = true;
            }
            Task<string> Send(Request request, CancellationToken _)
            {
                if (!running) throw new IOException("not listening", new TimeoutException());
                if (request.Command == "service-pid") return Task.FromResult("42");
                Assert.AreEqual(new Request("shutdown-for-update", ServicePid: 42), request);
                running = false;
                return Task.FromResult("stopping");
            }
            IDisposable Lease()
            {
                Assert.IsFalse(running);
                if (++leases == 1 && initiallyRunning && !tray) throw new IOException("shutdown is finishing");
                return InstanceLease.Acquire(directory.FullName);
            }
            var target = new ReleaseTarget(exe, Lease, _ => Task.CompletedTask);
            var updater = new ReleaseUpdate(http, new(Send, Start));
            var menu = new TrayUpdate(t => updater.FindNewerAsync("1.0.0", t), text => Task.FromResult(Confirm(text)),
                _ => { running = false; return Task.CompletedTask; }, (release, t) => updater.ApplyAsync(release, target, t), Start);
            async Task<string?> Update() => tray ? await menu.RunAsync("1.0.0", CancellationToken.None)
                : await updater.RunAsync("1.0.0", target, false, CancellationToken.None);
            if (validDigest)
                Assert.AreEqual(initiallyRunning ? "Installed v2.0.0 and restarted DevTunnelSvc."
                    : "Installed v2.0.0 and started DevTunnelSvc.", await Update());
            else
            {
                var failure = (await Assert.ThrowsExactlyAsync<InvalidOperationException>(Update)).Message;
                Assert.Contains("SHA-256", failure);
                Assert.EndsWith(initiallyRunning ? "The service was restarted." : "The service was started.", failure);
            }
            Assert.AreEqual(1, checks);
            Assert.AreEqual(tray ? 1 : 0, confirms, "Only the tray asks; update --force runs unattended.");
            Assert.AreEqual(1, starts);
            Assert.IsTrue(running);
            Assert.AreEqual(validDigest ? "replacement" : "original", await File.ReadAllTextAsync(exe));
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    [DataRow("2.0.0", false, "up to date")]
    [DataRow("3.0.0", false, "up to date")]
    [DataRow("1.0.0", true, "Available: v2.0.0")]
    public async Task ForceIsReadOnlyForACurrentReleaseOrCheck(string installed, bool check, string expected)
    {
        var handoff = new UpdateHandoff((_, _) => throw new AssertFailedException("The service must not be contacted."),
            () => throw new AssertFailedException("The service must not be started."));
        using var http = HttpStub.ReleaseMetadata(() => """{"tag_name":"v2.0.0","assets":[]}""");
        var result = await new ReleaseUpdate(http, handoff).RunAsync(installed, NoInstallation, check, CancellationToken.None);
        Assert.Contains(expected, result);
    }

    [TestMethod]
    public async Task ReleaseChecksAndTrayExplainOnlyTheBreakingChangesBeingInstalled()
    {
        const string notes = """
            ## Breaking changes by version

            - v2.1.0: Not released yet.
            - v2.0.0: Port syntax changed. Use name:port.
            - v1.10.0: Old aliases are gone. Pick a new alias.
            - v1.9.0: Already installed.

            ## What's Changed
            - v1.11.0: Unrelated generated notes.
            """;
        using var http = HttpStub.ReleaseMetadata(() => JsonSerializer.Serialize(new
        {
            tag_name = "v2.0.0",
            assets = Array.Empty<string>(),
            body = notes.ReplaceLineEndings("\r\n")
        }));
        var updater = new ReleaseUpdate(http);
        var check = await updater.RunAsync("1.9.0", NoInstallation, true, CancellationToken.None);
        Assert.Contains("Available: v2.0.0", check);
        Assert.Contains("Breaking changes", check);
        Assert.Contains("v2.0.0: Port syntax changed. Use name:port.", check);
        Assert.Contains("v1.10.0: Old aliases are gone. Pick a new alias.", check);
        Assert.DoesNotContain("Not released", check);
        Assert.DoesNotContain("Already installed", check);
        Assert.DoesNotContain("Unrelated", check);

        var question = "";
        var tray = new TrayUpdate(ct => updater.FindNewerAsync("2.0.0-rc.1", ct),
            text => { question = text; return Task.FromResult(false); },
            _ => throw new AssertFailedException(), (_, _) => throw new AssertFailedException(), () => throw new AssertFailedException());
        Assert.IsNull(await tray.RunAsync("2.0.0-rc.1", CancellationToken.None));
        Assert.Contains("Use name:port.", question);
        Assert.DoesNotContain("Old aliases", question);
    }

    [TestMethod]
    public void EachPublishedNoticeCanBeDisplayedByTheUpdater()
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "breaking-changes.txt"));
        var entries = lines.Skip(1).Where(line => line.Length != 0).ToArray();
        Assert.IsNotEmpty(entries);
        foreach (var entry in entries)
        {
            var tag = entry.Split(':')[0].TrimStart('-', ' ');
            var release = new ReleaseInfo(tag, [], Body: $"{lines[0]}\n\n{entry}");
            Assert.Contains(entry, release.Describe("Available", "0.0.0-dev"), "Check the format in docs/breaking-changes.txt.");
        }
    }

    [TestMethod]
    public void OnlyTheOlderManagedComponentNeedsToCrossABreakingVersion()
    {
        var release = new ReleaseInfo("v3.1.0", [], Body: "## Breaking changes by version\n- v3.0.0: Reconfigure startup.");
        var prompt = UpdateHandoff.Question("3.0.0", release, "2.9.0");
        Assert.Contains("client: 2.9.0, service: 3.0.0", prompt);
        Assert.Contains("Reconfigure startup.", prompt);
        Assert.Contains("Reconfigure startup.", UpdateHandoff.Question("2.9.0", release, "3.0.0"));
        Assert.AreEqual("Available", release.Describe("Available", "3.0.0", "3.0.1"));
    }

    [TestMethod]
    public void InvalidOrUnsafeReleaseTextIsNotPrintedAndLongListsLinkToFullNotes()
    {
        var release = new ReleaseInfo("v2.0.0", [], Body: """
            ## Breaking changes by version
            - v01.0.1: Noncanonical tag.
            - v1.2: Missing patch.
            - v2.0.0: Unsafe text
            """ + "\u001b[2J\n- v2.0.0: " + new string('x', 513));
        Assert.AreEqual("Check", release.Describe("Check", "1.0.0"));
        var longList = release with { Body = release.Body + string.Concat(Enumerable.Repeat("\n- v1.0.1: " + new string('z', 512), 16)) };
        var result = longList.Describe("Check", "1.0.0");
        Assert.Contains("v1.0.1", result);
        Assert.Contains("https://github.com/VasiliyNovikov/DevTunnelSvc/releases", result);
        Assert.IsLessThan(4200, result.Length);
    }

    [TestMethod]
    public async Task AServiceThatNeverReleasesItsLeaseSurfacesTheLockErrorAfterABoundedWait()
    {
        var elapsed = TimeSpan.Zero;
        var failure = await Assert.ThrowsExactlyAsync<IOException>(() => UpdateHandoff.WaitForLeaseAsync(
            () => throw new IOException("in use"), interval =>
            {
                Assert.IsGreaterThan(TimeSpan.Zero, interval);
                elapsed += interval;
                Assert.IsLessThanOrEqualTo(TimeSpan.FromSeconds(30), elapsed);
                return Task.CompletedTask;
            }));
        Assert.AreEqual("in use", failure.Message);
        Assert.AreEqual(TimeSpan.FromSeconds(30), elapsed);
    }

    [TestMethod]
    public async Task ChangedReleaseIsRejectedBeforeTheWorkerStopsTheService()
    {
        using var http = HttpStub.ReleaseMetadata(() => """{"tag_name":"v3.0.0","assets":[]}""");
        var updater = new ReleaseUpdate(http, new((_, _) => throw new AssertFailedException(), () => throw new AssertFailedException()));
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => updater.RunAsync("1.0.0", NoInstallation, false,
            CancellationToken.None, "v2.0.0"));
        Assert.Contains("latest release changed", failure.Message);
    }

    [TestMethod]
    [DataRow(true, true, 0, false)]
    [DataRow(true, false, 0, false)]
    [DataRow(false, true, 0, false)]
    [DataRow(true, true, 23, false)]
    [DataRow(true, true, 0, true)]
    [DataRow(true, false, 0, true)]
    public async Task CopiedCliInstallsOnlyAtTheOriginalPathAndRestartsOnlyForForce(bool force, bool validDigest, int refreshExit, bool automatic)
    {
        var root = Directory.CreateTempSubdirectory("devtunnel-copied-cli-");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pipe = $"devtunnel-copy-{Guid.NewGuid():N}";
        var installed = Path.Combine(root.FullName, "installed");
        var copy = UpdateWorkerTests.WorkerPath(root);
        var state = root.CreateSubdirectory("state").FullName;
        var replacement = "verified image"u8.ToArray();
        var asset = Package(replacement);
        var digest = validDigest ? Digest(asset) : "sha256:invalid";
        const string body = "## Breaking changes by version\n\n- v1.5.0: Update saved scripts.";
        using var http = ReleaseClient(() => Metadata("v2.0.0", asset, digest, body), _ => Download(asset));
        var background = Cli.NoBackgroundUpdates with { Clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider() };
        if (automatic) new AutoUpdateFile(state).Save(true, background.Clock.GetUtcNow());
        var server = force ? ServiceLifetime.RunAsync(TextWriter.Null, pipe, state, new(state), background,
            Cli.Credentials, HttpStub.OfflineRelay, limit.Token) : Task.CompletedTask;
        try
        {
            File.WriteAllText(installed, "original");
            File.Copy(installed, copy);
            List<string> commands = [];
            Task<int> Run(ProcessStartInfo info, CancellationToken t)
            {
                Assert.AreEqual(installed, info.FileName, "Never start a service from the disposable copy.");
                Assert.IsTrue(info.CreateNoWindow && t.CanBeCanceled);
                Assert.IsTrue(info.StandardOutputHandle is { IsClosed: false, IsInvalid: false });
                Assert.IsFalse(info.RedirectStandardError);
                Assert.IsNull(info.StandardErrorHandle, "Keep restart diagnostics on the caller's stderr.");
                var command = string.Join(' ', info.ArgumentList);
                commands.Add(command);
                if (command == "install --refresh")
                {
                    Assert.AreEqual("verified image", File.ReadAllText(installed));
                    Assert.ThrowsExactly<IOException>(() => InstanceLease.Acquire(state));
                    return Task.FromResult(refreshExit);
                }
                using var free = InstanceLease.Acquire(state);
                return Task.FromResult(0);
            }
            var parent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var flow = new CliUpdate(http, "1.0.0", () => new(copy, state, pipe, Run, () => parent.Task));
            Task<string> Apply() => flow.RunAsync(new(false, force, "v2.0.0", automatic ? Environment.ProcessId : null), limit.Token);
            if (refreshExit != 0) Assert.Contains("startup registration refresh exited with code 23", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(Apply)).Message);
            else if (validDigest) Assert.Contains(force ? "restarted" : "Run 'devtunnelsvc start'", await Apply());
            else Assert.Contains("SHA-256", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(Apply)).Message);
            Assert.AreEqual("original", File.ReadAllText(copy));
            Assert.AreEqual(validDigest ? "verified image" : "original", File.ReadAllText(installed));
            if (validDigest) Assert.AreEqual("install --refresh", commands[0]);
            Assert.AreEqual(force ? "start,status" : "", string.Join(',', commands.Skip(validDigest ? 1 : 0)));
            // The worker can release its lease before it finishes appending its shutdown event.
            await server.WaitAsync(limit.Token);
            var log = File.ReadAllText(Path.Combine(state, "app.log"));
            Assert.DoesNotContain("Update saved scripts.", log);
            using var notifications = new StringWriter();
            CliUpdate.ShowPending(["status"], () => state, notifications);
            if (automatic && validDigest) Assert.Contains("v1.5.0: Update saved scripts.", notifications.ToString());
            else Assert.IsEmpty(notifications.ToString());
            Assert.IsFalse(File.Exists(Path.Combine(state, "update.log")));
            if (force)
            {
                Assert.Contains("[service] Control pipe ready.", log);
                Assert.Contains("[update] Verifying the selected release", log);
                Assert.Contains(automatic ? $"Requesting automatic update of service PID {Environment.ProcessId}" : $"Stopping service PID {Environment.ProcessId}", log);
                Assert.Contains("Installing verified release", log);
                Assert.Contains("Launching installed start command", log);
                Assert.Contains("start exit code: 0", log);
                Assert.Contains("status exit code: 0", log);
                Assert.Contains(refreshExit != 0 ? "refresh exit code: 23" : validDigest ? "Installed v2.0.0." : "Install failed: InvalidDataException", log);
            }
            else Assert.DoesNotContain("Stopping", log);
        }
        finally { await limit.CancelAsync(); await server; root.Delete(true); }
    }

    [TestMethod]
    public async Task ForceCannotStopAnInvalidOrReplacedServiceOrIgnoreCancellation()
    {
        using var cancel = new CancellationTokenSource();
        var target = "0";
        var cancelAfterLookup = false;
        Task<string> Send(Request r, CancellationToken _)
        {
            if (r.Command == "service-pid")
            {
                if (cancelAfterLookup) cancel.Cancel();
                return Task.FromResult(target);
            }
            Assert.AreEqual(new Request("shutdown-for-update", ServicePid: 42), r);
            throw new InvalidOperationException("instance has changed");
        }
        var handoff = new UpdateHandoff(Send, () => throw new AssertFailedException("A service that was not stopped must not be started."));
        Task<string> Run() => handoff.ApplyAsync("v2.0.0", _ => throw new AssertFailedException(), cancel.Token);
        Assert.Contains("invalid process ID", (await Assert.ThrowsExactlyAsync<InvalidDataException>(Run)).Message);
        target = "invalid";
        await Assert.ThrowsExactlyAsync<InvalidDataException>(Run);
        target = "42";
        Assert.Contains("instance has changed", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(Run)).Message);
        cancelAfterLookup = true;
        await Assert.ThrowsAsync<OperationCanceledException>(Run);
    }

    [TestMethod]
    public async Task CancellationDuringShutdownStillRestartsTheOriginalInstallation()
    {
        using var cancel = new CancellationTokenSource();
        var restarts = 0;
        var handoff = new UpdateHandoff((request, t) =>
        {
            if (request.Command == "service-pid") return Task.FromResult("42");
            cancel.Cancel();
            t.ThrowIfCancellationRequested();
            return Task.FromResult("stopping");
        }, () => { restarts++; return Task.CompletedTask; });
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => handoff.ApplyAsync("v2.0.0",
            t => { t.ThrowIfCancellationRequested(); throw new AssertFailedException(); }, cancel.Token));
        Assert.IsInstanceOfType<OperationCanceledException>(failure.InnerException);
        Assert.AreEqual(1, restarts);
    }

    [TestMethod]
    public async Task InvalidPackagesAndVersionsFailClosed()
    {
        using var invalid = new MemoryStream(Zip("../devtunnelsvc.exe", [1]));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ReleaseUpdate.UnpackAsync(invalid, Stream.Null, CancellationToken.None));
        using var input = new MemoryStream([1, 2]);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ReleaseUpdate.CopySizedAsync(input, Stream.Null, 0, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ReleaseUpdate.CopySizedAsync(input, Stream.Null, 1, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => ReleaseUpdate.CopySizedAsync(input, Stream.Null, 3, CancellationToken.None));
        Assert.ThrowsExactly<InvalidDataException>(() => ReleaseUpdate.IsNewer("1.2.2", "v1.2.3-rc.1"));
        Assert.AreEqual("devtunnelsvc-win-arm64.zip", ReleaseUpdate.AssetName(true, System.Runtime.InteropServices.Architecture.Arm64));
        Assert.AreEqual("devtunnelsvc-linux-x64", ReleaseUpdate.AssetName(false, System.Runtime.InteropServices.Architecture.X64));
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("""{"device_code":"","user_code":"1234","expires_in":900}""")]
    [DataRow("""{"device_code":"test","user_code":"","expires_in":900}""")]
    [DataRow("""{"device_code":"test","user_code":"1234","expires_in":0}""")]
    public async Task MalformedDeviceCodesAreNeverDisplayedOrPolled(string json)
    {
        using var http = HttpStub.Respond(_ => HttpStub.Json(json));
        using var output = new StringWriter();
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new DeviceLogin(http,
            (_, _) => throw new AssertFailedException("Unexpected token poll."),
            (_, _) => throw new AssertFailedException("Do not launch a browser without a usable code."),
            (_, _) => throw new AssertFailedException("Do not touch the clipboard without a usable code.")).SignInAsync(output, CancellationToken.None));
        Assert.Contains("sign-in code", error.Message);
        Assert.AreEqual("", output.ToString());
    }

    [TestMethod]
    public async Task LoginHttpFailureDoesNotReturnACredential()
    {
        using var http = new HttpClient(new HttpStub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden))));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            new DeviceLogin(http, Task.Delay).SignInAsync(TextWriter.Null, CancellationToken.None));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("latest")]
    [DataRow("v1.2")]
    [DataRow("v1.2.3.4")]
    [DataRow("v1.2.3.0")]
    [DataRow("v01.2.3")]
    public void NoncanonicalTagsCannotSelectDownloadUrls(string? tag)
    {
        Assert.ThrowsExactly<InvalidDataException>(() => ReleaseUpdate.IsNewer("1.0.0", tag));
    }

    [TestMethod]
    public async Task MissingReleaseOrAssetNeverReplacesTheInstalledFile()
    {
        var metadata = "null";
        using var http = HttpStub.ReleaseMetadata(() => metadata);
        var updater = new ReleaseUpdate(http);
        async Task<string> Failure() => (await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            updater.RunAsync("1.0.0", NoInstallation with { AcquireLease = () => new MemoryStream() }, false, CancellationToken.None))).Message;
        Assert.Contains("no release", await Failure());
        metadata = """{"tag_name":"v1.1.0","assets":[]}""";
        Assert.Contains("Release v1.1.0 has no", await Failure());
        Assert.IsFalse(ReleaseUpdate.IsNewer("1.1.0", "v1.1.0"));
        Assert.ThrowsExactly<PlatformNotSupportedException>(() => ReleaseUpdate.AssetName(false, System.Runtime.InteropServices.Architecture.X86));
    }

    private static ReleaseTarget NoInstallation => new("unused", () => throw new AssertFailedException("Unexpected install."),
        _ => throw new AssertFailedException("Unexpected startup refresh."));

    [TestMethod]
    public async Task MissingOAuthResponseAfterTheDeviceCodeIsAnError()
    {
        using var http = DeviceFlow("""{"device_code":"test","user_code":"ABCD","expires_in":900}""", "null");
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => new DeviceLogin(http, (d, _) =>
        {
            Assert.AreEqual(TimeSpan.FromSeconds(5), d);
            return Task.CompletedTask;
        }).SignInAsync(TextWriter.Null, CancellationToken.None));
        Assert.Contains("invalid response", failure.Message);
    }

    [TestMethod]
    public async Task ArchiveExtractionIsBoundedAndDoesNotCloseTheOwnedDownload()
    {
        using var valid = new MemoryStream(Zip("devtunnelsvc.exe", [42]));
        using var target = new MemoryStream();
        await ReleaseUpdate.UnpackAsync(valid, target, CancellationToken.None);
        Assert.IsTrue(valid.CanRead);
        CollectionAssert.AreEqual(new byte[] { 42 }, target.ToArray());
        using var extra = new MemoryStream();
        using (var zip = new ZipArchive(extra, ZipArchiveMode.Create, true))
        {
            zip.CreateEntry("devtunnelsvc.exe");
            zip.CreateEntry("unexpected.dll");
        }
        extra.Position = 0;
        var failure = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ReleaseUpdate.UnpackAsync(extra, Stream.Null, CancellationToken.None));
        Assert.Contains("single devtunnelsvc.exe", failure.Message);
        Assert.IsFalse(ReleaseUpdate.IsNewer("2.0.0-beta", "v1.0.0"));
        Assert.IsTrue(ReleaseUpdate.IsNewer("1.0.0", "v2.0.0"));
    }

    [TestMethod]
    public void WindowsReplacementRollsBackOnFailureAndRetainsOnlyThePreviousVersion()
    {
        var dir = Directory.CreateTempSubdirectory("devtunnel-rollback-");
        try
        {
            var path = Path.Combine(dir.FullName, "devtunnelsvc.exe");
            var next = path + ".new";
            File.WriteAllText(path, "installed");
            Assert.ThrowsExactly<FileNotFoundException>(() => ReleaseUpdate.ReplaceWindowsImage(path, next));
            Assert.AreEqual("installed", File.ReadAllText(path));
            Assert.IsFalse(File.Exists(path + ".previous"));
            File.WriteAllText(next, "new");
            File.WriteAllText(path + ".previous", "older");
            ReleaseUpdate.ReplaceWindowsImage(path, next);
            Assert.AreEqual("new", File.ReadAllText(path));
            Assert.AreEqual("installed", File.ReadAllText(path + ".previous"));
        }
        finally { dir.Delete(true); }
    }

    private static string AssetName => ReleaseUpdate.AssetName(OperatingSystem.IsWindows(), System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);
    private static HttpClient ReleaseClient(Func<HttpResponseMessage> metadata, Func<Uri, HttpResponseMessage> download) =>
        HttpStub.Respond(r => r.RequestUri!.Host == "api.github.com" ? metadata() : download(r.RequestUri));
    private static byte[] Package(byte[] image) => OperatingSystem.IsWindows() ? Zip("devtunnelsvc.exe", image) : image;
    private static string Digest(byte[] asset) => $"sha256:{Convert.ToHexString(SHA256.HashData(asset))}";
    private static HttpResponseMessage Metadata(string tag, byte[] bytes, string digest, string? body = null) =>
        HttpStub.Json(JsonSerializer.Serialize(new { tag_name = tag, body, assets = new[] { new { name = AssetName, size = bytes.Length, digest } } }));
    private static HttpResponseMessage Download(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static byte[] Zip(string name, byte[] bytes)
    {
        using var result = new MemoryStream();
        using (var zip = new ZipArchive(result, ZipArchiveMode.Create, leaveOpen: true))
        using (var stream = zip.CreateEntry(name).Open())
            stream.Write(bytes);
        return result.ToArray();
    }
}
