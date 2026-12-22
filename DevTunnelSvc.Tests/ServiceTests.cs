using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Text.Json;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed partial class ServiceTests : IAsyncDisposable
{
    private DirectoryInfo stateDirectory = null!;
    private MappingFile mappings = null!;
    private readonly ConcurrentQueue<string> events = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> pendingEvents = new(StringComparer.Ordinal);
    private TestBackend backend = null!;
    private readonly HttpClient http = HttpStub.Respond(Respond);
    private const string Origin = "https://lab.invalid/";
    private string Registry => Path.Combine(stateDirectory.FullName, "test-relays");
    private string? SavedAccount => backend.Get("lab").Server.Credentials(Registry, Cli.Credentials).Read()?.AccessToken;
    private readonly TestPorts appPorts = new();
    private static readonly Request Host = new("host", "relay/lab/blue-tunnel", 8080, 3000);
    private static readonly Request Connect = new("connect", "relay/lab/blue-tunnel", 8080, 5000);
    private static readonly string[] ConnectCommand = ["connect", "lab/blue-tunnel:8080:5000"];

    [TestInitialize]
    public void SetUp()
    {
        stateDirectory = Directory.CreateTempSubdirectory("devtunnel-service-tests-");
        mappings = new(stateDirectory.FullName);
        backend = new(Registry, http);
        backend.Add("lab", Origin);
    }

    public async ValueTask DisposeAsync()
    {
        if (backend is not null) await backend.DisposeAsync();
        http.Dispose();
        appPorts.Dispose();
        stateDirectory?.Delete(true);
    }

    private static HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == RelayApi.Exchange) return HttpStub.RelayAccess();
        if (request.Method == HttpMethod.Delete)
            return new(path.EndsWith("/missing-tunnel", StringComparison.Ordinal) ? HttpStatusCode.NotFound : HttpStatusCode.NoContent);
        Assert.AreEqual(RelayApi.Tunnels, path);
        if (request.Method == HttpMethod.Get)
            return HttpStub.Json("""
                [{"name":"web","hosted":true,"ports":[8080,443],"connections":2,"bytes":390,"expiresAt":null},
                 {"name":"build","hosted":false,"ports":[],"connections":0,"bytes":0,"expiresAt":"2026-12-25T15:02:00+02:00"}]
                """);
        Assert.AreEqual(HttpMethod.Post, request.Method);
        return HttpStub.Json("""{"name":"blue-tunnel","hosted":false,"ports":[],"connections":0,"bytes":0,"expiresAt":null}""");
    }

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

    private TunnelService CreateService(RelayServers relays, bool managed = false, AppElevation? elevation = null) =>
        new(relays, mappings, RecordEvent, Access(managed), elevation);

    private static Request Login(string token) =>
        new("relay-login", SignIn: new(token), Server: "lab") { RelayOrigin = Origin };

    private static Task<string> SignInAsync(TunnelService service, string token, CancellationToken ct = default) =>
        service.ExecuteAsync(Login(token), ct);

    private static async Task AssertTunnelAbsentAsync(TunnelService service, CancellationToken ct) =>
        Assert.DoesNotContain("blue-tunnel", await service.ExecuteAsync(new("status"), ct));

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
            var create = new Request("relay-create", Server: "lab");
            Assert.Contains("login --server lab", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => pipe.SendAsync(create))).Message);
            Assert.Contains("Signed in", await pipe.SendAsync(Login("test-credential")));
            Assert.AreEqual("lab/blue-tunnel", await pipe.SendAsync(create));
            using var output = new StringWriter();
            using var error = new StringWriter();
            Task<int> Run(params string[] args) => Cli.RunAsync(args, output, error, pipe.SendAsync);
            Assert.AreEqual(0, await Run("host", "lab/blue-tunnel:8080:3000"));
            Assert.AreEqual(0, await Run(ConnectCommand));
            Assert.Contains("connect:lab/blue-tunnel:8080", output.ToString());
            Assert.Contains("host:lab/blue-tunnel:8080", output.ToString());
            Assert.IsEmpty(error.ToString());
            Assert.AreEqual((8080, 3000), (backend.Sessions[0].Map.TunnelPort, backend.Sessions[0].Map.LocalPort));
            Assert.AreEqual((8080, 5000), (backend.Sessions[1].Map.TunnelPort, backend.Sessions[1].Map.LocalPort));
            var status = await pipe.SendAsync(new("status"));
            Assert.StartsWith("Service running; signed in.", status);
            Assert.Contains("localhost:5000 -> lab/blue-tunnel:8080", status);
            Assert.Contains("lab/blue-tunnel:8080 -> localhost:3000", status);
            Assert.DoesNotContain("relay/", status);
            Assert.DoesNotContain("test-credential", status);
            var details = JsonSerializer.Deserialize(await pipe.SendAsync(new(LocalStatus.Command)), StatusJson.Default.LocalStatus)!;
            Assert.IsTrue(details.SignedIn);
            Assert.AreEqual("localhost:3000", details.Mappings.Single(m => m.Host).LocalEndpoint);
            CollectionAssert.AreEquivalent(new LocalMappingStatus[] { new(true, "lab/blue-tunnel", 8080, 3000, "Connected"),
                new(false, "lab/blue-tunnel", 8080, 5000, "Connected") }, details.Mappings);
            Assert.Contains("unhost", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => pipe.SendAsync(new("delete", "relay/lab/blue-tunnel")))).Message);
            Assert.AreEqual(0, await Run("unhost", "host:lab/blue-tunnel:8080"));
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
        backend.Fail = true;
        await using var state = CreateService(backend);
        await SignInAsync(state, "token");
        var result = await Cli.CaptureAsync(ConnectCommand, state.ExecuteAsync);
        Assert.AreNotEqual(0, result.Code);
        Assert.Contains("permission denied", result.Error);
        await AssertTunnelAbsentAsync(state, CancellationToken.None);
        Request[] invalid = [Host with { TunnelPort = 0 }, Connect with { LocalPort = 65536 }, new("connect", "relay/lab/..", 1, 2),
            Host with { Command = "host-ip" }, Host with { Command = "host-ip", TargetIp = "example.invalid" },
            Host with { Command = "host-ssh", TargetIp = "127.0.0.2" }, Connect with { TargetIp = "127.0.0.2" },
            Host with { Command = "host-with-protocol" }, Host with { Tunnel = "blue-tunnel.use2" }, Connect with { Tunnel = "ssh/lab/web" }];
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
    public async Task ReleasedHostMappingWithoutAnAddressRestoresOnLoopback()
    {
        StateFile.WriteAtomically(Path.Combine(stateDirectory.FullName, "mappings.json"), """
            {"version":2,"mappings":[{"kind":"host","tunnel":"lab/web","tunnelPort":8080,"localPort":3000}]}
            """u8.ToArray());
        var ready = NextEvent("Restored host mapping.");
        await using var service = CreateService(backend);
        await ready.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(new IPEndPoint(IPAddress.Loopback, 3000), backend.Sessions.Single().Map.HostTarget);
    }

    [TestMethod]
    public async Task HostTargetIpSurvivesTheControlPipeAndRestartWithoutChangingRemoval()
    {
        const string route = "lab/web:80 -> [2001:db8::5]:80";
        await using (var service = await SignedInServiceAsync("test-token"))
        {
            using var pipe = new TestPipe(10);
            var server = pipe.ServeAsync(service, TextWriter.Null, RecordEvent);
            try
            {
                var result = await Cli.CaptureAsync(["host", "--target-ip", "2001:db8::5", "web:80"], pipe.SendAsync);
                Assert.AreEqual(0, result.Code, result.Error);
                Assert.Contains(route, result.Output);
                var tray = await TrayStatusReader.ReadLocalAsync(pipe.Name, pipe.Token);
                Assert.AreEqual("[2001:db8::5]:80", tray.Mappings.Single().LocalEndpoint);
            }
            finally { await pipe.StopAsync(server); }
        }

        var saved = ReadMappingsV2(Path.Combine(stateDirectory.FullName, "mappings.json"))[0];
        Assert.AreEqual("host-ip", saved.GetProperty("kind").GetString());
        Assert.AreEqual("2001:db8::5", saved.GetProperty("targetIp").GetString());
        await using var fresh = new TestBackend(Registry, http);
        var ready = NextEvent("Restored host mapping.");
        await using var restored = CreateService(fresh);
        await ready.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(new IPEndPoint(IPAddress.Parse("2001:db8::5"), 80), fresh.Sessions.Single().Map.HostTarget);
        Assert.Contains(route, await restored.ExecuteAsync(new("status"), CancellationToken.None));
        Assert.Contains("already exists", (await Cli.CaptureAsync(["host", "web:80"], restored.ExecuteAsync)).Error);
        Assert.AreEqual(0, (await Cli.CaptureAsync(["unhost", "web:80"], restored.ExecuteAsync)).Code);
        Assert.IsEmpty(mappings.Read());
        Assert.DoesNotContain("2001:db8", string.Join('\n', events));
    }

    [TestMethod]
    public async Task RestartRestoresBothRoutesAndDisconnectForgetsOnlyTheNamedClient()
    {
        var host = Host.OpenMapping();
        var client = Connect.OpenMapping();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = limit.Token;
        await using (var service = CreateService(backend))
        {
            await SignInAsync(service, "test-only-token", ct);
            var result = await Cli.CaptureAsync(["host", $"{host.Tunnel}:8080:3000"], service.ExecuteAsync);
            Assert.AreEqual(0, result.Code, result.Error);
            await service.ExecuteAsync(new("connect", client.Tunnel.ToString(), client.TunnelPort, client.LocalPort), ct);
            await service.ExecuteAsync(new("shutdown-for-update", ServicePid: Environment.ProcessId), ct);
        }
        Assert.IsTrue(backend.Sessions.All(s => s.Disposed));
        await using var next = new TestBackend(Registry, http);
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
        await using var again = CreateService(backend);
        Assert.DoesNotContain(client.Name, await again.ExecuteAsync(new("status"), ct));
        await again.ExecuteAsync(new("logout"), ct);
        Assert.IsEmpty(mappings.Read());
        Assert.IsFalse(backend.SignedIn);
    }

    [TestMethod]
    public async Task PendingRestoreDoesNotBlockStatusAndCanBeStoppedBeforeThePeerAppears()
    {
        var map = Mapping.Create(false, "lab/blue-tunnel", 8080, 5000);
        mappings.Save([map]);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await backend.Get("lab").Login.ReplaceAsync(new("test-token"), limit.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = false;
        backend.Open = async (_, ct) =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { cancelled = ct.IsCancellationRequested; }
            throw new AssertFailedException();
        };
        await using var service = CreateService(backend);
        await entered.Task.WaitAsync(limit.Token);
        Assert.Contains($"{map.Name}  Restoring", await service.ExecuteAsync(new("status"), limit.Token));
        // A pre-flattening CLI's wire request names a client by its listen port and must still remove just this mapping.
        await service.ExecuteAsync(new("stop", "connect:relay/lab/blue-tunnel:5000"), limit.Token).WaitAsync(limit.Token);
        Assert.IsTrue(cancelled);
        Assert.IsEmpty(mappings.Read());
        Assert.DoesNotContain(map.Name, await service.ExecuteAsync(new("status"), limit.Token));
    }

    [TestMethod]
    public async Task OfflineRestoreReportsFailureThenRetriesTheSameRoute()
    {
        var map = Mapping.Create(true, "lab/blue-tunnel", 8080, 3000);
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
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => service.ExecuteAsync(new("connect", "relay/lab/blue-tunnel", 8081, 5001), ct));
        Assert.IsTrue(backend.Sessions[2].Disposed);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => service.ExecuteAsync(new("disconnect-tunnel-port", "connect:relay/lab/blue-tunnel:8080"), ct));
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
        Assert.IsFalse(backend.SignedIn);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => SignInAsync(service, "new-account", ct));
        Assert.IsFalse(backend.SignedIn);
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
    [DataRow("""{"Command":"stop","Tunnel":"connect:relay/lab/blue-tunnel:5000","TunnelPort":0,"LocalPort":0,"SignIn":null,"Version":3,"ServicePid":null,"Region":null}""", "Stopped")]
    [DataRow("""{"Command":"disconnect","Tunnel":"connect:relay/lab/blue-tunnel:5000","TunnelPort":0,"LocalPort":0,"SignIn":null,"Version":3,"ServicePid":null,"Region":null}""", "Disconnected")]
    public async Task AnOlderCliDisconnectsByListenPortWithoutRemovingAnotherMapping(string json, string action)
    {
        // An older CLI names the first mapping by its listen port, 5000, which is the other mapping's tunnel port.
        var other = Mapping.Create(false, "lab/blue-tunnel", 5000, 6000);
        await using var service = await SignedInServiceAsync("test-token", Connect, new("connect", other.Tunnel.ToString(), other.TunnelPort, other.LocalPort));
        using var frame = ReleasedContract.ControlFrame(json);
        var legacy = await ControlServer.ReadRequestAsync(frame, CancellationToken.None);
        Assert.AreEqual($"{action} connect:lab/blue-tunnel:8080.", await service.ExecuteAsync(legacy, CancellationToken.None));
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
    public void UpgradeKeepsOnlyRelayRoutesAndRewritesTheReleasedMappingFile()
    {
        var path = Path.Combine(stateDirectory.FullName, "mappings.json");
        StateFile.WriteAtomically(path, """
            {"version":1,"mappings":[
                {"kind":"host","tunnel":"blue-tunnel.use2","tunnelPort":8080,"localPort":3000,"portProtocol":"https"},
                {"kind":"connect","tunnel":"ssh/lab/web","tunnelPort":8080,"localPort":5000},
                {"kind":"host","tunnel":"relay/lab/web","tunnelPort":8080,"localPort":3100,"portProtocol":"auto"},
                {"kind":"connect","tunnel":"blue-tunnel.use2","tunnelPort":8080,"localPort":5001},
                {"kind":"host","tunnel":"ssh/lab/web","tunnelPort":8080,"localPort":3001},
                {"kind":"connect","tunnel":"relay/lab/web","tunnelPort":8080,"localPort":5100}
            ]}
            """u8.ToArray());
        UpdateMigrations.Run(stateDirectory.FullName, RecordEvent);
        var routes = mappings.Read();
        Assert.HasCount(2, routes);
        Assert.AreEqual("lab/web:8080 -> localhost:3100", routes.Single(m => m.Host).Route);
        Assert.AreEqual("localhost:5100 -> lab/web:8080", routes.Single(m => !m.Host).Route);
        var kept = ReadMappingsV2(path).EnumerateArray().ToArray();
        Assert.HasCount(2, kept);
        Assert.IsTrue(kept.All(m => m.GetProperty("tunnel").GetString() == "lab/web"));
        var host = kept.Single(m => m.GetProperty("kind").GetString() == "host");
        Assert.AreEqual(8080, host.GetProperty("tunnelPort").GetInt32());
        Assert.AreEqual(3100, host.GetProperty("localPort").GetInt32());
        CollectionAssert.AreEquivalent(routes, mappings.Read());
    }

    private static JsonElement ReadMappingsV2(string path)
    {
        var file = JsonElement.Parse(File.ReadAllBytes(path));
        Assert.AreEqual(2, file.GetProperty("version").GetInt32());
        return file.GetProperty("mappings");
    }

    [TestMethod]
    public async Task InstalledRefreshRewritesRelayOnlyMappingsOnceWithoutChangingAliasesPortsOrApprovals()
    {
        var path = Path.Combine(stateDirectory.FullName, "mappings.json");
        StateFile.WriteAtomically(path, """
            {"version":1,"mappings":[
                {"kind":"host-elevated-app","tunnel":"relay/lab/terminal","tunnelPort":8022,"localPort":10022,
                 "approvalId":"b22e23ba-dba0-430f-ac1e-683b95301276"},
                {"kind":"connect","tunnel":"relay/relay/web","tunnelPort":443,"localPort":5443}
            ]}
            """u8.ToArray());
        using var updating = InstanceLease.Acquire(stateDirectory.FullName);
        Assert.ThrowsExactly<InvalidDataException>(() => mappings.Read());
        var image = Path.Combine(stateDirectory.FullName, "installed");
        var startup = Path.Combine(stateDirectory.FullName, "startup");
        Task Register(string executable, bool refreshOnly, CancellationToken ct)
        {
            Assert.IsTrue(refreshOnly, "Migration must not enable startup.");
            return File.WriteAllTextAsync(startup, executable, ct);
        }
        await UpdateInstallation.FinishInstallAsync(image, stateDirectory.FullName, Register, refreshOnly: true, CancellationToken.None);
        Assert.AreEqual(image, File.ReadAllText(startup));
        var saved = ReadMappingsV2(path);
        Assert.AreEqual("lab/terminal", saved[0].GetProperty("tunnel").GetString());
        Assert.AreEqual("b22e23ba-dba0-430f-ac1e-683b95301276", saved[0].GetProperty("approvalId").GetString());
        Assert.AreEqual("relay/web", saved[1].GetProperty("tunnel").GetString());
        var restored = mappings.Read();
        Assert.AreEqual("lab/terminal:8022 -> localhost:10022 (elevated SSH app)", restored.Single(m => m.Host).Route);
        Assert.AreEqual("localhost:5443 -> relay/web:443", restored.Single(m => !m.Host).Route);
        Directory.CreateDirectory(path + ".pending");
        UpdateMigrations.Run(stateDirectory.FullName, RecordEvent);
        CollectionAssert.AreEqual(restored, mappings.Read());
    }

    [TestMethod]
    public void BusyMigrationDefersOnlyOptionalDesktopCleanup()
    {
        var root = stateDirectory.FullName;
        var browser = stateDirectory.CreateSubdirectory(Path.Combine("viewer", "EBWebView"));
        using (StateFile.OpenOrCreate(Path.Combine(root, "migrations.lock"), FileShare.None))
        {
            UpdateMigrations.Run(root, RecordEvent, MigrationTarget.ManagedDesktop);
            Assert.Contains("deferred", events.Single());
            Assert.IsTrue(Directory.Exists(browser.FullName));
            Assert.ThrowsExactly<IOException>(() => UpdateMigrations.Run(root, RecordEvent, MigrationTarget.ManagedService));
        }
        UpdateMigrations.Run(root, RecordEvent, MigrationTarget.ManagedDesktop);
        Assert.IsFalse(Directory.Exists(Path.Combine(root, "viewer")), "The next desktop start should finish cleanup.");
    }

    [TestMethod]
    public void ViewerUpgradeOnlyRemovesTheRetiredDesktopBrowserData()
    {
        var root = stateDirectory.FullName;
        var viewer = stateDirectory.CreateSubdirectory("viewer");
        var browser = viewer.CreateSubdirectory("EBWebView");
        var cookie = Path.Combine(browser.CreateSubdirectory("Default").FullName, "Cookies");
        File.WriteAllText(cookie, "old synthetic session");
        var unrelated = Path.Combine(viewer.FullName, "other.txt");
        File.WriteAllText(unrelated, "keep");
        UpdateMigrations.Run(root, RecordEvent, MigrationTarget.ManagedService);
        Assert.IsTrue(File.Exists(cookie));
        var serviceData = Path.Combine(root, "mappings.json");
        File.WriteAllText(serviceData, "not desktop state");
        UpdateMigrations.Run(root, RecordEvent, MigrationTarget.ManagedDesktop);
        Assert.IsFalse(Directory.Exists(browser.FullName));
        Assert.AreEqual("keep", File.ReadAllText(unrelated));
        Assert.AreEqual("not desktop state", File.ReadAllText(serviceData));
        UpdateMigrations.Run(root, RecordEvent, MigrationTarget.ManagedDesktop);
        Assert.IsEmpty(events);
    }

    [TestMethod]
    public void FailedMigrationKeepsTheReleasedFileForRetry()
    {
        var path = Path.Combine(stateDirectory.FullName, "mappings.json");
        const string released = """{"version":1,"mappings":[{"kind":"host","tunnel":"relay/lab/web","tunnelPort":80,"localPort":3000}]}""";
        StateFile.WriteAtomically(path, System.Text.Encoding.UTF8.GetBytes(released));
        Directory.CreateDirectory(path + ".pending");
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => UpdateMigrations.Run(stateDirectory.FullName, RecordEvent));
        Assert.AreEqual(released, File.ReadAllText(path));
        Directory.Delete(path + ".pending");
        UpdateMigrations.Run(stateDirectory.FullName, RecordEvent);
        Assert.AreEqual("host:lab/web:80", mappings.Read().Single().Name);
    }

    [TestMethod]
    public async Task UpgradeWithOnlyRetiredMappingsStartsWithoutRestoringOrLoggingThem()
    {
        var path = Path.Combine(stateDirectory.FullName, "mappings.json");
        StateFile.WriteAtomically(path, """
            {"version":1,"mappings":[
                {"kind":"connect","tunnel":"blue-tunnel.use2","tunnelPort":80,"localPort":5000},
                {"kind":"host-elevated-app","tunnel":"ssh/old/app","tunnelPort":22,"localPort":2222,
                 "approvalId":"b22e23ba-dba0-430f-ac1e-683b95301276","portProtocol":"auto"}
            ]}
            """u8.ToArray());
        UpdateMigrations.Run(stateDirectory.FullName, RecordEvent);
        await using (var service = CreateService(backend))
        {
            var status = LocalStatus.Parse(await service.ExecuteAsync(new(LocalStatus.Command), CancellationToken.None));
            Assert.IsEmpty(status.Mappings);
        }
        Assert.IsFalse(File.Exists(path));
        Assert.IsEmpty(events);
    }

    [TestMethod]
    public async Task ClientMappingsSavedPerListenPortRestoreOncePerTunnelPort()
    {
        StateFile.WriteAtomically(Path.Combine(stateDirectory.FullName, "mappings.json"), """
            {"version":1,"mappings":[{"kind":"connect","tunnel":"relay/lab/blue-tunnel","tunnelPort":8080,"localPort":5000},
            {"kind":"connect","tunnel":"relay/lab/blue-tunnel","tunnelPort":8080,"localPort":5001}]}
            """u8.ToArray());
        UpdateMigrations.Run(stateDirectory.FullName, RecordEvent);
        Assert.HasCount(1, mappings.Read());
        await using var service = CreateService(backend);
        var status = await service.ExecuteAsync(new("status"), CancellationToken.None);
        Assert.Contains("localhost:5000 -> lab/blue-tunnel:8080", status);
        Assert.DoesNotContain("5001", status);
        Assert.Contains("Skipped a saved client mapping that repeats a tunnel port.", string.Join('\n', events));
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("""{"version":3,"mappings":[]}""")]
    [DataRow("""{"version":2,"mappings":[null]}""")]
    [DataRow("""{"version":2,"mappings":[{"kind":"host-ip","tunnel":"lab/web","tunnelPort":80,"localPort":80}]}""")]
    [DataRow("""{"version":2,"mappings":[{"kind":"host-ip","tunnel":"lab/web","tunnelPort":80,"localPort":80,"targetIp":"router.invalid"}]}""")]
    [DataRow("""{"version":2,"mappings":[{"kind":"host-ssh","tunnel":"lab/web","tunnelPort":80,"localPort":80,"targetIp":"127.0.0.2"}]}""")]
    [DataRow("""{"version":2,"mappings":[{"kind":"host","tunnel":"relay/lab/web","tunnelPort":80,"localPort":80}]}""")]
    [DataRow("""{"version":2,"mappings":[{"kind":"connect","tunnel":"lab/web","tunnelPort":443,"localPort":443},{"kind":"connect","tunnel":"lab/web","tunnelPort":443,"localPort":5443}]}""")]
    [DataRow("""{"version":1,"mappings":[null]}""")]
    [DataRow("""{"version":1,"mappings":[{"kind":"host","tunnel":"ssh//web","tunnelPort":80,"localPort":3000}]}""")]
    [DataRow("""{"version":1,"mappings":[{"kind":"connect","tunnel":"web.","tunnelPort":80,"localPort":5000}]}""")]
    [DataRow("""{"version":1,"mappings":[{"kind":"host","tunnel":"old.use2","tunnelPort":80,"localPort":80},{"kind":"connect","tunnel":"relay/bad.alias/web","tunnelPort":80,"localPort":5000}]}""")]
    [DataRow("""{"version":1,"mappings":[{"kind":"typo","tunnel":"relay/lab/blue-tunnel","tunnelPort":8080,"localPort":3000}]}""")]
    [DataRow("""{"version":1,"mappings":[{"kind":"host","tunnel":"relay/lab/blue-tunnel","tunnelPort":8080,"localPort":0}]}""")]
    [DataRow("""{"version":1,"mappings":[{"kind":"host","tunnel":"relay/lab/blue-tunnel","tunnelPort":22,"localPort":9422,"portProtocol":"ssh"}]}""")]
    [DataRow("""{"version":1,"mappings":[{"kind":"connect","tunnel":"relay/lab/blue-tunnel","tunnelPort":443,"localPort":8443,"portProtocol":"https"}]}""")]
    [DataRow("""{"version":1,"mappings":[{"kind":"host","tunnel":"relay/lab/blue-tunnel","tunnelPort":8080,"localPort":3000},{"kind":"host","tunnel":"relay/lab/blue-tunnel","tunnelPort":8080,"localPort":3001}]}""")]
    [DataRow("""{"version":1,"mappings":[{"kind":"host","tunnel":"relay/lab/web","tunnelPort":8080,"localPort":3000},{"kind":"host","tunnel":"lab/web","tunnelPort":8080,"localPort":3001}]}""")]
    public void InvalidSavedMappingsNeverStartAPartialService(string json)
    {
        var path = Path.Combine(stateDirectory.FullName, "mappings.json");
        StateFile.WriteAtomically(path, System.Text.Encoding.UTF8.GetBytes(json));
        var error = Assert.ThrowsExactly<InvalidDataException>(() =>
        {
            UpdateMigrations.Run(stateDirectory.FullName, RecordEvent);
            mappings.Read();
        });
        Assert.Contains("mappings.json", error.Message);
        Assert.AreEqual(json, File.ReadAllText(path));
    }

    [TestMethod]
    public async Task DuplicateMappingsAndAccountChangesAreRejectedUntilStopped()
    {
        await using var service = CreateService(backend);
        var ct = CancellationToken.None;
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ExecuteAsync(Login("test") with { SignIn = null }, ct));
        Assert.Contains("credential", (await Assert.ThrowsExactlyAsync<ArgumentException>(() => SignInAsync(service, "two words", ct))).Message);
        await SignInAsync(service, "token");
        await service.ExecuteAsync(Host, ct);
        Assert.Contains("already exists", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ExecuteAsync(Host, ct))).Message);
        // Different relay ports can share a local target.
        Assert.StartsWith("host:lab/blue-tunnel:8081 ", await service.ExecuteAsync(Host with { TunnelPort = 8081 }, ct));
        Assert.StartsWith("host:lab/red-tunnel:8080 ", await service.ExecuteAsync(Host with { Tunnel = "lab/red-tunnel" }, ct));
        Assert.Contains("mappings", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => SignInAsync(service, "other", ct))).Message);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ExecuteAsync(new("unhost"), ct));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ExecuteAsync(new("unhost", "missing"), ct));
        await service.ExecuteAsync(new("unhost", "host:relay/lab/blue-tunnel:8080"), ct);
        await service.ExecuteAsync(new("unhost", "host:relay/lab/blue-tunnel:8081"), ct);
        await service.ExecuteAsync(new("unhost", "host:relay/lab/red-tunnel:8080"), ct);
        Assert.Contains("Deleted lab/blue-tunnel", await service.ExecuteAsync(new("delete", "relay/lab/blue-tunnel"), ct));
        await AssertTunnelAbsentAsync(service, ct);
    }

    [TestMethod]
    public async Task ListAlignsQualifiedRelayNamesWithConnectionsUtcExpiryAndSortedPorts()
    {
        await using var service = await SignedInServiceAsync("fixture");
        var result = await Cli.CaptureAsync(["list"], service.ExecuteAsync);
        Assert.AreEqual(0, result.Code, result.Error);
        Assert.AreEqual(string.Join(Environment.NewLine,
            "TUNNEL     HOSTS  CLIENTS  EXPIRES            PORTS",
            "lab/build  0      0        2026-12-25T13:02Z  -",
            "lab/web    1      2        -                  443,8080", ""), result.Output);
    }

    [TestMethod]
    public Task ListUsesOnlyTheSelectedRelayButTheTrayKeepsAllReachableResults() => WithRelayServiceAsync(async (relay, registered, service) =>
    {
        Task<(int Code, string Output, string Error)> List() => Cli.CaptureAsync(["list"], service.ExecuteAsync);
        Assert.Contains("server add", (await List()).Error);
        registered.Add("lab", relay.Origin.AbsoluteUri);
        var anonymous = await List();
        Assert.AreEqual(1, anonymous.Code);
        Assert.Contains("login --server lab", anonymous.Error);
        Assert.IsEmpty(anonymous.Output);
        await registered.Get("lab").Login.ReplaceAsync(new("fixture"), relay.Token);
        var empty = await List();
        Assert.AreEqual(0, empty.Code);
        Assert.Contains("No tunnels found", empty.Output);
        var created = await Cli.CaptureAsync(["create", "web", "--server", "lab"], service.ExecuteAsync);
        Assert.AreEqual(0, created.Code, created.Error);
        registered.Add("other", relay.Origin.AbsoluteUri);
        Assert.Contains("lab/web", (await List()).Output);
        var partial = await TunnelListing.ReadAsync(registered.All, relay.Token);
        Assert.AreEqual(new KeyValuePair<string, string>("lab", "test-user"), partial.Accounts.Single());
        Assert.Contains("login --server other", partial.Error!);
        Assert.AreEqual("lab/web", partial.Tunnels.Single().Tunnel);
        await service.ExecuteAsync(new("server-default", Server: "other"), relay.Token);
        var local = LocalStatus.Parse(await service.ExecuteAsync(new(LocalStatus.Command), relay.Token));
        var address = relay.Origin.AbsoluteUri;
        Assert.IsTrue(local.SignedIn);
        Assert.IsTrue(local.HasRelays);
        var signedIn = local.Servers.Single(s => s.Name == "lab");
        Assert.AreNotEqual(Guid.Empty, signedIn.SignInId);
        CollectionAssert.AreEqual(new LocalServerStatus[] { new("other", false, address), new("lab", true, address) { SignInId = signedIn.SignInId } }, local.Servers);
        var stale = new Request("server-remove", Server: "lab") { RelayOrigin = "https://previous.invalid/" };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ExecuteAsync(stale, relay.Token));
        Assert.IsTrue(registered.Get("lab").Login.SignedIn);
        Assert.Contains("login --server other", (await List()).Error);
        var result = await Cli.CaptureAsync(["list", "--server", "lab"], service.ExecuteAsync);
        Assert.AreEqual(0, result.Code);
        Assert.Contains("lab/web", result.Output);
        Assert.IsEmpty(result.Error);
        Assert.Contains("signed in", await service.ExecuteAsync(new("status"), relay.Token));
        await service.ExecuteAsync(stale with { RelayOrigin = address }, relay.Token);
        Assert.AreEqual("other", registered.All.Single().Server.Name);
    });

    [TestMethod]
    public async Task SwitchingDefaultsPersistsWithoutRelabelingOrMovingExistingMappings()
    {
        backend.Add("second", "https://second.invalid");
        await backend.Get("second").Login.ReplaceAsync(new("second-grant"), CancellationToken.None);
        await using (var service = await SignedInServiceAsync("first-grant"))
        {
            Task<(int Code, string Output, string Error)> Run(params string[] args) => Cli.CaptureAsync(args, service.ExecuteAsync);
            Assert.AreEqual("lab", (await Run("server", "default")).Output.Trim());
            Assert.Contains("host:lab/web", (await Run("host", "web:8080:3000")).Output);
            Assert.Contains("unhost", (await Run("server", "remove")).Error);
            Assert.Contains("second", (await Run("server", "default", "second")).Output);
            Assert.Contains("already exists", (await Run("host", "lab/web:8080")).Error);
            Assert.Contains("host:second/web", (await Run("host", "web:8080:4000")).Output);
            Assert.Contains("host:second/web", (await Run("unhost", "host:web:8080")).Output);
            Assert.AreEqual("lab/web", mappings.Read().Single().Tunnel.ToString());
            Assert.AreEqual(1, (await Run("server", "default", "unknown")).Code);
        }
        await using var reloaded = new TestBackend(Registry, http);
        await using var restarted = CreateService(reloaded);
        var current = await Cli.CaptureAsync(["server", "default"], restarted.ExecuteAsync);
        Assert.AreEqual("second", current.Output.Trim());
        var status = await restarted.ExecuteAsync(new("status"), CancellationToken.None);
        Assert.Contains("host:lab/web:8080", status);
        Assert.AreEqual("first-grant", SavedAccount);
        Assert.AreEqual(0, (await Cli.CaptureAsync(["server", "remove"], restarted.ExecuteAsync)).Code);
        Assert.AreEqual("lab", reloaded.Get(null).Server.Name);
    }

    [TestMethod]
    public async Task ExistingRegistrationOrderDeterminesTheDefaultAndFailedSwitchesLeaveItAlone()
    {
        var path = Path.Combine(stateDirectory.FullName, "relays.json");
        StateFile.WriteAtomically(path, """
            {"version":1,"servers":[
                {"name":"west","origin":"https://west.invalid/","registration":"0f6261d7-023c-4083-b215-159c3512adef"},
                {"name":"east","origin":"https://east.invalid/","registration":"b2f68d24-2fd4-43e6-a7de-45e765b084ee"}
            ]}
            """u8.ToArray());
        await using var servers = new TestBackend(stateDirectory.FullName, http);
        Assert.AreEqual("west", servers.Get(null).Server.Name);
        Directory.CreateDirectory(path + ".pending");
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => servers.SetDefault("east"));
        Assert.AreEqual("west", servers.Get(null).Server.Name);
        Assert.AreEqual("west", ReleasedContract.ReadStateV1(path).GetProperty("servers")[0].GetProperty("name").GetString());
    }

    [TestMethod]
    public async Task ValidPortBoundariesArePreservedWithoutNarrowingOrWrapping()
    {
        await using var service = await SignedInServiceAsync("t");
        Assert.Contains(":1 -> localhost:65535", await service.ExecuteAsync(new("host", "relay/lab/blue-tunnel", 1, 65535), CancellationToken.None));
        Assert.Contains("localhost:1 -> lab/blue-tunnel:65535", await service.ExecuteAsync(new("connect", "relay/lab/blue-tunnel", 65535, 1), CancellationToken.None));
    }

    [TestMethod]
    [DataRow(null, 8080, 5000)]
    [DataRow("blue-tunnel", 8080, 5000)]
    [DataRow("blue-tunnel.invalid!", 8080, 5000)]
    [DataRow("relay/lab/blue-tunnel", 8080, 5000)]
    [DataRow("lab/blue-tunnel", 65536, 5000)]
    [DataRow("lab/blue-tunnel", 8080, 0)]
    public void InvalidPortOrTunnelIdentifierCannotReachTheRelay(string? id, int tunnelPort, int listenPort)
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
    public async Task TrafficOptInDoesNotIncreaseOrdinaryControlReplyLimits()
    {
        using var pipe = new TestPipe(10);
        var server = ControlServer.RunAsync(pipe.Name, (_, _) => Task.FromResult(new string('x', 32 * 1024)),
            TextWriter.Null, _ => { }, pipe.Token);
        try
        {
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                pipe.SendAsync(new Request("list") { IncludeTraffic = true }));
            Assert.Contains("size limit", error.Message);
        }
        finally { await pipe.StopAsync(server); }
    }

    [TestMethod]
    public async Task ShutdownClosesActiveSessionsButPreservesTheSignIn()
    {
        await using var service = await SignedInServiceAsync("user-token");
        var ct = CancellationToken.None;
        Assert.AreEqual("user-token", SavedAccount);
        var missing = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ExecuteAsync(new("delete", "relay/lab/missing-tunnel"), ct));
        Assert.Contains("not found", missing.Message);
        await service.ExecuteAsync(Host, ct);
        var stopped = await Cli.CaptureAsync(["stop"], service.ExecuteAsync);
        Assert.AreEqual(0, stopped.Code);
        Assert.Contains("stopping", stopped.Output);
        Assert.IsTrue(backend.Sessions.Single().Disposed);
        Assert.AreEqual(backend.Sessions.Single().Map, mappings.Read().Single());
        Assert.AreEqual("user-token", SavedAccount);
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
            await pipe.SendAsync(Login("test-only-token"));
            await pipe.SendAsync(Host);
            foreach (var pid in new int?[] { null, -1 })
                Assert.Contains("instance has changed", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                    () => pipe.SendAsync(new("shutdown-for-update", ServicePid: pid)))).Message);
            Assert.IsFalse(backend.Sessions.Single().Disposed);
            Assert.Contains("host:lab/blue-tunnel", await pipe.SendAsync(new("status")));
            var target = await pipe.SendAsync(new("service-pid"));
            Assert.AreEqual(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), target);
            await DevTunnelSvc.Updates.UpdateHandoff.StopAsync(Environment.ProcessId, pipe.SendAsync, pipe.Token);
            await server.WaitAsync(pipe.Token);
            Assert.IsTrue(backend.Sessions.Single().Disposed);
            Assert.AreEqual("test-only-token", SavedAccount);
        }
        finally { await pipe.StopAsync(server); }
    }

    [TestMethod]
    [DataRow("host")]
    [DataRow("shutdown")]
    [DataRow("shutdown-for-update")]
    public async Task LosingTheReplyDoesNotChangeTheLifetimeChosenByTheCommand(string command)
    {
        using var pipe = new TestPipe(10);
        await using var service = await SignedInServiceAsync("test-account");
        var hosting = command == "host";
        if (!hosting) await service.ExecuteAsync(Host, pipe.Token);
        var completed = NextEvent($"Command {command} completed.");
        var callerGone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = ControlServer.RunAsync(pipe.Name, async (request, ct) =>
        {
            var result = await service.ExecuteAsync(request, ct);
            await callerGone.Task.WaitAsync(ct);
            return result;
        }, TextWriter.Null, events.Enqueue, pipe.Token);
        try
        {
            using (var client = new ControlPipe(pipe.Name).Open())
            {
                await client.ConnectAsync(pipe.Token);
                var request = hosting ? Host : new Request(command, ServicePid: Environment.ProcessId);
                await Control.WriteAsync(client, request, ControlJson.Default.Request, pipe.Token);
                await completed.WaitAsync(pipe.Token);
            }
            callerGone.SetResult();
            if (hosting) await AssertHostRunningAsync(pipe);
            else
            {
                await server.WaitAsync(pipe.Token);
                Assert.IsFalse(pipe.Token.IsCancellationRequested);
                Assert.IsTrue(backend.Sessions.Single().Disposed);
            }
            AssertHostAndGrantSaved("test-account");
        }
        finally { callerGone.TrySetResult(); await pipe.StopAsync(server); }
    }

    [TestMethod]
    public async Task TimedOutForwardReportsFailureAndLeavesTheExistingHostRunning()
    {
        await using var service = await SignedInServiceAsync("test-token", Host);
        backend.Open = (_, _) => throw new OperationCanceledException("private timeout details");
        using var pipe = new TestPipe(10);
        var server = pipe.ServeAsync(service, TextWriter.Null, events.Enqueue);
        try
        {
            var result = await Cli.CaptureAsync(ConnectCommand, pipe.SendAsync);
            Assert.AreEqual(1, result.Code);
            Assert.IsEmpty(result.Output);
            Assert.AreEqual("Tunnel operation timed out.", result.Error.Trim());
            await AssertHostRunningAsync(pipe);
            AssertHostAndGrantSaved("test-token");
        }
        finally { await pipe.StopAsync(server); }
    }

    private async Task AssertHostRunningAsync(TestPipe pipe)
    {
        Assert.Contains("host:lab/blue-tunnel:8080", await pipe.SendAsync(new("status")));
        Assert.IsFalse(backend.Sessions.Single().Disposed);
    }

    private void AssertHostAndGrantSaved(string account)
    {
        Assert.AreEqual(Host.OpenMapping(), mappings.Read().Single());
        Assert.AreEqual(account, SavedAccount);
    }

    [TestMethod]
    public async Task MalformedClientCannotStopOrPoisonTheNextControlConnection()
    {
        await using var service = CreateService(backend);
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
        await using var service = CreateService(backend);
        var ct = CancellationToken.None;
        await SignInAsync(service, "synthetic-secret", ct);
        var connect = new Request("connect", "relay/lab/blue-tunnel", 8080, 5000);
        await service.ExecuteAsync(connect, ct);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ExecuteAsync(connect, ct));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ExecuteAsync(new("untrusted\ncommand"), ct));
        await service.ExecuteAsync(new("status"), ct);
        await service.ExecuteAsync(new("service-pid"), ct);
        await service.ExecuteAsync(new("disconnect", "connect:relay/lab/blue-tunnel:5000"), ct);
        await service.ExecuteAsync(new("logout"), ct);
        var history = string.Join('\n', events);
        foreach (var op in new[] { "relay-login", "connect", "disconnect", "logout" }) Assert.Contains($"Command {op} completed.", history);
        Assert.Contains("Control connect failed: InvalidOperationException", history);
        Assert.Contains("Control request failed: ArgumentException", history);
        foreach (var privateText in new[] { "synthetic-secret", "blue-tunnel", "5000", "8080", "untrusted", "signed in", "status", "service-pid" })
            Assert.DoesNotContain(privateText, history);
    }

    private sealed class TestBackend(string directory, HttpClient http)
        : RelayServers(directory, Cli.Credentials, http, http, TimeProvider.System, message => Assert.Fail(message))
    {
        public List<TestSession> Sessions { get; } = [];
        public bool Fail { get; set; }
        public OpenTunnel? Open { get; set; }
        internal override OpenTunnel Resolve(TunnelKey tunnel) => Open ?? OpenSessionAsync;

        private Task<ILiveTunnel> OpenSessionAsync(Mapping map, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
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
