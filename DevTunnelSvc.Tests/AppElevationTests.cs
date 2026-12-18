using System.IO.Pipes;
using System.Security.Cryptography;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Tmds.Ssh;

namespace DevTunnelSvc.Tests;

public sealed partial class ServiceTests
{
    // Real broker, SSH and terminal paths, but no UAC, desktop, live service or privileged processes.
    private sealed class ApprovalFixture : IAsyncDisposable
    {
        private readonly ControlPipe pipe = new("elev-" + Guid.NewGuid().ToString("N")[..12]);
        private readonly ServiceTests test;
        private readonly CancellationTokenSource deadline = AppDeadline(30);
        private CancellationTokenSource? lifetime;
        private Task? serving;
        private readonly System.Collections.Concurrent.ConcurrentBag<MemoryStream> pins = [];
        internal int Launches { get; private set; }
        internal int Reviews { get; private set; }
        internal string? LastReview { get; private set; }
        internal bool Decline { get; set; }
        internal bool FailUpdate { get; set; }
        internal TaskCompletionSource? PauseUpdate { get; set; }
        internal int Transfers { get; private set; }
        internal int LiveApprovals => pins.Count(p => p.CanRead);
        internal CancellationToken Token => deadline.Token;
        internal AppElevation Client { get; }
        internal bool Running => serving is { IsCompleted: false };
        private AppBroker? successor;

        internal ApprovalFixture(ServiceTests test)
        {
            this.test = test;
            Client = new(pipe, () => Running, Launch, () => AppAccess.ReadKeys(new(test.stateDirectory.FullName)));
        }

        internal TunnelService Worker() => test.CreateService(test.backend, elevation: Client);

        internal Task<(int Code, string Output, string Error)> HostAsync(TunnelService worker, int port, int tunnelPort = 8080) =>
            Cli.CaptureAsync(["host-app", $"blue-tunnel:{tunnelPort}:{port}", "--elevated", "--", .. InteractiveProgram],
                worker.ExecuteAsync, Cli.NoLocalActions with { Elevation = Client });

        internal async Task<int> WithApprovedAppAsync(Func<TunnelService, Task> finish)
        {
            var port = test.appPorts.Reserve();
            await using var service = Worker();
            await SignInAsync(service, "fixture");
            var result = await HostAsync(service, port);
            Assert.AreEqual(0, result.Code, result.Error);
            await finish(service);
            return port;
        }

        internal AppBroker Broker() => new(pipe, (_, pid) => Assert.AreEqual(Environment.ProcessId, pid), ConfirmAsync, test.events.Enqueue);

        private Task Launch(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Launches++;
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
            serving = RunAsync(lifetime.Token);
            return Task.CompletedTask;
        }

        private async Task RunAsync(CancellationToken ct)
        {
            var broker = Broker();
            var version = "1.0.0";
            do
            {
                successor = null;
                using (var listener = pipe.Listen())
                    await broker.RunAsync(listener, version, PrepareAsync, ct);
                if (successor is null) return;
                broker = successor;
                version = "2.0.0";
                Transfers++;
            } while (!ct.IsCancellationRequested);
        }

        private Task<ApprovedApp> ConfirmAsync(AppOffer offer, CancellationToken ct)
        {
            Reviews++;
            var grant = new AppGrant(Guid.NewGuid(), offer, Convert.ToHexString(SHA256.HashData("fixture"u8)));
            LastReview = offer.Review("test account", grant.Digest);
            if (Decline) throw new OperationCanceledException("Review declined.");
            return AcceptAsync(grant, ct);
        }

        internal Task<ApprovedApp> AcceptAsync(AppGrant grant, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var keys = grant.Offer.ApprovedKeys();
            var auth = new AppAccess(test.stateDirectory.FullName, Cli.Credentials, () => keys);
            var pin = new MemoryStream();
            pins.Add(pin);
            var endpoint = grant.Offer.IsSshServer
                ? new AppEndpoint(new NativeSshServer(test.stateDirectory.FullName, grant.Offer.Ssh), auth,
                    () => new Dictionary<string, string> { ["PATH"] = OperatingSystem.IsWindows() ? Environment.SystemDirectory : "/usr/bin:/bin" })
                : new AppEndpoint(grant.Offer.App!, auth);
            return Task.FromResult(new ApprovedApp(grant, endpoint, pin));
        }

        private async Task<TransferApprovals> PrepareAsync(CancellationToken ct)
        {
            if (PauseUpdate is not null) await PauseUpdate.Task.WaitAsync(ct);
            return TransferAsync;
        }

        private async Task TransferAsync(AppGrant[] grants, CancellationToken token)
        {
            using var link = new TestPipe(10);
            using var sending = link.Listen();
            using var receiving = new ControlPipe(link.Name).Open();
            await Task.WhenAll(sending.WaitForConnectionAsync(token), receiving.ConnectAsync(token));
            var replacement = Broker();
            var receive = AppHandoff.ReceiveAsync(receiving, "2.0.0", replacement, AcceptAsync, token);
            if (FailUpdate)
            {
                await Control.WriteAsync(sending, new ApprovalTransfer(1, "wrong-version", grants.Length), AppOfferJson.Default.ApprovalTransfer, token);
                await receive;
                Assert.Fail("Accepted a handoff for a different version.");
            }
            await Task.WhenAll(receive, AppHandoff.SendAsync(sending, "2.0.0", grants, token));
            successor = replacement;
        }

        internal async Task WaitAsync(Func<bool> condition)
        {
            while (!condition())
            {
                if (serving is { IsFaulted: true }) await serving;
                await Task.Delay(15, Token);
            }
        }

        internal async Task CrashAsync()
        {
            if (lifetime is null) return;
            await lifetime.CancelAsync();
            try { await serving!; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            lifetime.Dispose();
            lifetime = null;
        }

        public async ValueTask DisposeAsync()
        {
            await CrashAsync();
            deadline.Dispose();
        }
    }

    private static async Task WaitForStateAsync(TunnelService service, string expected, CancellationToken ct)
    {
        while (!(await service.ExecuteAsync(new("status"), ct)).Contains(expected, StringComparison.Ordinal))
            await Task.Delay(15, ct);
    }

    private static async Task UseApprovedTerminalAsync(int port, string identity, string known, CancellationToken ct)
    {
        using var ssh = await LoginAsync(port, identity, known, ct);
        using var terminal = await StartTerminalAsync(ssh, ct);
        await FinishAsync(terminal, "a", 1, ct);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ElevatedSshServerNeedsItsOwnApprovalAndRetainsItsModeAcrossHelperUpdates(bool configured)
    {
        await using var fixture = new ApprovalFixture(this);
        var ct = fixture.Token;
        var key = AuthorizeTestKey();
        var port = appPorts.Reserve();
        var known = KnownHosts(port);
        await using (var worker = fixture.Worker())
        {
            await SignInAsync(worker, "fixture");
            string[] options = configured ? ["--env", "DTS_FILE=check.txt"] : [];
            var result = await Cli.CaptureAsync(["host-ssh", $"blue-tunnel:8080:{port}", "--elevated", .. options],
                worker.ExecuteAsync, Cli.NoLocalActions with { Elevation = fixture.Client });
            Assert.AreEqual(0, result.Code, result.Error);
            Assert.Contains("elevated SSH server", result.Output);
            Assert.Contains("arbitrary commands", fixture.LastReview!);
            Assert.Contains("ssh-rsa SHA256:", fixture.LastReview!);
            if (configured)
            {
                Assert.Contains("DTS_FILE=check.txt", fixture.LastReview!);
                Assert.Contains("PowerShell profiles: Disabled", fixture.LastReview!);
            }
        }
        var map = mappings.Read().Single();
        Assert.DoesNotContain("DTS_FILE", File.ReadAllText(Path.Combine(stateDirectory.FullName, "mappings.json")));
        Assert.IsNull(map.App);
        Assert.IsTrue(map.IsSshServer);
        var otherMode = map.PortOnly().WithApproval(map.ApprovalId);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Client.AttachAsync(otherMode, ct));
        await fixture.Client.NotifyVersionAsync("2.0.0", ct);
        await fixture.WaitAsync(() => fixture.Transfers == 1);
        await using var restored = fixture.Worker();
        await WaitForStateAsync(restored, "Connected", ct);
        File.WriteAllText(Path.Combine(stateDirectory.FullName, "check.txt"), "from home");
        using var ssh = await LoginAsync(port, key, known, ct);
        var probe = OperatingSystem.IsWindows() ? "cmd /d /c \"if exist .\\check.txt (type .\\check.txt) else (exit /b 127)\""
            : "sh -c 'cat ./check.txt'";
        if (configured) probe = OperatingSystem.IsWindows() ? "type .\\%DTS_FILE%" : "cat \"./$DTS_FILE\"";
        using var process = await ssh.ExecuteAsync(probe, ct);
        var (stdout, stderr) = await process.ReadToEndAsStringAsync(ct);
        Assert.AreEqual(0, await process.GetExitCodeAsync(ct), stderr);
        Assert.AreEqual("from home", stdout);
        await restored.ExecuteAsync(Request.RemoveMapping(true, map.Name), ct);
        Assert.AreEqual(0, fixture.LiveApprovals);
        Assert.AreEqual(1, fixture.Reviews);
    }

    [TestMethod]
    public async Task ElevatedSshProfilesAndLiteralEnvironmentAreReviewedBeforePublication()
    {
        await using var helper = new ApprovalFixture(this) { Decline = true };
        AuthorizeTestKey();
        await using var worker = helper.Worker();
        await SignInAsync(worker, "fixture", helper.Token);
        var result = await Cli.CaptureAsync(["host-ssh", $"blue-tunnel:8022:{appPorts.Reserve()}", "--elevated",
            "--load-profile", "--env", "DTS_MESSAGE=first\nsecond"], worker.ExecuteAsync, Cli.NoLocalActions with { Elevation = helper.Client });
        Assert.Contains("declined", result.Error);
        var text = helper.LastReview!;
        Assert.Contains("Load for shells and commands", text);
        Assert.Contains("future changes", text);
        Assert.Contains(@"DTS_MESSAGE=first\nsecond", text);
        Assert.DoesNotContain("DTS_MESSAGE", string.Join('\n', events));
        AssertNoMappings(backend);
    }

    [TestMethod]
    public async Task ElevatedAppsReviewEveryMappingAndRetainOnlyApprovedKeysAcrossStopAndStart()
    {
        await using var helper = new ApprovalFixture(this);
        var port = appPorts.Reserve();
        var identity = Path.Combine(stateDirectory.FullName, "approved.pem");
        File.Copy(AuthorizeTestKey(), identity);
        string known;
        await using (var worker = helper.Worker())
        {
            await SignInAsync(worker, "fixture");
            var result = await helper.HostAsync(worker, port);
            Assert.AreEqual(0, result.Code, result.Error);
            Assert.Contains("elevated SSH app", result.Output);
            Assert.Contains($"Mapping: lab/blue-tunnel:8080 -> localhost:{port}", helper.LastReview!);
            Assert.Contains("ssh-rsa SHA256:", helper.LastReview!);
            Assert.Contains(Path.GetFileName(InteractiveProgram[0]), helper.LastReview!);
            known = KnownHosts(port);
            var second = await helper.HostAsync(worker, appPorts.Reserve(), 8081);
            Assert.AreEqual(0, second.Code, second.Error);
            Assert.AreEqual(2, helper.Reviews);
            Assert.AreEqual(1, helper.Launches);
            using var ssh = await LoginAsync(port, identity, known, helper.Token);
            using var open = await StartTerminalAsync(ssh, helper.Token);
            await worker.ExecuteAsync(new("shutdown"), helper.Token);
            await helper.WaitAsync(() => open.ExecutionAborted.IsCancellationRequested);
        }
        AssertPortFree(port);
        var persisted = File.ReadAllText(Path.Combine(stateDirectory.FullName, "mappings.json"));
        Assert.DoesNotContain(Path.GetFileName(InteractiveProgram[0]), persisted);
        Assert.DoesNotContain("ssh-rsa", persisted);
        Assert.IsTrue(mappings.Read().All(m => m.ApprovalId.HasValue && m.App is null));
        var added = AuthorizeTestKey();
        await using var restored = helper.Worker();
        await WaitForStateAsync(restored, "8080  Connected", helper.Token);
        await Assert.ThrowsAsync<SshException>(() => LoginAsync(port, added, known, helper.Token));
        await UseApprovedTerminalAsync(port, identity, known, helper.Token);
        await restored.ExecuteAsync(Request.RemoveMapping(true, "host:relay/lab/blue-tunnel:8080"), helper.Token);
        AssertPortFree(port);
        Assert.AreEqual(1, helper.LiveApprovals);
        await restored.ExecuteAsync(new("logout"), helper.Token);
        await helper.WaitAsync(() => !helper.Running);
        Assert.AreEqual(0, helper.LiveApprovals);
        Assert.AreEqual(1, helper.Launches);
    }

    [TestMethod]
    public async Task LostHelperLeavesThePortClosedUntilTheHostApprovesAgain()
    {
        await using var fixture = new ApprovalFixture(this);
        AuthorizeTestKey();
        var port = await fixture.WithApprovedAppAsync(async service =>
        {
            await fixture.CrashAsync();
            await WaitForStateAsync(service, "Awaiting elevation", fixture.Token);
        });
        AssertPortFree(port);
        var previousId = mappings.Read().Single().ApprovalId;
        await using var restarted = fixture.Worker();
        await WaitForStateAsync(restarted, "Awaiting elevation", fixture.Token);
        var mismatch = await Cli.CaptureAsync(["host-ssh", $"blue-tunnel:8080:{port}", "--elevated"],
            restarted.ExecuteAsync, Cli.NoLocalActions with { Elevation = fixture.Client });
        Assert.Contains("already exists", mismatch.Error);
        Assert.AreEqual(1, fixture.Launches);
        fixture.Decline = true;
        Assert.Contains("declined", (await fixture.HostAsync(restarted, port)).Error);
        Assert.AreEqual(previousId, mappings.Read().Single().ApprovalId);
        AssertPortFree(port);
        fixture.Decline = false;
        var renewed = await fixture.HostAsync(restarted, port);
        Assert.AreEqual(0, renewed.Code, renewed.Error);
        Assert.AreNotEqual(previousId, mappings.Read().Single().ApprovalId);
        Assert.AreEqual(2, fixture.Launches);
        Assert.AreEqual(3, fixture.Reviews);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task HelperUpdateHandsOffInMemoryOrRetainsOriginalApproval(bool fail)
    {
        await using var fixture = new ApprovalFixture(this) { FailUpdate = fail };
        var identity = AuthorizeTestKey();
        var target = await fixture.WithApprovedAppAsync(service =>
            service.ExecuteAsync(new("shutdown-for-update", ServicePid: Environment.ProcessId), fixture.Token));
        var known = KnownHosts(target);
        File.Delete(AuthorizedKeys);
        await fixture.Client.NotifyVersionAsync("2.0.0", fixture.Token);
        await fixture.WaitAsync(() => fail ? events.Any(e => e.Contains("Helper update failed", StringComparison.Ordinal)) : fixture.Transfers == 1);
        await using var fresh = fixture.Worker();
        await WaitForStateAsync(fresh, "Connected", fixture.Token);
        await UseApprovedTerminalAsync(target, identity, known, fixture.Token);
        Assert.AreEqual(1, fixture.LiveApprovals);
        Assert.AreEqual(1, fixture.Reviews);
        Assert.AreEqual(1, fixture.Launches);
    }

    [TestMethod]
    public async Task ElevatedAppGrantCannotMoveToAnotherRouteOrBeReattachedAfterRevocation()
    {
        AuthorizeTestKey();
        await using var fixture = new ApprovalFixture(this);
        await fixture.WithApprovedAppAsync(worker => worker.ExecuteAsync(new("shutdown"), fixture.Token));
        var map = mappings.Read().Single();
        foreach (var changed in new[] { map.WithSshServer(), map with { Tunnel = TunnelKey.Parse("lab/other-tunnel") },
            map with { TunnelPort = 9876 }, map with { LocalPort = 0 } })
        {
            var denied = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Client.AttachAsync(changed, fixture.Token));
            Assert.Contains("refused", denied.Message);
        }
        await fixture.Client.RevokeAsync(map, fixture.Token);
        var expired = await Assert.ThrowsExactlyAsync<ApprovalRequiredException>(() => fixture.Client.AttachAsync(map, fixture.Token));
        Assert.Contains("Awaiting elevation", expired.Message);
        Assert.AreEqual(0, fixture.LiveApprovals);
    }

    [TestMethod]
    public async Task ElevatedChannelOverflowLeavesTheExistingAttachmentServing()
    {
        using var deadline = AppDeadline(8);
        var ct = deadline.Token;
        var address = new ControlPipe($"limit-{Guid.NewGuid():N}");
        var offer = new AppOffer("relay/lab/blue-tunnel", 8022, 10022, HostedApp.FromCli(InteractiveProgram), [], AppOffer.CurrentVersion);
        var rejected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = new ApprovedApp(new(Guid.NewGuid(), offer, "fixture"), new EchoEndpoint(), new MemoryStream());
        app.Attach(address, _ => { }, message => rejected.TrySetResult(message));
        using var worker = await AppElevation.OpenAsync(address, ct);
        _ = await Control.ReadReplyAsync(worker, ct);
        var first = Guid.NewGuid();
        await worker.WriteAsync(first.ToByteArray(), ct);
        using var live = await AppElevation.OpenAsync(address.Child($"-{first:N}"), ct);
        // Simulate the helper still owning the other slots when the worker sends a new ticket.
        for (var i = 0; i < AppTunnel.SessionLimit; i++)
            await worker.WriteAsync(Guid.NewGuid().ToByteArray(), ct);
        Assert.Contains("session limit", await rejected.Task.WaitAsync(ct));
        await live.WriteAsync("still here"u8.ToArray(), ct);
        var reply = new byte[10];
        await live.ReadExactlyAsync(reply, ct);
        Assert.IsTrue(reply.AsSpan().SequenceEqual("still here"u8));
    }

    private sealed class EchoEndpoint : IAppEndpoint
    {
        public string Fingerprint => "fixture";
        public Task? Ended => null;
        public Task ServeAsync(Stream client, CancellationToken ct) => client.CopyToAsync(client, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    public async Task HelperExitingDuringGreetingRequiresNewApprovalRatherThanARelayRetry()
    {
        using var timeout = AppDeadline(8);
        var ct = timeout.Token;
        var helper = new ControlPipe($"lost-{Guid.NewGuid():N}");
        var running = true;
        var client = new AppElevation(helper, () => running, _ => throw new AssertFailedException("Restore cannot prompt."),
            () => throw new AssertFailedException("Restore cannot reread keys."));
        var route = Mapping.Create(true, "lab/blue-tunnel", 8022, 2222).WithApproval(Guid.NewGuid());
        using var listener = helper.Listen();
        var accepted = listener.WaitForConnectionAsync(ct);
        var attaching = client.AttachAsync(route, ct);
        await accepted;
        running = false;
        listener.Dispose();
        await Assert.ThrowsExactlyAsync<ApprovalRequiredException>(() => attaching);
    }

    [TestMethod]
    [DataRow("revoke")]
    [DataRow("logout")]
    public async Task RevocationWaitsForTheServingHelperWhenAPredecessorRetires(string operation)
    {
        using var limit = AppDeadline();
        var token = limit.Token;
        var address = new ControlPipe($"swap-{Guid.NewGuid():N}");
        var client = new AppElevation(address, () => true, _ => throw new AssertFailedException("Unexpected UAC."),
            () => throw new AssertFailedException("Unexpected key lookup."));
        var approved = Mapping.Create(true, "lab/blue-tunnel", 8022, 10022).WithApproval(Guid.NewGuid());
        Task command;
        using (var retiring = address.Listen())
        {
            var connected = retiring.WaitForConnectionAsync(token);
            command = operation == "logout" ? client.LogoutAsync() : client.RevokeAsync(approved, token);
            await connected;
            // The predecessor has stopped processing requests to transfer its snapshot.
        }
        using var successor = address.Listen();
        await successor.WaitForConnectionAsync(token);
        await Control.WriteReplyAsync(successor, new(true, "ready"), token);
        var request = await ControlServer.ReadRequestAsync(successor, token);
        Assert.AreEqual(operation, request.Command);
        if (operation == "revoke")
        {
            Assert.AreEqual(approved.ApprovalId, request.ApprovalId);
            Assert.AreEqual("relay/lab/blue-tunnel", request.Tunnel);
        }
        await Control.WriteReplyAsync(successor, new(true, "done"), token);
        await command.WaitAsync(token);
    }

    [TestMethod]
    public async Task HelperHonorsRevocationWhileAReplacementIsDownloading()
    {
        await using var helper = new ApprovalFixture(this) { PauseUpdate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var ct = helper.Token;
        AuthorizeTestKey();
        await helper.WithApprovedAppAsync(async service =>
        {
            await helper.Client.NotifyVersionAsync("1.0.0", ct);
            var busy = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => helper.Client.NotifyVersionAsync("2.0.0", ct));
            Assert.Contains("busy", busy.Message);
            await service.ExecuteAsync(new("shutdown"), ct);
        });
        var map = mappings.Read().Single();
        await helper.Client.NotifyVersionAsync("2.0.0", ct);
        var pending = await Assert.ThrowsExactlyAsync<IOException>(() => helper.Client.AttachAsync(map, ct));
        Assert.Contains("updating", pending.Message);
        await helper.Client.RevokeAsync(map, ct);
        helper.PauseUpdate.SetResult();
        await helper.WaitAsync(() => helper.Transfers == 1);
        await Assert.ThrowsExactlyAsync<ApprovalRequiredException>(() => helper.Client.AttachAsync(map, ct));
        Assert.AreEqual(0, helper.LiveApprovals);
    }

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(1, -1)]
    [DataRow(1, 33)]
    public async Task HelperRejectsAnInvalidHandoffBeforeOpeningAnyApp(int protocol, int count)
    {
        await using var helper = new ApprovalFixture(this);
        using var wire = new MemoryStream();
        var header = new ApprovalTransfer(protocol, "2.0.0", count);
        await Control.WriteAsync(wire, header, AppOfferJson.Default.ApprovalTransfer, helper.Token);
        wire.Position = 0;
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            AppHandoff.ReceiveAsync(wire, header.Target, helper.Broker(), helper.AcceptAsync, helper.Token));
        Assert.Contains("Invalid approval handoff", error.Message);
        Assert.AreEqual(0, helper.LiveApprovals);
    }

    private static async Task WithHandoffAsync(Func<Stream, Stream, CancellationToken, Task> exercise)
    {
        using var link = new TestPipe(8);
        using var server = link.Listen();
        using var peer = new ControlPipe(link.Name).Open();
        await Task.WhenAll(peer.ConnectAsync(link.Token), server.WaitForConnectionAsync(link.Token));
        await exercise(server, peer, link.Token);
    }

    [TestMethod]
    public Task HelperUpgradeSkipsRetiredApprovalsBeforeReopeningPrograms() => WithHandoffAsync(async (server, peer, ct) =>
    {
        await using var helper = new ApprovalFixture(this);
        var broker = helper.Broker();
        AppGrant Grant(string tunnel) => new(Guid.NewGuid(),
            new(tunnel, 8022, 8023, HostedApp.FromCli(InteractiveProgram), [], AppOffer.CurrentVersion), "fixture");
        var received = new List<string>();
        Task<ApprovedApp> Adopt(AppGrant grant, CancellationToken token)
        {
            received.Add(grant.Offer.Tunnel);
            return Task.FromResult(new ApprovedApp(grant, new EchoEndpoint(), new MemoryStream()));
        }
        try
        {
            var transfer = AppHandoff.SendAsync(server, "2.0.0",
                [Grant("blue-tunnel.use2"), Grant("relay/lab/web"), Grant("ssh/lab/web")], ct);
            await Task.WhenAll(transfer, AppHandoff.ReceiveAsync(peer, "2.0.0", broker, Adopt, ct));
            Assert.AreEqual("relay/lab/web", received.Single());
        }
        finally { await broker.CloseAppsAsync(); }
    });

    [TestMethod]
    public Task HelperNeverTransfersToAnUnreadyPeer() => WithHandoffAsync(async (server, peer, ct) =>
    {
        var transfer = AppHandoff.SendAsync(server, "2.0.0", [], ct);
        _ = await Control.ReadAsync(peer, AppOfferJson.Default.ApprovalTransfer, ct);
        await Control.WriteReplyAsync(peer, new(true, "not-ready"), ct);
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => transfer);
        Assert.Contains("not ready", error.Message);
    });

    [TestMethod]
    public void AppReviewRequiresValidKeysAndACompatibleOffer()
    {
        var app = HostedApp.FromCli(InteractiveProgram);
        var empty = new AppOffer("relay/lab/blue-tunnel", 8022, 8023, app, [], AppOffer.CurrentVersion);
        Assert.Contains("SSH keys", Assert.ThrowsExactly<InvalidDataException>(() => empty.Validate()).Message);
        Assert.Contains("protocol", Assert.ThrowsExactly<InvalidDataException>(() => (empty with { Version = 0 }).Validate()).Message);
        AuthorizeTestKey();
        var key = AppAccess.ReadKeys(new(stateDirectory.FullName)).Single();
        var valid = empty with { Keys = [key] };
        var server = valid with { App = null, Version = 3, Ssh = new(true, []) };
        AppOffer[] invalid = [valid with { App = null }, valid with { Version = AppOffer.SshVersion },
            valid with { Ssh = server.Ssh }, server with { Version = 2 }, server with { Ssh = null },
            server with { Ssh = new(false, ["USERPROFILE=other"]) }, server with { Ssh = new(false, ["NoDefaultCurrentDirectoryInExePath="]) },
            valid with { Keys = [key, null!] }, valid with { Keys = [.. Enumerable.Repeat(key, 13)] }];
        foreach (var offer in invalid) Assert.ThrowsExactly<InvalidDataException>(() => offer.Validate());
        Assert.Contains("encoding", Assert.ThrowsExactly<InvalidDataException>(() => (key with { Algorithm = "ssh-ed25519" }).Describe()).Message);
        Assert.ThrowsExactly<InvalidDataException>(() => (key with { Blob = "invalid!" }).Describe());
        Assert.ThrowsExactly<InvalidDataException>(() => (key with { Algorithm = "unsupported" }).Describe());
    }

    [TestMethod]
    public async Task AppElevationFailsClosedBeforePublicationOrWhenTheWorkerChanges()
    {
        await using var fixture = new ApprovalFixture(this);
        var port = appPorts.Reserve();
        await using var unavailable = CreateService(backend);
        Assert.Contains("per-user service", (await fixture.HostAsync(unavailable, port)).Error);
        backend.Fail = true;
        await using var worker = fixture.Worker();
        await SignInAsync(worker, "fixture");
        Assert.Contains("authorized_keys", (await fixture.HostAsync(worker, port)).Error);
        Assert.AreEqual(0, fixture.Launches);
        AuthorizeTestKey();
        Assert.Contains("permission denied", (await fixture.HostAsync(worker, port)).Error);
        await fixture.WaitAsync(() => fixture.LiveApprovals == 0);
        var invalid = Host with { Command = "host-elevated-app", ApprovalId = Guid.NewGuid(), ServicePid = -1 };
        var changed = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => worker.ExecuteAsync(invalid, fixture.Token));
        Assert.Contains("service changed", changed.Message);
        Assert.ThrowsExactly<ArgumentException>(() => (invalid with { App = HostedApp.FromCli(InteractiveProgram) }).OpenMapping());
        Assert.ThrowsExactly<ArgumentException>(() => (invalid with { ApprovalId = Guid.Empty }).OpenMapping());
        Assert.ThrowsExactly<ArgumentException>(() => (invalid with { Tunnel = "ssh/lab/web" }).OpenMapping());
        AssertNoMappings(backend);
        AssertPortFree(port);
    }
}
