using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Relay;
using DevTunnelSvc.RelayClient;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace DevTunnelSvc.Tests;

public sealed partial class RelayTests
{
    [TestMethod]
    public async Task RestartRetainsOnlyOfflineMetadataUntilOriginalDeadline()
    {
        await using var relay = await LoopbackRelay.StartAsync(allowedUsers: "42,73");
        var first = await relay.MachineAsync();
        await first.CreateAsync("web", relay.Token);
        await (await relay.MachineAsync("other")).CreateAsync("web", relay.Token);
        var deadline = relay.Clock.GetUtcNow().AddDays(14);
        relay.Clock.AdjustTime(deadline.AddDays(-1));
        await relay.RestartAsync();
        var row = (await first.ListAsync(relay.Token)).Single();
        Assert.AreEqual(deadline.UtcDateTime, row.Expiration);
        Assert.AreEqual(0UL, row.HostConnections);
        Assert.IsEmpty(row.TunnelPorts);
        relay.Registry.Delete(73, "web");
        await relay.RestartAsync();
        Assert.IsEmpty(relay.Registry.List(73));
        Assert.AreEqual("web", relay.Registry.List(42).Single().Name);
        relay.Clock.AdjustTime(deadline);
        Assert.IsEmpty(relay.Registry.List(42));
        relay.Clock.Advance(TimeSpan.FromSeconds(1));
        await relay.UntilAsync(() => !Directory.EnumerateFiles(relay.TunnelDirectory, "*.json").Any());
        await relay.RestartAsync();
        Assert.IsEmpty(relay.Registry.List(42));
        Assert.IsEmpty(Directory.GetFiles(relay.TunnelDirectory, "*.json"));
    }

    [TestMethod]
    public async Task OverlappingRelayWarmsUpButWaitsForFinalCountsAndDeletesBeforeServing()
    {
        await using var running = await LoopbackRelay.StartAsync();
        var host = PublishPort(running, "live", 80);
        running.Registry.Allocate(42, "old", ensure: false);
        await using var replacement = await LoopbackRelay.StartAsync(tunnelDirectory: running.TunnelDirectory);
        using var health = await replacement.Http.GetAsync("/healthz", replacement.Token);
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        using var waiting = await replacement.Http.GetAsync("/", replacement.Token);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, waiting.StatusCode);

        var stream = running.Registry.Begin(42, "live", 80);
        stream.CountToHost(123);
        running.Registry.End(stream);
        running.Registry.Release(host);
        running.Registry.Delete(42, "old");
        await running.StopAsync();
        replacement.Clock.Advance(TimeSpan.FromSeconds(1));
        await replacement.UntilAsync(() => replacement.Registry.Ready);
        Assert.IsTrue(replacement.Registry.List(42) is [{ Name: "live", Bytes: 123 }]);
        var restored = (await (await replacement.MachineAsync()).ListAsync(replacement.Token)).Single();
        Assert.AreEqual(0UL, restored.HostConnections);
        Assert.IsEmpty(restored.TunnelPorts);
    }

    [TestMethod]
    public async Task ASecondRelayCannotTakeOverOrServeAnEmptyCatalogIfTheOwnerNeverStops()
    {
        await using var owner = await LoopbackRelay.StartAsync();
        owner.Registry.Allocate(42, "keep", ensure: false);
        var clock = new FakeTimeProvider();
        using var blocked = new TunnelStore(owner.TunnelDirectory, NullLogger.Instance);
        using var meter = new Meter(nameof(ASecondRelayCannotTakeOverOrServeAnEmptyCatalogIfTheOwnerNeverStops));
        var registry = new TunnelRegistry(clock, meter, blocked);
        using var worker = new TunnelCheckpoints(registry, clock);
        await worker.StartAsync(owner.Token);
        clock.Advance(TimeSpan.FromMinutes(2));
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("Another relay", error.Message);
        Assert.IsFalse(registry.Ready);
        var denied = Assert.ThrowsExactly<InvalidOperationException>(() => blocked.TryDelete(42, "keep"));
        Assert.Contains("own", denied.Message);
        await owner.RestartAsync();
        Assert.AreEqual("keep", owner.Registry.List(42).Single().Name);
    }

    [TestMethod]
    public async Task HostReturningAtIdleDeadlineCannotRenewExpiredTrafficBeforeTheNextSweep()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        var host = PublishPort(relay, "expired", 22);
        var pair = relay.Registry.Begin(42, "expired", 22);
        pair.CountToClient(99);
        relay.Registry.End(pair);
        relay.Registry.Release(host);
        relay.Clock.AdjustTime(relay.Clock.GetUtcNow().AddDays(14));
        using var returning = new RelaySession(42, relay.Clock.GetUtcNow().AddMinutes(15));
        Assert.AreEqual(404, Assert.ThrowsExactly<RelayError>(() => relay.Registry.Claim(returning, "expired")).Status);
        var fresh = relay.Registry.Allocate(42, "expired", ensure: true);
        Assert.AreEqual(0L, fresh.Bytes);
        Assert.IsEmpty(fresh.PortTraffic!);
    }

    private static HostLease PublishPort(LoopbackRelay relay, string name, int port)
    {
        var access = relay.Sessions.Issue(42, null)!;
        var session = relay.Sessions.Find(access.Token)!;
        relay.Registry.Allocate(session.User, name, ensure: false);
        var host = relay.Registry.Claim(session, name);
        relay.Registry.Publish(session, host.Id, port);
        return host;
    }

    [TestMethod]
    public async Task FinalBytesAfterReleaseAreSavedWithoutExtendingTheIdleDeadline()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        var host = PublishPort(relay, "drain", 80);
        var registry = relay.Registry;
        var pair = registry.Begin(42, "drain", 80);
        registry.Release(host);
        var deadline = relay.Clock.GetUtcNow().AddDays(14);
        registry.Checkpoint(includeTraffic: false);
        // An in-flight send can finish after the control socket has closed.
        pair.CountToClient(101);
        registry.End(pair);
        relay.Clock.Advance(TimeSpan.FromSeconds(10));
        await relay.RestartAsync();
        var row = relay.Registry.List(42).Single();
        Assert.AreEqual(deadline, row.ExpiresAt);
        Assert.IsTrue(row.PortTraffic is [{ Port: 80, Bytes: 101 }]);
        using var session = new RelaySession(42, deadline);
        var empty = relay.Registry.Claim(session, row.Name);
        Assert.IsEmpty(relay.Registry.List(42).Single().PortTraffic!);
        relay.Registry.Release(empty);
        Assert.IsTrue(relay.Registry.List(42).Single().PortTraffic is [{ Port: 80, Bytes: 101 }]);
    }

    [TestMethod]
    public async Task ActiveTrafficIsCheckpointedAfterOneMinuteAndFlushedWhenTheRelayStops()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        using var host = PublishPort(relay, "active", 443);
        var registry = relay.Registry;
        registry.Publish(host.Session, host.Id, 22);
        var path = Directory.GetFiles(relay.TunnelDirectory, "*.json").Single();
        JsonElement ReadSnapshot()
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var saved = JsonDocument.Parse(file);
            return saved.RootElement.Clone();
        }

        async Task ObserveNextBatchAsync(Func<JsonElement, bool> saved)
        {
            relay.Clock.Advance(TimeSpan.FromSeconds(1));
            await relay.UntilAsync(() => saved(ReadSnapshot()));
        }

        await ObserveNextBatchAsync(row => row.GetProperty("lastPorts").GetArrayLength() == 2);
        var pair = registry.Begin(42, "active", 443);
        pair.CountToHost(17);
        relay.Clock.Advance(TimeSpan.FromSeconds(58));
        Assert.IsFalse(ReadSnapshot().GetProperty("portBytes").TryGetProperty("443", out _));
        await ObserveNextBatchAsync(row => row.GetProperty("portBytes").TryGetProperty("443", out var bytes) && bytes.GetInt64() == 17);
        relay.Clock.Advance(TimeSpan.FromMinutes(1));
        var activeDeadline = relay.Clock.GetUtcNow().AddDays(14);
        await relay.UntilAsync(() => ReadSnapshot().GetProperty("expiresAt").GetDateTimeOffset() == activeDeadline);
        pair.CountToClient(53);
        registry.End(pair);
        await relay.RestartAsync();
        var offline = relay.Registry.List(42).Single();
        Assert.IsFalse(offline.Hosted);
        Assert.AreEqual(0, offline.Connections);
        Assert.AreEqual(70L, offline.Bytes);
        Assert.IsTrue(offline.PortTraffic is [{ Port: 22, Bytes: 0 }, { Port: 443, Bytes: 70 }]);
        Assert.AreEqual(relay.Clock.GetUtcNow().AddDays(14), offline.ExpiresAt);
        Assert.IsEmpty(relay.Registry.List(73));
        relay.Registry.Delete(42, "active");
        Assert.AreEqual(0L, relay.Registry.Allocate(42, "active", ensure: false).Bytes);
    }

    private static async Task WithRelaySiteAsync(Func<LoopbackRelay, RelayTunnelProvider, TcpListener, Task> exercise)
    {
        await using var relay = await LoopbackRelay.StartAsync();
        using var site = new TcpListener(IPAddress.Loopback, 0);
        site.Start();
        await exercise(relay, await relay.MachineAsync(), site);
    }

    private sealed class PausedStore : ITunnelStore
    {
        internal TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool TryAcquire() => true;
        public IEnumerable<SavedTunnel> Read() => [];
        public bool TryDelete(long user, string name) => false;
        public void Dispose() => Resume.TrySetResult();

        public bool TrySave(SavedTunnel saved)
        {
            if (saved.Name != "slow") return true;
            Writing.TrySetResult();
            return Resume.Task.Wait(TimeSpan.FromSeconds(15));
        }
    }

    [TestMethod]
    public async Task PendingCreationDoesNotBlockOtherTunnelsOrPublishAnUncommittedName()
    {
        using var store = new PausedStore();
        using var meter = new Meter(nameof(PendingCreationDoesNotBlockOtherTunnelsOrPublishAnUncommittedName));
        var registry = new TunnelRegistry(new FakeTimeProvider(), meter, store);
        using var session = new RelaySession(42, DateTimeOffset.MaxValue);
        registry.Allocate(42, "live", ensure: true);
        var pending = Task.Run(() => registry.Allocate(73, "slow", ensure: false));
        try
        {
            await store.Writing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(() =>
            {
                Assert.IsEmpty(registry.List(73));
                registry.Allocate(42, "live", ensure: true);
                var host = registry.Claim(session, "live");
                registry.Publish(session, host.Id, 80);
                registry.End(registry.Begin(42, "live", 80));
                registry.Release(host);
            }).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            store.Resume.TrySetResult();
            await pending;
        }
        var failure = Assert.ThrowsExactly<RelayError>(() => registry.Delete(73, "slow"));
        Assert.AreEqual(503, failure.Status);
        Assert.Contains("storage", failure.Message);
        Assert.AreEqual("slow", registry.List(73).Single().Name);
    }

    [TestMethod]
    public Task StorageOutageDefersHistoryWithoutDroppingLiveRoutesOrPreventingReconnection() =>
        WithRelaySiteAsync(async (relay, machine, site) =>
    {
        var peer = await relay.MachineAsync();
        var ct = relay.Token;
        await using var original = await machine.OpenAsync(Host(site), ct);
        var local = Client(relay);
        await using var client = await peer.OpenAsync(local, ct);
        var path = Directory.GetFiles(relay.TunnelDirectory, "*.tunnel.json").Single();
        var other = Path.Combine(relay.TunnelDirectory, "42.other.tunnel.json");
        File.Move(path, path + ".held");
        Directory.CreateDirectory(path);
        Directory.CreateDirectory(other);
        try
        {
            var rejected = await Assert.ThrowsExactlyAsync<RelayRequestException>(() => machine.CreateAsync("other", ct));
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
            await using (await machine.OpenAsync(Host(site, 443), ct))
                Assert.IsTrue(relay.Registry.List(42) is [{ Ports: [443, 8080] }]);
            Assert.IsTrue(relay.Registry.List(42) is [{ Ports: [8080] }]);
            Assert.IsFalse(original.ConnectionLost.IsCompleted);
            await VerifyAsync(site, local, ct);
            await WaitForConnectionsAsync(relay);
            await original.DisposeAsync();
            await client.ConnectionLost.WaitAsync(ct);
            relay.Clock.Advance(TimeSpan.FromSeconds(10));
            await using (await machine.OpenAsync(Host(site, 22), ct))
                Assert.IsTrue(relay.Registry.List(42) is [{ Ports: [22] }]);
            await relay.WaitForUnhostedAsync();
            relay.Registry.Checkpoint(includeTraffic: false);
            Assert.IsEmpty(Directory.GetFiles(relay.TunnelDirectory, "*.tmp"));
        }
        finally
        {
            Directory.Delete(other);
            Directory.Delete(path);
            File.Move(path + ".held", path);
        }
        var expiry = relay.Clock.GetUtcNow().AddDays(14);
        await relay.RestartAsync();
        var restored = relay.Registry.List(42).Single();
        Assert.AreEqual(expiry, restored.ExpiresAt);
        Assert.AreEqual(6L, restored.Bytes);
        Assert.IsTrue(restored.PortTraffic is [{ Port: 22 }]);
    });

    [TestMethod]
    public void TunnelHistoryMustBePrivateAndOutsideTheConfiguredWebRoot()
    {
        var root = Directory.CreateTempSubdirectory("dts-data-");
        try
        {
            var web = root.CreateSubdirectory("public").FullName;
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ContentRootPath = root.FullName,
                WebRootPath = web,
                EnvironmentName = "Testing"
            });
            string Open(string path) => RelayFiles.PrivateDirectory(path, builder.Environment);
            Assert.Contains("absolute", Assert.ThrowsExactly<InvalidOperationException>(() => Open(".")).Message);
            var exposed = Path.Combine(web, "catalog");
            Assert.Contains("outside", Assert.ThrowsExactly<InvalidOperationException>(() => Open(exposed)).Message);
            Assert.IsFalse(Directory.Exists(exposed));
            var data = Open(Path.Combine(root.FullName, "public-private"));
            using var store = new TunnelStore(data, NullLogger.Instance);
            Assert.IsTrue(store.TryAcquire());
            Assert.IsTrue(store.TrySave(new(1, 42, "web", DateTimeOffset.MaxValue, [], [])));
            var file = Directory.GetFiles(data, "*.json").Single();
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                Assert.AreEqual(owner | UnixFileMode.UserExecute, File.GetUnixFileMode(data));
                Assert.AreEqual(owner, File.GetUnixFileMode(file));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public void ColdRestoreReclaimsExpiredCapacityAndRejectsAnOverfullCatalog()
    {
        var directory = Directory.CreateTempSubdirectory("dts-capacity-");
        try
        {
            var clock = new FakeTimeProvider();
            using var meter = new Meter(nameof(ColdRestoreReclaimsExpiredCapacityAndRejectsAnOverfullCatalog));
            var name = new SavedTunnel(1, 42, "expired", clock.GetUtcNow(), [], []);
            var full = name with { ExpiresAt = name.ExpiresAt.AddDays(1), LastPorts = [.. Enumerable.Range(1, RelayApi.PortLimit)] };
            using (var store = new TunnelStore(directory.FullName, NullLogger.Instance))
            {
                Assert.IsTrue(store.TryAcquire());
                Assert.IsTrue(store.TrySave(name));
                for (int i = 63; i >= 0; --i)
                    Assert.IsTrue(store.TrySave(full with { Name = $"job-{i:D2}" }));
                var restored = new TunnelRegistry(clock, meter, store).List(42);
                Assert.HasCount(64, restored);
                Assert.AreEqual("job-00", restored[0].Name);
                Assert.HasCount(RelayApi.PortLimit, restored[0].PortTraffic!);
                Assert.HasCount(64, Directory.GetFiles(directory.FullName, "*.json"));
                Assert.IsTrue(store.TrySave(full with { Name = "overflow" }));
            }
            using var excessive = new TunnelStore(directory.FullName, NullLogger.Instance);
            var error = Assert.ThrowsExactly<InvalidDataException>(() => new TunnelRegistry(clock, meter, excessive));
            Assert.Contains("capacity", error.Message);
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    public void InvalidCatalogCannotReassignAnAccountOrInjectInvalidPorts()
    {
        var root = Directory.CreateTempSubdirectory("dts-catalog-");
        try
        {
            var path = Path.Combine(root.FullName, "42.web.tunnel.json");
            File.WriteAllText(path, "not json");
            using var broken = new TunnelStore(root.FullName, NullLogger.Instance);
            using var meter = new Meter(nameof(InvalidCatalogCannotReassignAnAccountOrInjectInvalidPorts));
            Assert.ThrowsExactly<InvalidDataException>(() => new TunnelRegistry(new FakeTimeProvider(), meter, broken));
            using var store = new TunnelStore(root.FullName, NullLogger.Instance);
            Assert.IsTrue(store.TryAcquire(), "Failed startup must release the catalog.");
            const string valid = """
                {"version":1,"user":42,"name":"web","expiresAt":"2035-01-01T00:00:00Z","lastPorts":[80],"portBytes":{"80":3200}}
                """;
            File.WriteAllText(path, valid);
            Assert.AreEqual(3200L, store.Read().Single().PortBytes[80]);
            foreach (var invalid in new[] { "null", valid.Replace("42", "73", StringComparison.Ordinal),
                valid.Replace("[80]", "[80,80]", StringComparison.Ordinal), valid.Replace("3200", "-1", StringComparison.Ordinal),
                valid.Replace("80", "65536", StringComparison.Ordinal), valid.Replace("version\":1", "version\":2", StringComparison.Ordinal) })
            {
                File.WriteAllText(path, invalid);
                Assert.ThrowsExactly<InvalidDataException>(() => store.Read().ToArray());
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public void LegacyRelayCatalogStillDecodesLivePortsWithoutPortStatistics()
    {
        const string previous = """{"name":"web","hosted":true,"ports":[22],"connections":1,"bytes":57,"expiresAt":null}""";
        var tunnel = JsonSerializer.Deserialize(previous, RelayJson.Default.RelayTunnel);
        Assert.IsTrue(tunnel is { Hosted: true, Ports: [22], Connections: 1, Bytes: 57 });
    }

    [TestMethod]
    public Task WithdrawnPortResumesItsOwnTrafficWithoutBecomingAnOfflineRoute() =>
        WithRelaySiteAsync(async (relay, machine, app) =>
    {
        var ct = relay.Token;
        await using (await machine.OpenAsync(Host(app), ct))
        {
            await using var extra = await machine.OpenAsync(Host(app, 80), ct);
            var local = Client(relay, 80);
            await using var client = await machine.OpenAsync(local, ct);
            await VerifyAsync(app, local, ct);
            await WaitForConnectionsAsync(relay);
            Assert.AreEqual(6L, relay.Registry.List(42).Single().Bytes);
            var live = (await machine.ListAsync(ct)).Single();
            Assert.AreEqual(6L, live.Bytes);
            Assert.AreEqual(6L, live.PortTraffic![80]);
            Assert.AreEqual(0L, live.PortTraffic[8080]);
        }
        await relay.WaitForUnhostedAsync();
        await relay.RestartAsync();
        await SignInBrowserAsync(relay);
        var offline = await CatalogRowAsync(relay);
        Assert.IsFalse(offline.GetProperty("hosted").GetBoolean());
        Assert.AreEqual(0, offline.GetProperty("ports").GetArrayLength());
        Assert.AreEqual(6L, offline.GetProperty("bytes").GetInt64());
        var last = offline.GetProperty("portTraffic").EnumerateArray().Single();
        Assert.AreEqual(8080, last.GetProperty("port").GetInt32());
        Assert.AreEqual(0L, last.GetProperty("bytes").GetInt64());
        var desktop = (await machine.ListAsync(ct)).Single();
        Assert.IsEmpty(desktop.TunnelPorts);
        Assert.AreEqual(6L, desktop.Bytes);
        Assert.AreEqual(0L, desktop.PortTraffic![8080]);
        Assert.IsFalse(desktop.PortTraffic.ContainsKey(80));
        Assert.ThrowsExactly<RelayError>(() => relay.Registry.Capture(42, "web", 8080));
        await using var resumed = await machine.OpenAsync(Host(app, 80), ct);
        var next = Client(relay, 80);
        await using var listener = await machine.OpenAsync(next, ct);
        await VerifyAsync(app, next, ct);
        await WaitForConnectionsAsync(relay);
        var published = (await CatalogRowAsync(relay)).GetProperty("portTraffic").EnumerateArray().Single();
        Assert.AreEqual(80, published.GetProperty("port").GetInt32());
        Assert.AreEqual(12L, published.GetProperty("bytes").GetInt64());
    });

    private static async Task<JsonElement> CatalogRowAsync(LoopbackRelay relay)
    {
        using var document = JsonDocument.Parse(await relay.Http.GetStringAsync("/?handler=Catalog", relay.Token));
        return document.RootElement.EnumerateArray().Single().Clone();
    }
}
