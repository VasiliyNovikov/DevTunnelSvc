using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed partial class ServiceTests : IDisposable
{
    private DirectoryInfo stateDirectory = null!;
    private SessionCredential credential = null!;
    private MappingFile mappings = null!;
    private readonly ConcurrentQueue<string> events = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> pendingEvents = new(StringComparer.Ordinal);
    private readonly TestBackend backend = new();
    private readonly TestPorts appPorts = new();
    private static readonly Request Host = new("host", "blue-tunnel.use2", 8080, 3000);
    private static readonly Request Connect = new("connect", "blue-tunnel.use2", 8080, 5000);
    private static readonly string[] ConnectCommand = ["connect", "blue-tunnel.use2:8080:5000"];

    [TestInitialize]
    public void SetUp()
    {
        stateDirectory = Directory.CreateTempSubdirectory("devtunnel-service-tests-");
        mappings = new(stateDirectory.FullName);
        credential = new(new CredentialFile(stateDirectory.FullName, Cli.Credentials), (_, _) => throw new AssertFailedException("Unexpected refresh."), TimeProvider.System);
    }

    public void Dispose() { appPorts.Dispose(); credential?.Dispose(); stateDirectory?.Delete(true); }

    private Task NextEvent(string message)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.IsTrue(pendingEvents.TryAdd(message, signal), message);
        return signal.Task;
    }

    private void RecordEvent(string message)
    {
        events.Enqueue(message);
        if (pendingEvents.TryRemove(message, out var signal)) signal.SetResult();
    }

    private TunnelService CreateService(ICloudTunnelProvider backend) => new(new(backend, () => credential.IsSignedIn, new(stateDirectory.FullName),
        _ => throw new AssertFailedException("Unexpected SSH connection.")), credential, mappings, RecordEvent);

    private static Task<string> SignInAsync(TunnelService service, string token, CancellationToken ct = default) =>
        service.ExecuteAsync(new("login", SignIn: new(token)), ct);

    [TestMethod]
    public void ManagedSshRegistrationsUseOnlyKeysProvisionedForThatIdentity()
    {
        var root = stateDirectory.FullName;
        var home = new SshKeyHome(root, ServiceOwned: true);
        var registry = new SshServers(root, serviceOwnedKeys: true);
        var server = new SshServer("lab", "relay@example.test", 22, null, Guid.NewGuid());
        var directory = stateDirectory.CreateSubdirectory(".ssh").FullName;
        foreach (var name in new[] { "id_rsa", "lab.key" }) File.WriteAllText(Path.Combine(directory, name), "fixture");
        Assert.AreEqual(Path.Combine(directory, "id_rsa"), home.IdentityFile(server));
        var custom = server with { Key = "~/.ssh/lab.key" };
        registry.Add(custom);
        Assert.AreEqual(Path.Combine(directory, "lab.key"), home.IdentityFile(new SshServers(root, true).Get("lab")));
        foreach (var path in new[] { Path.Combine(root, "unrelated.key"), "~/.ssh/../unrelated.key", @"\\host\share\identity" })
        {
            var other = server with { Name = "other", Key = path };
            Assert.ThrowsExactly<ArgumentException>(() => registry.Add(other));
            Assert.ThrowsExactly<ArgumentException>(() => home.IdentityFile(other));
        }
        Assert.ThrowsExactly<IOException>(() => home.IdentityFile(server with { Key = "~/.ssh/missing" }));
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(directory, "link"), Path.Combine(directory, "lab.key"));
            Assert.ThrowsExactly<IOException>(() => home.IdentityFile(server with { Key = "~/.ssh/link" }));
        }
    }

    [TestMethod]
    public async Task ManagedEnrollmentKeepsItsOwnSshMappingsAndDoesNotImportPersonalOnes()
    {
        File.WriteAllText(Path.Combine(stateDirectory.FullName, "import-mappings.once"), "");
        var registry = new SshServers(stateDirectory.FullName, serviceOwnedKeys: true);
        registry.Add(new("lab", "relay@example.test", 22, null, Guid.NewGuid()));
        await using var service = new TunnelService(new(backend, () => credential.IsSignedIn, registry, _ => backend), credential, mappings, events.Enqueue);
        var ct = CancellationToken.None;
        var local = Host with { Tunnel = "ssh/lab/web" };
        await service.ExecuteAsync(local, ct);
        var personal = new SavedMapping("connect", "ssh/personal/web", 8080, 5000);
        var cloud = SavedMapping.From(Mapping.Create(false, Connect.Tunnel, Connect.TunnelPort, Connect.LocalPort));
        var message = await service.ExecuteAsync(new("login-with-mappings", SignIn: new("test-grant"), Import: [personal, cloud]), ct);
        Assert.Contains("Personal SSH mappings were not imported", message);
        CollectionAssert.AreEquivalent(new[] { Mapping.Create(true, local.Tunnel, local.TunnelPort, local.LocalPort), cloud.ToMapping() }, mappings.Read());
    }

    private static async Task AssertTunnelAbsentAsync(TunnelService service, CancellationToken ct) =>
        Assert.DoesNotContain("blue-tunnel", await service.ExecuteAsync(new("status"), ct));

    [TestMethod]
    public async Task ManagedEnrollmentValidatesAndRestoresMappingsOnlyOnceWithTheNewGrant()
    {
        File.WriteAllText(Path.Combine(stateDirectory.FullName, "import-mappings.once"), "");
        var saved = new SavedMapping("host", Host.Tunnel!, Host.TunnelPort, Host.LocalPort, "http");
        var request = new Request("login-with-mappings", SignIn: new("new-test-grant"), Import: [saved]);
        await using var service = CreateService(backend);
        var ct = CancellationToken.None;
        Assert.AreEqual("pending", await service.ExecuteAsync(new("mapping-import-status"), ct));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => service.ExecuteAsync(request with { Import = [saved, saved] }, ct));
        Assert.IsFalse(credential.IsSignedIn);
        Assert.Contains("Imported 1", await service.ExecuteAsync(request, ct));
        Assert.AreEqual(saved.ToMapping(), mappings.Read().Single());
        Assert.Contains("blue-tunnel", await service.ExecuteAsync(new("status"), ct));
        await service.ExecuteAsync(new("logout"), ct);
        Assert.AreEqual("complete", await service.ExecuteAsync(new("mapping-import-status"), ct));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ExecuteAsync(request, ct));
        Assert.IsEmpty(mappings.Read());
    }

    private async Task<TunnelService> SignedInServiceAsync(string token, params Request[] opened)
    {
        var service = CreateService(backend);
        try
        {
            await SignInAsync(service, token);
            foreach (var request in opened) await service.ExecuteAsync(request, CancellationToken.None);
            return service;
        }
        catch { await service.DisposeAsync(); throw; }
    }

    [TestMethod]
    public async Task CliConnectionsSurviveTheirCallerAndReleaseResourcesOnStop()
    {
        await using var state = CreateService(backend);
        using var pipe = new TestPipe(15);
        using var log = new StringWriter();
        var server = pipe.ServeAsync(state, log, events.Enqueue);
        try
        {
            Assert.Contains("signed out", await pipe.SendAsync(new("status")));
            Assert.Contains("login", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => pipe.SendAsync(new("create")))).Message);
            Assert.Contains("Signed in", await pipe.SendAsync(new("login", SignIn: new("test-credential"))));
            Assert.AreEqual("blue-tunnel.use2", await pipe.SendAsync(new("create")));
            using var output = new StringWriter();
            using var error = new StringWriter();
            Task<int> Run(params string[] args) => Cli.RunAsync(args, output, error, pipe.SendAsync);
            Assert.AreEqual(0, await Run("host", "blue-tunnel.use2:8080:3000", "--protocol", "http"));
            Assert.AreEqual(0, await Run(ConnectCommand));
            Assert.Contains("connect:blue-tunnel.use2:8080", output.ToString());
            Assert.Contains("host:blue-tunnel.use2:8080", output.ToString());
            Assert.IsEmpty(error.ToString());
            Assert.AreEqual((8080, 3000), (backend.Sessions[0].Map.TunnelPort, backend.Sessions[0].Map.LocalPort));
            Assert.AreEqual("http", backend.Sessions[0].Map.PortProtocol);
            Assert.AreEqual((8080, 5000), (backend.Sessions[1].Map.TunnelPort, backend.Sessions[1].Map.LocalPort));
            var status = await pipe.SendAsync(new("status"));
            Assert.StartsWith("Service running; signed in.", status);
            Assert.Contains("localhost:5000 -> blue-tunnel.use2:8080", status);
            Assert.Contains("blue-tunnel.use2:8080 -> localhost:3000", status);
            Assert.DoesNotContain("test-credential", status);
            var details = JsonSerializer.Deserialize(await pipe.SendAsync(new(LocalStatus.Command)), StatusJson.Default.LocalStatus)!;
            Assert.IsTrue(details.SignedIn);
            CollectionAssert.AreEquivalent(new LocalMappingStatus[] { new(true, "blue-tunnel.use2", 8080, 3000, "Connected"),
                new(false, "blue-tunnel.use2", 8080, 5000, "Connected") }, details.Mappings);
            Assert.Contains("unhost", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => pipe.SendAsync(new("delete", "blue-tunnel.use2")))).Message);
            Assert.AreEqual(0, await Run("unhost", "host:blue-tunnel.use2:8080"));
            Assert.IsTrue(backend.Sessions[0].Disposed);
            Assert.IsFalse(backend.Sessions[1].Disposed);
            Assert.AreEqual(0, await Run("logout"));
            Assert.Contains("Signed out", output.ToString());
            Assert.Contains("signed out", await pipe.SendAsync(new("status")));
            Assert.IsTrue(backend.Sessions[1].Disposed);
            Assert.AreEqual(0, await Run("stop"));
            await server;
        }
        finally { await pipe.StopAsync(server); }
    }

    [TestMethod]
    public async Task FailedStartsAndInvalidMappingsAreNeverListed()
    {
        var backend = new TestBackend { Fail = true };
        await using var state = CreateService(backend);
        await SignInAsync(state, "token");
        var result = await Cli.CaptureAsync(ConnectCommand, state.ExecuteAsync);
        Assert.AreNotEqual(0, result.Code);
        Assert.Contains("permission denied", result.Error);
        await AssertTunnelAbsentAsync(state, CancellationToken.None);
        Request[] invalid = [Host with { TunnelPort = 0 }, Connect with { LocalPort = 65536 }, new("connect", "bad/id.use2", 1, 2),
            Host with { Command = "host-with-protocol" }, Connect with { PortProtocol = "http" }];
        foreach (var request in invalid)
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => state.ExecuteAsync(request, CancellationToken.None));
        Assert.Contains("protocol", (await Assert.ThrowsExactlyAsync<InvalidDataException>(() => state.ExecuteAsync(new("status", Version: 1), CancellationToken.None))).Message);
        Assert.Contains("Unknown service command", (await Assert.ThrowsExactlyAsync<ArgumentException>(() => state.ExecuteAsync(new("unknown"), CancellationToken.None))).Message);
        AssertNoMappings(backend);
    }

    [TestMethod]
    public async Task LegacyEphemeralHostRequestCannotCreateADurableMapping()
    {
        await using var service = await SignedInServiceAsync("test-token");
        // v0.1.6: "host" lasts only for this service session.
        using var frame = ReleasedContract.ControlFrame("""{"Command":"host","Tunnel":"blue-tunnel.use2","TunnelPort":8080,"LocalPort":3000,"SignIn":null,"Version":2,"ServicePid":null,"Region":null}""");
        var request = await ControlServer.ReadRequestAsync(frame, CancellationToken.None);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => service.ExecuteAsync(request, CancellationToken.None));
        AssertNoMappings(backend);
    }

    private void AssertNoMappings(TestBackend backend)
    {
        Assert.IsEmpty(backend.Sessions);
        Assert.IsEmpty(mappings.Read());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("https")]
    public async Task RestartRestoresBothRoutesAndDisconnectForgetsOnlyTheNamedClient(string? protocol)
    {
        var host = Mapping.Create(true, "blue-tunnel.use2", 8080, 3000, protocol);
        var client = Mapping.Create(false, "blue-tunnel.use2", 8080, 5000);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = limit.Token;
        var first = new TestBackend();
        await using (var service = CreateService(first))
        {
            await SignInAsync(service, "test-only-token", ct);
            List<string> args = ["host", $"{host.Tunnel}:8080:3000"];
            if (protocol is not null) args.AddRange(["--protocol", protocol]);
            var result = await Cli.CaptureAsync([.. args], service.ExecuteAsync);
            Assert.AreEqual(0, result.Code, result.Error);
            await service.ExecuteAsync(new("connect", client.Tunnel.ToString(), client.TunnelPort, client.LocalPort), ct);
            await service.ExecuteAsync(new("shutdown-for-update", ServicePid: Environment.ProcessId), ct);
        }
        Assert.IsTrue(first.Sessions.All(s => s.Disposed));
        var next = new TestBackend();
        var restored = Task.WhenAll(NextEvent("Restored host mapping."), NextEvent("Restored client mapping."));
        await using (var service = CreateService(next))
        {
            await restored.WaitAsync(ct);
            var status = await service.ExecuteAsync(new("status"), ct);
            Assert.Contains($"{host.Name}  Connected  {host.Route}", status);
            Assert.Contains($"{client.Name}  Connected  {client.Route}", status);
            CollectionAssert.AreEquivalent(new[] { host, client }, next.Sessions.Select(s => s.Map).ToArray());
            var wrongRole = await Cli.CaptureAsync(["unhost", client.Name], service.ExecuteAsync);
            Assert.AreEqual(1, wrongRole.Code);
            Assert.Contains("Use 'disconnect'", wrongRole.Error);
            Assert.Contains("Use 'unhost'", (await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ExecuteAsync(new("disconnect-tunnel-port", host.Name), ct))).Message);
            CollectionAssert.AreEquivalent(new[] { host, client }, mappings.Read());
            Assert.IsFalse(next.Sessions.Any(s => s.Disposed));
            Assert.AreEqual(0, await Cli.RunAsync(["disconnect", client.Name], TextWriter.Null, TextWriter.Null, service.ExecuteAsync));
            Assert.IsTrue(next.Sessions.Single(s => s.Map == client).Disposed);
            Assert.IsFalse(next.Sessions.Single(s => s.Map == host).Disposed);
        }
        CollectionAssert.AreEqual(new[] { host }, mappings.Read());
        await using var again = CreateService(new TestBackend());
        Assert.DoesNotContain(client.Name, await again.ExecuteAsync(new("status"), ct));
        await again.ExecuteAsync(new("logout"), ct);
        Assert.IsEmpty(mappings.Read());
        Assert.IsFalse(credential.IsSignedIn);
    }

    [TestMethod]
    public async Task PendingRestoreDoesNotBlockStatusAndCanBeStoppedBeforeThePeerAppears()
    {
        var map = Mapping.Create(false, "blue-tunnel.use2", 8080, 5000);
        mappings.Save([map]);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await credential.ReplaceAsync(new("test-token"), limit.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = false;
        var backend = new TestBackend
        {
            Open = async (_, ct) =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { cancelled = ct.IsCancellationRequested; }
            throw new AssertFailedException();
        }
        };
        await using var service = CreateService(backend);
        await entered.Task.WaitAsync(limit.Token);
        Assert.Contains($"{map.Name}  Restoring", await service.ExecuteAsync(new("status"), limit.Token));
        // A pre-flattening CLI's wire request names a client by its listen port and must still remove just this mapping.
        await service.ExecuteAsync(new("stop", "connect:blue-tunnel.use2:5000"), limit.Token).WaitAsync(limit.Token);
        Assert.IsTrue(cancelled);
        Assert.IsEmpty(mappings.Read());
        Assert.DoesNotContain(map.Name, await service.ExecuteAsync(new("status"), limit.Token));
    }

    [TestMethod]
    public async Task OfflineRestoreReportsFailureThenRetriesTheSameRoute()
    {
        var map = Mapping.Create(true, "blue-tunnel.use2", 8080, 3000);
        var relay = new TestSession(map);
        var attempts = 0;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var session = new MappingSession(map, ct =>
        {
            Assert.IsTrue(ct.CanBeCanceled);
            return ++attempts == 1 ? throw new IOException("peer offline") : Task.FromResult<ILiveTunnel>(relay);
        }, (interval, ct) =>
        {
            Assert.IsGreaterThan(TimeSpan.Zero, interval);
            waiting.SetResult();
            return retry.Task.WaitAsync(ct);
        }, RecordEvent))
        {
            await waiting.Task.WaitAsync(limit.Token);
            Assert.Contains("Retrying (peer offline)", session.State);
            var connected = NextEvent("Restored host mapping.");
            retry.SetResult();
            await connected.WaitAsync(limit.Token);
            Assert.AreEqual("Connected", session.State);
        }
        Assert.AreEqual(2, attempts);
        Assert.IsTrue(relay.Disposed);
        var history = string.Join('\n', events);
        Assert.Contains("Restoring host mapping.", history);
        Assert.Contains("Retrying host mapping: IOException", history);
        Assert.Contains("Restored host mapping.", history);
        Assert.DoesNotContain("peer offline", history);
    }

    [TestMethod]
    public async Task DisconnectWhileWaitingToRecoverForgetsOnlyTheDroppedMapping()
    {
        await using var service = await SignedInServiceAsync("test-token", Host, Connect);
        var client = backend.Sessions.Single(s => !s.Map.Host);
        var reconnecting = NextEvent("Reconnecting client mapping.");
        client.Lost.SetResult();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await reconnecting.WaitAsync(limit.Token);
        var status = await service.ExecuteAsync(new("status"), limit.Token);
        Assert.Contains($"{client.Map.Name}  Retrying (relay disconnected)", status);
        Assert.HasCount(2, mappings.Read());
        await service.ExecuteAsync(new("disconnect-tunnel-port", client.Map.Name), limit.Token).WaitAsync(limit.Token);
        Assert.IsTrue(client.Disposed);
        Assert.IsTrue(mappings.Read().Single().Host);
        Assert.IsFalse(backend.Sessions[0].Disposed);
    }

    [TestMethod]
    public async Task ClosingALostMappingCancelsAndAwaitsTheActiveReconnect()
    {
        var map = Connect.OpenMapping();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaningUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var live = new TestSession(map)
        {
            Reopen = async ct =>
            {
                entered.SetResult(ct);
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally
                {
                    cleaningUp.SetResult();
                    await finish.Task.WaitAsync(limit.Token);
                }
            }
        };
        var session = new MappingSession(map, _ => throw new AssertFailedException("Already open."),
            (_, _) => Task.CompletedTask, events.Enqueue, live);
        Task? closing = null;
        try
        {
            live.Lost.SetResult();
            var attempt = await entered.Task.WaitAsync(limit.Token);
            closing = session.DisposeAsync().AsTask();
            await cleaningUp.Task.WaitAsync(limit.Token);
            Assert.IsTrue(attempt.IsCancellationRequested);
            Assert.IsFalse(closing.IsCompleted);
            Assert.IsFalse(live.Disposed);
        }
        finally
        {
            finish.TrySetResult();
            await (closing ?? session.DisposeAsync().AsTask()).WaitAsync(limit.Token);
        }
        Assert.IsTrue(live.Disposed);
    }

    [TestMethod]
    public async Task FailedSaveDoesNotLeaveAnUnrecordedRelayOrForgetAWorkingOne()
    {
        await using var service = await SignedInServiceAsync("test-token");
        var ct = CancellationToken.None;
        await service.ExecuteAsync(Host, ct);
        await service.ExecuteAsync(Connect, ct);
        Directory.CreateDirectory(Path.Combine(stateDirectory.FullName, "mappings.json.pending"));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => service.ExecuteAsync(new("connect", "blue-tunnel.use2", 8081, 5001), ct));
        Assert.IsTrue(backend.Sessions[2].Disposed);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => service.ExecuteAsync(new("disconnect-tunnel-port", "connect:blue-tunnel.use2:8080"), ct));
        Assert.IsFalse(backend.Sessions[1].Disposed);
        CollectionAssert.AreEquivalent(backend.Sessions.Take(2).Select(s => s.Map).ToArray(), mappings.Read());
        Assert.DoesNotContain(":5001", await service.ExecuteAsync(new("status"), ct));
    }

    [TestMethod]
    public async Task LogoutStillClosesRelaysAndRemovesTheGrantWhenForgettingFails()
    {
        await using var service = await SignedInServiceAsync("old-account");
        var ct = CancellationToken.None;
        await service.ExecuteAsync(Host, ct);
        var path = Path.Combine(stateDirectory.FullName, "mappings.json");
        File.Delete(path);
        Directory.CreateDirectory(path);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => service.ExecuteAsync(new("logout"), ct));
        Assert.IsTrue(backend.Sessions.Single().Disposed);
        Assert.IsFalse(credential.IsSignedIn);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => service.ExecuteAsync(new("login", SignIn: new("new-account")), ct));
        Assert.IsFalse(credential.IsSignedIn);
    }

    [TestMethod]
    public async Task AFailedDisconnectKeepsTheRelayOwnedButNeverSavesItAgain()
    {
        await using var service = await SignedInServiceAsync("test-token");
        Task<string> Send(Request request) => service.ExecuteAsync(request, CancellationToken.None);
        await Send(Connect);
        var client = backend.Sessions.Single();
        client.FailCloseOnce = true;
        await Assert.ThrowsExactlyAsync<IOException>(() => Send(new("disconnect-tunnel-port", client.Map.Name)));
        Assert.Contains("Close failed (not saved)", await Send(new("status")));
        await Send(Host);
        Assert.IsTrue(mappings.Read().Single().Host);
        await Send(new("disconnect-tunnel-port", client.Map.Name));
        Assert.IsTrue(client.Disposed);
    }

    // v0.1.16 and v0.1.22 respectively, before clients switched to tunnel-port identities.
    [TestMethod]
    [DataRow("""{"Command":"stop","Tunnel":"connect:blue-tunnel.use2:5000","TunnelPort":0,"LocalPort":0,"SignIn":null,"Version":3,"ServicePid":null,"Region":null}""", "Stopped")]
    [DataRow("""{"Command":"disconnect","Tunnel":"connect:blue-tunnel.use2:5000","TunnelPort":0,"LocalPort":0,"SignIn":null,"Version":3,"ServicePid":null,"Region":null}""", "Disconnected")]
    public async Task AnOlderCliDisconnectsByListenPortWithoutRemovingAnotherMapping(string json, string action)
    {
        // An older CLI names the first mapping by its listen port, 5000, which is the other mapping's tunnel port.
        var other = Mapping.Create(false, "blue-tunnel.use2", 5000, 6000);
        await using var service = await SignedInServiceAsync("test-token", Connect, new("connect", other.Tunnel.ToString(), other.TunnelPort, other.LocalPort));
        using var frame = ReleasedContract.ControlFrame(json);
        var legacy = await ControlServer.ReadRequestAsync(frame, CancellationToken.None);
        Assert.AreEqual($"{action} connect:blue-tunnel.use2:8080.", await service.ExecuteAsync(legacy, CancellationToken.None));
        CollectionAssert.AreEqual(new[] { other }, mappings.Read());
        Assert.IsTrue(backend.Sessions.Single(s => s.Map != other).Disposed);
        Assert.IsFalse(backend.Sessions.Single(s => s.Map == other).Disposed);
        Assert.Contains("Mapping not found", (await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ExecuteAsync(legacy, CancellationToken.None))).Message);
    }

    [TestMethod]
    public async Task CurrentStopUsesShutdownAndAcceptsTheReleasedServiceReply()
    {
        using var sent = new MemoryStream();
        var stopped = await Cli.CaptureAsync(["stop"], async (request, ct) =>
        {
            await Control.WriteAsync(sent, request, ControlJson.Default.Request, ct);
            using var reply = ReleasedContract.ControlFrame("""{"Success":true,"Message":"Service stopping.","Version":3}""");
            return await Control.ReadReplyAsync(reply, ct);
        });
        Assert.AreEqual(0, stopped.Code, stopped.Error);
        Assert.Contains("Service stopping.", stopped.Output);
        var frame = sent.ToArray();
        Assert.AreEqual(frame.Length - sizeof(int), BinaryPrimitives.ReadInt32BigEndian(frame));
        var command = JsonElement.Parse(frame.AsSpan(sizeof(int)));
        Assert.AreEqual(3, command.GetProperty("Version").GetInt32());
        Assert.AreEqual("shutdown", command.GetProperty("Command").GetString());
    }

    [TestMethod]
    public void ReleasedHostMappingKeepsItsTargetAndProtocolAcrossARewrite()
    {
        var path = Path.Combine(stateDirectory.FullName, "mappings.json");
        StateFile.WriteAtomically(path, """{"version":1,"mappings":[{"kind":"host","tunnel":"blue-tunnel.use2","tunnelPort":8080,"localPort":3000,"portProtocol":"https"}]}"""u8.ToArray());
        var route = mappings.Read().Single();
        Assert.AreEqual(Mapping.Create(host: true, "blue-tunnel.use2", tunnelPort: 8080, localPort: 3000, portProtocol: "https"), route);

        mappings.Save([route with { LocalPort = 3100 }]);
        var host = ReleasedContract.ReadStateV1(path).GetProperty("mappings").EnumerateArray().Single();
        Assert.AreEqual("host", host.GetProperty("kind").GetString());
        Assert.AreEqual("blue-tunnel.use2", host.GetProperty("tunnel").GetString());
        Assert.AreEqual(8080, host.GetProperty("tunnelPort").GetInt32());
        Assert.AreEqual(3100, host.GetProperty("localPort").GetInt32());
        Assert.AreEqual("https", host.GetProperty("portProtocol").GetString());
    }

    [TestMethod]
    public async Task ClientMappingsSavedPerListenPortRestoreOncePerTunnelPort()
    {
        mappings.Save([Mapping.Create(false, "blue-tunnel.use2", 8080, 5000)]);
        File.WriteAllText(Path.Combine(stateDirectory.FullName, "mappings.json"), """
            {"version":1,"mappings":[{"kind":"connect","tunnel":"blue-tunnel.use2","tunnelPort":8080,"localPort":5000},
            {"kind":"connect","tunnel":"blue-tunnel.use2","tunnelPort":8080,"localPort":5001}]}
            """);
        await using var service = CreateService(backend);
        var status = await service.ExecuteAsync(new("status"), CancellationToken.None);
        Assert.Contains("localhost:5000 -> blue-tunnel.use2:8080", status);
        Assert.DoesNotContain("5001", status);
        Assert.Contains("Skipped a saved client mapping that repeats a tunnel port.", string.Join('\n', events));
    }

    [TestMethod]
    [DataRow("""{"version":2,"mappings":[]}""")]
    [DataRow("""{"version":1,"mappings":[null]}""")]
    [DataRow("""{"version":1,"mappings":[{"kind":"typo","tunnel":"blue-tunnel.use2","tunnelPort":8080,"localPort":3000}]}""")]
    [DataRow("""{"version":1,"mappings":[{"kind":"host","tunnel":"blue-tunnel.use2","tunnelPort":8080,"localPort":0}]}""")]
    [DataRow("""{"version":1,"mappings":[{"kind":"host","tunnel":"blue-tunnel.use2","tunnelPort":22,"localPort":9422,"portProtocol":"ssh"}]}""")]
    [DataRow("""{"version":1,"mappings":[{"kind":"connect","tunnel":"blue-tunnel.use2","tunnelPort":443,"localPort":8443,"portProtocol":"https"}]}""")]
    [DataRow("""{"version":1,"mappings":[{"kind":"host","tunnel":"blue-tunnel.use2","tunnelPort":8080,"localPort":3000},{"kind":"host","tunnel":"blue-tunnel.use2","tunnelPort":8080,"localPort":3001}]}""")]
    public void InvalidSavedMappingsNeverStartAPartialService(string json)
    {
        mappings.Save([Mapping.Create(true, "blue-tunnel.use2", 8080, 3000)]);
        File.WriteAllText(Path.Combine(stateDirectory.FullName, "mappings.json"), json);
        Assert.Contains("mappings.json", Assert.ThrowsExactly<InvalidDataException>(() => mappings.Read()).Message);
    }

    [TestMethod]
    public async Task DuplicateMappingsAndAccountChangesAreRejectedUntilStopped()
    {
        await using var service = CreateService(new TestBackend());
        var ct = CancellationToken.None;
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ExecuteAsync(new("login"), ct));
        Assert.Contains("credential", (await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ExecuteAsync(new("login", SignIn: new("two words")), ct))).Message);
        await SignInAsync(service, "token");
        await service.ExecuteAsync(Host, ct);
        Assert.Contains("already exists", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ExecuteAsync(Host, ct))).Message);
        // Each tunnel port is its own host mapping, so the same tunnel can host another port, but not to the same target.
        Assert.StartsWith("host:blue-tunnel.use2:8081 ", await service.ExecuteAsync(Host with { TunnelPort = 8081, LocalPort = 3001 }, ct));
        Assert.Contains("already forwards a port to localhost:3000",
            (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ExecuteAsync(Host with { TunnelPort = 8082 }, ct))).Message);
        // Another tunnel has its own host connection, so it can forward to the same target.
        Assert.StartsWith("host:red-tunnel.use2:8080 ", await service.ExecuteAsync(Host with { Tunnel = "red-tunnel.use2" }, ct));
        Assert.Contains("remove active mappings", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ExecuteAsync(new("login", SignIn: new("other")), ct))).Message);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ExecuteAsync(new("unhost"), ct));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ExecuteAsync(new("unhost", "missing"), ct));
        await service.ExecuteAsync(new("unhost", "host:blue-tunnel.use2:8080"), ct);
        await service.ExecuteAsync(new("unhost", "host:blue-tunnel.use2:8081"), ct);
        await service.ExecuteAsync(new("unhost", "host:red-tunnel.use2:8080"), ct);
        Assert.Contains("Deleted blue-tunnel.use2", await service.ExecuteAsync(new("delete", "blue-tunnel.use2"), ct));
        await AssertTunnelAbsentAsync(service, ct);
    }

    [TestMethod]
    public async Task ListShowsTheAccountsTunnelsOnlyAfterSignIn()
    {
        await using var service = CreateService(backend);
        Task<(int Code, string Output, string Error)> List() => Cli.CaptureAsync(["list"], service.ExecuteAsync);
        var anonymous = await List();
        Assert.AreEqual(1, anonymous.Code);
        Assert.Contains("Run 'login' first", anonymous.Error);
        Assert.IsEmpty(anonymous.Output);
        await SignInAsync(service, "token");
        var empty = await List();
        Assert.AreEqual(0, empty.Code);
        Assert.AreEqual("No tunnels found. Run 'create' to create one." + Environment.NewLine, empty.Output);
        backend.Tunnels.Add(new("blue-tunnel.use2", 1, null, null, [8080]));
        var result = await List();
        Assert.AreEqual(0, result.Code);
        Assert.AreEqual(string.Join(Environment.NewLine, "TUNNEL            HOSTS  CLIENTS  EXPIRES  PORTS",
            "blue-tunnel.use2  1      -        -        8080", ""), result.Output);
    }

    [TestMethod]
    public async Task RegisteredSshMappingsUseTheSameServiceWithoutDependingOnGitHub()
    {
        var servers = new SshServers(stateDirectory.FullName);
        var ssh = new TestBackend();
        await using var service = new TunnelService(new(backend, () => credential.IsSignedIn, servers, _ => ssh), credential, mappings, events.Enqueue);
        Task<(int Code, string Output, string Error)> Run(params string[] args) => Cli.CaptureAsync(args, service.ExecuteAsync);
        Assert.Contains("Registered SSH server lab", (await Run("server", "add", "lab", "relay@example.test")).Output);
        var saved = new SshServers(stateDirectory.FullName).Get("lab");
        Assert.AreEqual(Path.Combine(stateDirectory.FullName, ".ssh", "id_rsa"), saved.IdentityFile(stateDirectory.FullName));
        Assert.AreEqual(22, saved.Port);
        Assert.Contains("already exists", (await Run("server", "add", "lab", "other@example.test")).Error);
        Assert.Contains("relay@example.test", (await Run("server", "list")).Output);
        const string id = "ssh/lab/sample";
        ssh.Tunnels.Add(new(id, null, null, null, [8080]));
        Assert.Contains(id, (await Run("list")).Output);
        Assert.AreEqual(0, (await Run("host", id + ":8080:3000")).Code);
        Assert.AreEqual(0, (await Run("connect", id + ":8080:5000")).Code);
        Assert.AreEqual(1, (await Run("server", "remove", "lab")).Code);
        Assert.IsEmpty(backend.Sessions);
        await SignInAsync(service, "synthetic");
        Assert.HasCount(2, mappings.Read());
        backend.Tunnels.Add(new("cloud-tunnel.use2", null, null, null, []));
        var combined = await Run("list");
        Assert.Contains("cloud-tunnel.use2", combined.Output);
        Assert.Contains(id, combined.Output);
        backend.ListError = new IOException("cloud unavailable");
        var partial = await Run("list");
        Assert.AreEqual(1, partial.Code);
        Assert.Contains(id, partial.Error);
        Assert.Contains("cloud unavailable", partial.Error);
        Assert.AreEqual(0, (await Run("list", "--server", "lab")).Code);
        Assert.AreEqual(0, (await Run("disconnect", id + ":8080")).Code);
        Assert.AreEqual(0, (await Run("unhost", id + ":8080")).Code);
        Assert.Contains("Removed local SSH server registration lab", (await Run("server", "remove", "lab")).Output);
        Assert.Contains("No SSH servers", (await Run("server", "list")).Output);
        Assert.Contains("server list", (await Run("server", "remove", "lab")).Error);
        Assert.IsEmpty(new SshServers(stateDirectory.FullName).All);
    }

    [TestMethod]
    [DataRow("missing-user", 22)]
    [DataRow("@host.example", 22)]
    [DataRow("relay@host/name", 22)]
    [DataRow("relay\nname@host.example", 22)]
    [DataRow("relay@host.example", 0)]
    [DataRow("relay@host.example", 65536)]
    public async Task InvalidSshRegistrationsLeaveOtherServersIntact(string destination, int port)
    {
        await using var service = CreateService(backend);
        Assert.AreEqual(0, (await AddServerAsync(service, "first", "relay@first.example")).Code);
        var result = await AddServerAsync(service, "invalid", destination, "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.AreNotEqual(0, result.Code);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.Error));
        var registrations = new SshServers(stateDirectory.FullName);
        Assert.AreEqual("first", registrations.All.Single().Name);
        Assert.ThrowsExactly<ArgumentException>(() => registrations.Get("invalid"));
    }

    [TestMethod]
    public async Task MultipleSshIdentitiesKeepTheirOwnAddressKeyAndPortAcrossRestart()
    {
        await using var service = CreateService(backend);
        async Task Register(string name, string address, string port, string key) =>
            Assert.AreEqual(0, (await AddServerAsync(service, name, address, "--port", port, "--key", key)).Code);
        await Register("first", "one@[::1]", "1", "~/relay-key");
        var identity = Path.Combine(stateDirectory.FullName, "second-key");
        await Register("second", "two@relay.example", "65535", identity);
        var servers = new SshServers(stateDirectory.FullName);
        var first = servers.Get("first");
        Assert.AreEqual(("one", "::1"), first.Address());
        Assert.AreEqual(Path.Combine(stateDirectory.FullName, "relay-key"), first.IdentityFile(stateDirectory.FullName));
        Assert.AreEqual(1, first.Port);
        Assert.Contains("two@relay.example  port 65535", servers.List());
        Assert.AreNotEqual(first.Owner, servers.Get("second").Owner);
        servers.Remove("first");
        var remaining = new SshServers(stateDirectory.FullName).All.Single();
        Assert.AreEqual(("two", "relay.example"), remaining.Address());
        Assert.AreEqual(identity, remaining.IdentityFile(stateDirectory.FullName));
    }

    private static Task<(int Code, string Output, string Error)> AddServerAsync(TunnelService service, string name, string destination, params string[] options) =>
        Cli.CaptureAsync(["server", "add", name, destination, .. options], service.ExecuteAsync);

    [TestMethod]
    public void FullSshRegistryRemainsReadableAndRejectsAnAdditionalRegistration()
    {
        var registry = new SshServers(stateDirectory.FullName);
        var server = new SshServer("extra", "relay@host", 22, null, Guid.NewGuid());
        for (var i = 0; i < 32; i++) registry.Add(server with { Name = $"s{i}" });
        var reloaded = new SshServers(stateDirectory.FullName);
        Assert.Contains("limit", Assert.ThrowsExactly<InvalidOperationException>(() => reloaded.Add(server)).Message);
        Assert.HasCount(32, new SshServers(stateDirectory.FullName).All);
    }

    [TestMethod]
    public void InvalidPersistedSshIdentitiesCannotRedirectRestoredMappings()
    {
        var registry = new SshServers(stateDirectory.FullName);
        var valid = new SshServer("lab", "relay@localhost", 22, null, Guid.NewGuid());
        registry.Add(valid);
        var path = Path.Combine(stateDirectory.FullName, "ssh-servers.json");
        void Write(int version, params SshServer[] servers) =>
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new ServerRegistrations(version, servers), MappingJson.Default.ServerRegistrations));
        Write(2, valid);
        Assert.ThrowsExactly<InvalidDataException>(() => new SshServers(stateDirectory.FullName));
        Write(1, valid, valid with { Destination = "another@localhost" });
        Assert.Contains("Duplicate", Assert.ThrowsExactly<InvalidDataException>(() => new SshServers(stateDirectory.FullName)).Message);
        foreach (var invalid in new[] { valid with { Key = "relative-private-key" }, valid with { Owner = Guid.Empty }, valid with { Name = "../other" } })
        {
            Write(1, invalid);
            Assert.ThrowsExactly<ArgumentException>(() => new SshServers(stateDirectory.FullName));
        }
    }

    [TestMethod]
    public async Task RegionsAndRegionalCreatesRequireSignInAndReachTheBackend()
    {
        var backend = new TestBackend
        {
            Regions =
            {
                new("usw2", "WestUs2", TimeSpan.FromMilliseconds(203), null, null, null, false),
                new("brs", "BrazilSouth", null, null, null, null, false),
                new("euw", "WestEurope", TimeSpan.FromMilliseconds(39), null, null, null, false),
                new("eun1", "NorthEurope", TimeSpan.FromMilliseconds(39), null, null, null, false),
            }
        };
        await using var service = CreateService(backend);
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[][] remoteCommands = [["regions"], ["create", "--region", "euw"], ["create", "build-vm", "--region", "usw2"]];
        foreach (var command in remoteCommands)
        {
            error.GetStringBuilder().Clear();
            Assert.AreEqual(1, await Cli.RunAsync(command, output, error, service.ExecuteAsync));
            Assert.Contains("Run 'login' first", error.ToString());
        }
        await SignInAsync(service, "token");
        foreach (var command in remoteCommands.Append(["create"]))
            Assert.AreEqual(0, await Cli.RunAsync(command, output, error, service.ExecuteAsync));
        // Fastest first, ties by name, unmeasured last; no footer without a recommended region.
        Assert.AreEqual(string.Join(Environment.NewLine,
            "REGION  LOCATION     LATENCY  AVAILABILITY  LOAD  REASON",
            "eun1    NorthEurope  39 ms    -             -     -",
            "euw     WestEurope   39 ms    -             -     -",
            "usw2    WestUs2      203 ms   -             -     -",
            "brs     BrazilSouth  -        -             -     -",
            "blue-tunnel.euw", "build-vm.usw2", "blue-tunnel.use2", ""), output.ToString());
        Assert.Contains("region", (await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => service.ExecuteAsync(new("create-in-region"), CancellationToken.None))).Message);
        foreach (var id in new string?[] { null, " " })
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ExecuteAsync(new("create-with-id", id), CancellationToken.None));
        CollectionAssert.AreEqual(new string?[] { "euw", "usw2", null }, backend.CreatedRegions);
    }

    [TestMethod]
    public async Task ValidPortBoundariesArePreservedWithoutNarrowingOrWrapping()
    {
        await using var service = CreateService(new TestBackend());
        await service.ExecuteAsync(new("login", SignIn: new("t")), CancellationToken.None);
        Assert.Contains(":1 -> localhost:65535", await service.ExecuteAsync(new("host", "blue-tunnel.use2", 1, 65535), CancellationToken.None));
        Assert.Contains("localhost:1 -> blue-tunnel.use2:65535", await service.ExecuteAsync(new("connect", "blue-tunnel.use2", 65535, 1), CancellationToken.None));
    }

    [TestMethod]
    [DataRow(null, 8080, 5000)]
    [DataRow("blue-tunnel", 8080, 5000)]
    [DataRow("blue-tunnel.invalid!", 8080, 5000)]
    [DataRow("blue-tunnel.use2", 65536, 5000)]
    [DataRow("blue-tunnel.use2", 8080, 0)]
    public void InvalidPortOrTunnelIdentifierCannotReachTheSdk(string? id, int tunnelPort, int listenPort)
    {
        Assert.ThrowsExactly<ArgumentException>(() => Mapping.Create(false, id, tunnelPort, listenPort));
    }

    [TestMethod]
    public async Task JsonNullOrTruncatedFramesDoNotBecomeValidRequests()
    {
        using var jsonNull = new MemoryStream([0, 0, 0, 4, (byte)'n', (byte)'u', (byte)'l', (byte)'l']);
        Assert.Contains("Empty control message", (await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Control.ReadAsync(jsonNull, ControlJson.Default.Request, CancellationToken.None))).Message);
        using var truncated = new MemoryStream([0, 0, 0, 4, 1]);
        await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => Control.ReadAsync(truncated, ControlJson.Default.Request, CancellationToken.None));
        using var empty = new MemoryStream([0, 0, 0, 0]);
        Assert.Contains("length", (await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Control.ReadAsync(empty, ControlJson.Default.Request, CancellationToken.None))).Message);
    }

    [TestMethod]
    public async Task LargestValidControlFrameIsFlushedAndRoundTrips()
    {
        var empty = new Request("unhost", Tunnel: "");
        var overhead = JsonSerializer.SerializeToUtf8Bytes(empty, ControlJson.Default.Request).Length;
        var request = empty with { Tunnel = new string('x', 32 * 1024 - overhead) };
        using var wire = new MemoryStream();
        using var buffered = new BufferedStream(wire, 64 * 1024);
        await Control.WriteAsync(buffered, request, ControlJson.Default.Request, CancellationToken.None);
        Assert.AreEqual(32 * 1024 + sizeof(int), wire.Length);
        wire.Position = 0;
        Assert.AreEqual(request, await Control.ReadAsync(wire, ControlJson.Default.Request, CancellationToken.None));
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Control.WriteAsync(Stream.Null,
            request with { Tunnel = request.Tunnel + "x" }, ControlJson.Default.Request, CancellationToken.None));
        Assert.Contains("too large", error.Message);
    }

    [TestMethod]
    public async Task OversizedCatalogReturnsABoundedErrorInsteadOfBreakingThePipe()
    {
        using var wire = new MemoryStream();
        await Control.WriteReplyAsync(wire, new(true, new string('x', 32 * 1024)), CancellationToken.None);
        wire.Position = 0;
        var reply = await Control.ReadAsync(wire, ControlJson.Default.Reply, CancellationToken.None);
        Assert.IsFalse(reply.Success);
        Assert.Contains("list --server", reply.Message);
    }

    [TestMethod]
    public async Task ShutdownClosesActiveSessionsButPreservesTheSignIn()
    {
        await using var service = await SignedInServiceAsync("user-token");
        var ct = CancellationToken.None;
        Assert.AreEqual("user-token", await credential.RequireTokenAsync(ct));
        var missing = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ExecuteAsync(new("delete", "missing-tunnel.use2"), ct));
        Assert.Contains("not found", missing.Message);
        await service.ExecuteAsync(Host, ct);
        var stopped = await Cli.CaptureAsync(["stop"], service.ExecuteAsync);
        Assert.AreEqual(0, stopped.Code);
        Assert.Contains("stopping", stopped.Output);
        Assert.IsTrue(backend.Sessions.Single().Disposed);
        Assert.AreEqual(backend.Sessions.Single().Map, mappings.Read().Single());
        Assert.AreEqual("user-token", await credential.RequireTokenAsync(ct));
        await AssertTunnelAbsentAsync(service, ct);
    }

    [TestMethod]
    public async Task TrayUpdateStopsOnlyItsOriginalServiceAndPreservesSavedSignIn()
    {
        await using var state = CreateService(backend);
        using var pipe = new TestPipe(10);
        var server = pipe.ServeAsync(state, TextWriter.Null, events.Enqueue);
        try
        {
            await pipe.SendAsync(new("login", SignIn: new("test-only-token")));
            await pipe.SendAsync(Host);
            foreach (var pid in new int?[] { null, -1 })
                Assert.Contains("instance has changed", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                    () => pipe.SendAsync(new("shutdown-for-update", ServicePid: pid)))).Message);
            Assert.IsFalse(backend.Sessions.Single().Disposed);
            Assert.Contains("host:blue-tunnel", await pipe.SendAsync(new("status")));
            var target = await pipe.SendAsync(new("service-pid"));
            Assert.AreEqual(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), target);
            await DevTunnelSvc.Updates.UpdateHandoff.StopAsync(Environment.ProcessId, pipe.SendAsync, pipe.Token);
            await server.WaitAsync(pipe.Token);
            Assert.IsTrue(backend.Sessions.Single().Disposed);
            Assert.AreEqual("test-only-token", await credential.RequireTokenAsync(pipe.Token));
        }
        finally { await pipe.StopAsync(server); }
    }

    [TestMethod]
    public async Task MalformedClientCannotStopOrPoisonTheNextControlConnection()
    {
        await using var service = CreateService(new TestBackend());
        var name = $"DevTunnelSvc-test-{Guid.NewGuid():N}";
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var log = new StringWriter();
        var server = ControlServer.RunAsync(name, service.ExecuteAsync, log, events.Enqueue, ct.Token);
        try
        {
            using (var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, Control.Options))
            {
                await pipe.ConnectAsync(ct.Token);
                await pipe.WriteAsync(new byte[] { 0x7f, 0xff, 0xff, 0xff }, ct.Token);
            }
            Assert.Contains("running", await Control.SendAsync(new("status"), name, ct.Token));
            Assert.Contains("InvalidDataException", log.ToString());
            Assert.Contains("Control connection failed: InvalidDataException", string.Join('\n', events));
            await Control.SendAsync(new("shutdown"), name, ct.Token);
        }
        finally { await ct.CancelAsync(); await server; }
    }

    [TestMethod]
    public void ServiceAndUpdateAreMutuallyExclusive()
    {
        var dir = Directory.CreateTempSubdirectory("devtunnel-lease-");
        try
        {
            var stateDirectory = Path.Combine(dir.FullName, "state");
            using (InstanceLease.Acquire(stateDirectory))
            {
                Assert.IsTrue(File.Exists(Path.Combine(stateDirectory, "service.lock")));
                Assert.Contains("Stop the service", Assert.ThrowsExactly<IOException>(() => InstanceLease.Acquire(stateDirectory)).Message);
            }

            using var restarted = InstanceLease.Acquire(stateDirectory);
            Assert.IsTrue(restarted.CanWrite);
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public async Task CommandHistoryRecordsOutcomesWithoutLoggingArgumentsRepliesOrUnknownInput()
    {
        await using var service = CreateService(new TestBackend());
        var ct = CancellationToken.None;
        await service.ExecuteAsync(new("login", SignIn: new("synthetic-secret")), ct);
        var connect = new Request("connect", "blue-tunnel.use2", 8080, 5000);
        await service.ExecuteAsync(connect, ct);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ExecuteAsync(connect, ct));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ExecuteAsync(new("untrusted\ncommand"), ct));
        await service.ExecuteAsync(new("status"), ct);
        await service.ExecuteAsync(new("service-pid"), ct);
        await service.ExecuteAsync(new("disconnect", "connect:blue-tunnel.use2:5000"), ct);
        await service.ExecuteAsync(new("logout"), ct);
        var history = string.Join('\n', events);
        foreach (var op in new[] { "login", "connect", "disconnect", "logout" }) Assert.Contains($"Command {op} completed.", history);
        Assert.Contains("Control connect failed: InvalidOperationException", history);
        Assert.Contains("Control request failed: ArgumentException", history);
        foreach (var privateText in new[] { "synthetic-secret", "blue-tunnel", "5000", "8080", "untrusted", "signed in", "status", "service-pid" })
            Assert.DoesNotContain(privateText, history);
    }

    private sealed class TestBackend : ICloudTunnelProvider
    {
        public List<TestSession> Sessions { get; } = [];
        public List<TunnelSummary> Tunnels { get; } = [];
        public List<TunnelRegion> Regions { get; } = [];
        public List<string?> CreatedRegions { get; } = [];
        public bool Fail { get; init; }
        public IOException? ListError { get; set; }
        public Func<Mapping, CancellationToken, Task<ILiveTunnel>>? Open { get; init; }
        public Task<string> CreateAsync(string? tunnelId, string? region, CancellationToken ct)
        {
            CreatedRegions.Add(region);
            return Task.FromResult($"{tunnelId ?? "blue-tunnel"}.{region ?? "use2"}");
        }
        public Task<IReadOnlyList<TunnelSummary>> ListAsync(CancellationToken ct) => ListError is null
            ? Task.FromResult<IReadOnlyList<TunnelSummary>>(Tunnels) : throw ListError;
        public Task<IReadOnlyList<TunnelRegion>> ListRegionsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TunnelRegion>>(Regions);
        public Task<bool> DeleteAsync(TunnelKey key, CancellationToken ct) => Task.FromResult(key.Id != "missing-tunnel");
        public Task<ILiveTunnel> OpenAsync(Mapping map, CancellationToken ct)
        {
            if (Open is not null) return Open(map, ct);
            if (Fail) throw new InvalidOperationException("permission denied");
            var session = new TestSession(map);
            lock (Sessions) Sessions.Add(session);
            return Task.FromResult<ILiveTunnel>(session);
        }
    }

    private sealed class TestSession(Mapping map) : ILiveTunnel
    {
        public Mapping Map => map;
        public string State => "Connected";
        public TaskCompletionSource Lost { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ConnectionLost => Lost.Task;
        public Func<CancellationToken, Task> Reopen { private get; init; } = _ => throw new AssertFailedException("Unexpected reconnect.");
        public Task ReconnectAsync(CancellationToken ct) => Reopen(ct);
        public bool Disposed { get; private set; }
        public bool FailCloseOnce { get; set; }
        public ValueTask DisposeAsync()
        {
            if (FailCloseOnce) { FailCloseOnce = false; throw new IOException("Close failed."); }
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
