using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Relay;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Net.Http.Headers;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed partial class RelayTests
{
    private const string Tunnel = "lab/web";
    private static Mapping Host(TcpListener app, int port = 8080) =>
        Mapping.Create(true, Tunnel, port, ((IPEndPoint)app.LocalEndpoint).Port);
    private static Mapping Client(LoopbackRelay relay, int port = 8080) => Mapping.Create(false, Tunnel, port, relay.Ports.Reserve());

    private static ClientWebSocket AuthorizedSocket(string authorization)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", authorization);
        return socket;
    }

    private static async Task<TcpClient> CallAsync(Mapping listener, CancellationToken ct)
    {
        var caller = new TcpClient();
        try { await caller.ConnectAsync(IPAddress.Loopback, listener.LocalPort, ct); }
        catch { caller.Dispose(); throw; }
        return caller;
    }

    private static async Task VerifyAsync(TcpListener app, Mapping listener, CancellationToken ct)
    {
        using var caller = await CallAsync(listener, ct);
        using var target = await app.AcceptTcpClientAsync(ct);
        await RoundTripAsync(caller.GetStream(), target.GetStream(), ct);
    }

    internal static async Task RoundTripAsync(Stream caller, Stream app, CancellationToken ct)
    {
        byte[] buffer = new byte[3];
        await caller.WriteAsync("tcp"u8.ToArray(), ct);
        await app.ReadExactlyAsync(buffer, ct);
        CollectionAssert.AreEqual("tcp"u8.ToArray(), buffer);
        await app.WriteAsync("ack"u8.ToArray(), ct);
        await caller.ReadExactlyAsync(buffer, ct);
        CollectionAssert.AreEqual("ack"u8.ToArray(), buffer);
    }

    [TestMethod]
    public void ParallelFixturesCannotClaimAPortBetweenListenerRestarts()
    {
        using var ports = new TestPorts();
        using var other = new TestPorts();
        var port = ports.Reserve();
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        listener.Stop();
        Assert.ThrowsExactly<SocketException>(() => other.Reserve(port));
        listener.Start();
    }

    [TestMethod]
    public async Task FailedTargetClosesOnlyThatTcpConnectionAndReportsNoPrivateData()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        var error = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = await relay.MachineAsync(log: message => error.TrySetResult(message));
        var client = await relay.MachineAsync();
        var port = relay.Ports.Reserve();
        using var target = new TcpListener(IPAddress.Loopback, port);
        target.Server.Bind(target.LocalEndpoint);
        var ct = relay.Token;
        await using var active = await host.OpenAsync(Mapping.Create(true, Tunnel, 8080, port), ct);
        var local = Client(relay);
        await using var forward = await client.OpenAsync(local, ct);
        using var failed = await CallAsync(local, ct);
        var reason = await error.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Contains("SocketException", reason);
        Assert.DoesNotContain("fixture", reason);
        Assert.DoesNotContain(Tunnel, reason);
        Assert.IsFalse(active.ConnectionLost.IsCompleted);
        target.Stop();
        using var listening = new TcpListener(IPAddress.Loopback, port);
        listening.Start();
        await VerifyAsync(listening, local, ct);
    }

    [TestMethod]
    public async Task UnavailableTargetSocketFamilyDoesNotDisconnectOtherPorts()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        var owner = await relay.MachineAsync();
        var ct = relay.Token;
        using var app = new TcpListener(IPAddress.Loopback, 0);
        app.Start();
        var working = Client(relay);
        var unsupported = Client(relay, 80);
        var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new RelayTransport(owner.Server, owner.Login, relay.Transport, message => failure.TrySetResult(message));
        await using var host = await RelayHost.ConnectAsync(transport, [Host(app, working.TunnelPort)], ct);
        await host.AddRouteAsync(unsupported.TunnelPort, new UnavailableTarget(), ct);
        var client = await relay.MachineAsync();
        await using var live = await client.OpenAsync(working, ct);
        await using var broken = await client.OpenAsync(unsupported, ct);
        using var call = await CallAsync(unsupported, ct);
        Assert.Contains("SocketException", await failure.Task.WaitAsync(ct));
        Assert.IsFalse(host.Disconnected);
        await VerifyAsync(app, working, ct);
    }

    // Simulate a kernel without IPv6 support without changing the test machine's networking.
    private sealed class UnavailableTarget() : IPEndPoint(IPAddress.IPv6Loopback, 0)
    {
        public override AddressFamily AddressFamily => throw new SocketException((int)SocketError.AddressFamilyNotSupported);
    }

    [TestMethod]
    public async Task RejectedPublicationPreservesOtherPortsButAnUnknownOutcomeRetiresTheLease()
    {
        var map = Mapping.Create(true, Tunnel, 8080, 3000);
        await using var relay = await LoopbackRelay.StartAsync();
        var ct = relay.Token;
        var machine = await relay.MachineAsync();
        async Task OnlyOriginalAsync() => Assert.IsTrue((await machine.ListAsync(ct)).Single().TunnelPorts is [8080]);
        relay.MalformedLease = true;
        var invalid = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => machine.OpenAsync(map, ct));
        Assert.Contains("lease", invalid.Message);
        relay.MalformedLease = false;
        relay.PublicationError = 503;
        var unavailable = await Assert.ThrowsExactlyAsync<RelayRequestException>(() => machine.OpenAsync(map, ct));
        Assert.Contains("503", unavailable.Message);
        relay.PublicationError = null;
        await relay.WaitForUnhostedAsync();
        await using var host = await machine.OpenAsync(map, ct);
        var second = map with { TunnelPort = 9090 };
        var duplicate = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => machine.OpenAsync(map, ct));
        Assert.Contains("already hosted", duplicate.Message);
        relay.PublicationError = 429;
        var limited = await Assert.ThrowsExactlyAsync<RelayRequestException>(() => machine.OpenAsync(second, ct));
        Assert.Contains("capacity", limited.Message);
        await OnlyOriginalAsync();
        relay.PublicationError = 502;
        await Assert.ThrowsExactlyAsync<RelayRequestException>(() => machine.OpenAsync(second, ct));
        await host.ConnectionLost.WaitAsync(ct);
        Assert.AreEqual("Disconnected", host.State);
        relay.PublicationError = null;
        await relay.WaitForUnhostedAsync();
        await host.ReconnectAsync(ct);
        await OnlyOriginalAsync();
    }

    [TestMethod]
    public async Task SharedRelayTransportDoesNotFollowRedirectsOrReplayServerCookies()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        using var redirect = await relay.Transport.GetAsync("/test/redirect", relay.Token);
        Assert.AreEqual(HttpStatusCode.Redirect, redirect.StatusCode);
        Assert.AreEqual("0", await relay.Transport.GetStringAsync("/test/cookies", relay.Token));
    }

    [TestMethod]
    public async Task PrivateRelayForwardsConcurrentConnectionsAndWithdrawsJustOneRoute()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        var ct = relay.Token;
        var owner = await relay.MachineAsync();
        var guest = await relay.MachineAsync();
        using var web = new TcpListener(IPAddress.Loopback, 0);
        using var other = new TcpListener(IPAddress.Loopback, 0);
        web.Start();
        other.Start();
        await using var host = await owner.OpenAsync(Host(web), ct);
        await using var extra = await owner.OpenAsync(Host(other, 80), ct);
        var forward = Client(relay);
        await using var listener = await guest.OpenAsync(forward, ct);
        await Assert.ThrowsExactlyAsync<SocketException>(() => guest.OpenAsync(forward, ct));
        var second = Client(relay, 80);
        await using var another = await guest.OpenAsync(second, ct);
        using var tcp = await CallAsync(forward, ct);
        using var target = await web.AcceptTcpClientAsync(ct);
        await VerifyAsync(web, forward, ct);
        await VerifyAsync(other, second, ct);
        var row = (await guest.ListAsync(ct)).Single();
        Assert.AreEqual("Connected", host.State);
        Assert.IsTrue(row.TunnelPorts is [80, 8080]);
        Assert.AreEqual(1UL, row.HostConnections);
        Assert.IsTrue(row.ClientConnections >= 1);
        Assert.IsTrue(relay.Registry.List(42).Single().Bytes >= 12);
        await extra.DisposeAsync();
        await another.ConnectionLost.WaitAsync(ct);
        Assert.AreEqual(8080, (await guest.ListAsync(ct)).Single().TunnelPorts.Single());
        await HalfCloseAsync(tcp, target, ct);
    }

    private static async Task HalfCloseAsync(TcpClient tcp, TcpClient target, CancellationToken ct)
    {
        var bytes = RandomNumberGenerator.GetBytes(65537);
        var stream = tcp.GetStream();
        await stream.WriteAsync(bytes, ct);
        tcp.Client.Shutdown(SocketShutdown.Send);
        using var received = new MemoryStream();
        await target.GetStream().CopyToAsync(received, ct);
        CollectionAssert.AreEqual(bytes, received.ToArray());
        await target.GetStream().WriteAsync("done"u8.ToArray(), ct);
        target.Client.Shutdown(SocketShutdown.Send);
        var reply = new byte[4];
        await stream.ReadExactlyAsync(reply, ct);
        Assert.IsTrue(reply.AsSpan().SequenceEqual("done"u8));
    }

    [TestMethod]
    public Task RelayMetricsCountPayloadOnceInEachDirectionAndReleaseLiveGauges() => WithPreviewAsync(8080, async (relay, target, host) =>
    {
        var snapshot = new MetricSnapshot();
        using var provider = snapshot.Listen();
        var local = Client(relay);
        var ct = relay.Token;
        await using var listener = await (await relay.MachineAsync()).OpenAsync(local, ct);
        using var caller = await CallAsync(local, ct);
        using var peer = await target.AcceptTcpClientAsync(ct);
        await RoundTripAsync(caller.GetStream(), peer.GetStream(), ct);
        Assert.IsTrue(provider.ForceFlush());
        Assert.AreEqual(1L, snapshot.Values["relay.tunnels.hosted"]);
        Assert.AreEqual(1L, snapshot.Values["relay.ports.published"]);
        Assert.AreEqual(1L, snapshot.Values["relay.streams.active"]);
        Assert.AreEqual(0L, snapshot.Values["relay.streams.pending"]);
        Assert.Contains("dotnet.process.cpu.time", snapshot.Names);
        Assert.Contains("dotnet.process.memory.working_set", snapshot.Names);
        Assert.Contains("http.server.request.duration", snapshot.Names);
        Assert.AreEqual("http.response.status_code", snapshot.HttpTags.Single());

        await HalfCloseAsync(caller, peer, ct);
        await WaitForConnectionsAsync(relay);
        await host.DisposeAsync();
        await relay.WaitForUnhostedAsync();
        relay.Registry.Delete(42, "web");
        snapshot.AssertTraffic(provider, 65537 + 3, 4 + 3);
        Assert.AreEqual(0L, snapshot.Values["relay.tunnels.allocated"]);
        Assert.AreEqual(0L, snapshot.Values["relay.tunnels.hosted"]);
        Assert.AreEqual(0L, snapshot.Values["relay.ports.published"]);
        Assert.AreEqual(0L, snapshot.Values["relay.streams.active"]);
    });

    private sealed class MetricSnapshot : BaseExporter<Metric>
    {
        internal HashSet<string> Names { get; } = [];
        internal HashSet<string> HttpTags { get; } = [];
        internal Dictionary<string, long> Values { get; } = [];

        internal MeterProvider Listen() => RelayMetrics.Collect(Sdk.CreateMeterProviderBuilder())
            .AddReader(new BaseExportingMetricReader(this)).Build();

        internal void AssertTraffic(MeterProvider provider, long toHost, long toClient)
        {
            Assert.IsTrue(provider.ForceFlush());
            Assert.AreEqual(toHost, Values["relay.traffic.bytes:direction=to_host"]);
            Assert.AreEqual(toClient, Values["relay.traffic.bytes:direction=to_client"]);
        }

        public override ExportResult Export(in Batch<Metric> batch)
        {
            Values.Clear();
            foreach (var metric in batch)
            {
                Names.Add(metric.Name);
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    if (metric.MeterName == "Microsoft.AspNetCore.Hosting")
                        foreach (var tag in point.Tags) HttpTags.Add(tag.Key);
                    if (metric.MeterName != "DevTunnelSvc.Relay") continue;
                    var key = metric.Name;
                    foreach (var tag in point.Tags) key += $":{tag.Key}={tag.Value}";
                    Values.Add(key, metric.MetricType == MetricType.LongGauge ? point.GetGaugeLastValueLong() : point.GetSumLong());
                }
            }
            return ExportResult.Success;
        }
    }

    [TestMethod]
    public async Task RestartRecreatesTheTunnelAndRestoresTheOriginalPortsWithoutSignIn()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        var host = await relay.MachineAsync();
        var client = await relay.MachineAsync();
        using var app = new TcpListener(IPAddress.Loopback, 0);
        app.Start();
        var route = Host(app);
        var local = Client(relay);
        var ct = relay.Token;
        static MappingSession Track(RelayTunnelProvider provider, Mapping mapping, ILiveTunnel live) =>
            new(mapping, token => provider.OpenAsync(mapping, token), (_, token) => Task.Delay(80, token), _ => { }, live);
        var published = await host.OpenAsync(route, ct);
        await using var hosting = Track(host, route, published);
        var connected = await client.OpenAsync(local, ct);
        await using var listening = Track(client, local, connected);
        await VerifyAsync(app, local, ct);
        var lost = Task.WhenAll(connected.ConnectionLost, published.ConnectionLost);
        await relay.RestartAsync();
        await lost.WaitAsync(ct);
        await relay.UntilAsync(() => relay.Registry.List(42).Any(t => t.Ports.Contains(8080)) && listening.State == "Connected");
        await VerifyAsync(app, local, ct);
    }

    [TestMethod]
    public async Task RenewalKeepsLiveStreamsAndExpiredAuthorizationEndsThem()
    {
        await using var relay = await LoopbackRelay.StartAsync("42");
        var machine = await relay.MachineAsync();
        var ct = relay.Token;
        var initial = await machine.Login.TokenAsync(ct);
        using var app = new TcpListener(IPAddress.Loopback, 0);
        app.Start();
        await using var publish = await machine.OpenAsync(Host(app), ct);
        var map = Client(relay);
        await using var client = await machine.OpenAsync(map, ct);
        using var caller = await CallAsync(map, ct);
        using var peer = await app.AcceptTcpClientAsync(ct);
        relay.Clock.Advance(TimeSpan.FromMinutes(13));
        await relay.UntilAsync(() => relay.Sessions.Find(initial) is null);
        relay.Clock.Advance(TimeSpan.FromMinutes(3));
        await RoundTripAsync(caller.GetStream(), peer.GetStream(), ct);
        await VerifyAsync(app, map, ct);
        relay.RejectGitHub = true;
        relay.Clock.Advance(TimeSpan.FromMinutes(16));
        await Task.WhenAll(client.ConnectionLost, publish.ConnectionLost).WaitAsync(ct);
        await relay.WaitForUnhostedAsync();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.ReconnectAsync(ct));
    }

    [TestMethod]
    public async Task TenantsCanReuseNamesButNeverRoutesOrLeases()
    {
        await using var relay = await LoopbackRelay.StartAsync("42, 73");
        var ct = relay.Token;
        var first = await relay.MachineAsync();
        var second = await relay.MachineAsync("other");
        var sameUser = await relay.MachineAsync();
        Assert.AreEqual(Tunnel, await first.CreateAsync("web", ct));
        var pending = (await sameUser.ListAsync(ct)).Single();
        Assert.AreEqual(0UL, pending.HostConnections);
        Assert.IsNotNull(pending.Expiration);
        Assert.IsEmpty(await second.ListAsync(ct));
        Assert.IsFalse(await second.DeleteAsync(TunnelKey.Parse(Tunnel), ct));
        Assert.AreEqual(Tunnel, await second.CreateAsync("web", ct));
        var mapping = Mapping.Create(true, Tunnel, 8080, 3000);
        await using var live = await first.OpenAsync(mapping, ct);
        Assert.Contains("already exists", (await Assert.ThrowsAsync<RelayRequestException>(() => first.CreateAsync("web", ct))).Message);
        Assert.Contains("active host", (await Assert.ThrowsAsync<HttpRequestException>(() => sameUser.OpenAsync(mapping, ct))).Message);
        Assert.Contains("not found", (await Assert.ThrowsAsync<HttpRequestException>(() => second.OpenAsync(Client(relay), ct))).Message);
        await Assert.ThrowsAsync<HttpRequestException>(() => first.DeleteAsync(mapping.Tunnel, ct));
        Assert.IsTrue(await second.DeleteAsync(mapping.Tunnel, ct));
        await live.DisposeAsync();
        Assert.IsTrue(await first.DeleteAsync(mapping.Tunnel, ct));
        await second.CreateAsync(null, ct);
        relay.Clock.AdjustTime(relay.Clock.GetUtcNow().AddDays(14));
        Assert.IsEmpty(relay.Registry.List(73));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("  ")]
    [DataRow("42,")]
    [DataRow("42,,73")]
    [DataRow("42,*")]
    [DataRow("*,42")]
    [DataRow("42,test-user")]
    [DataRow("42,0")]
    [DataRow("42,-1")]
    [DataRow("42,9223372036854775808")]
    public async Task MissingOrMalformedAllowlistDeniesTheWholeList(string? setting)
    {
        await using var relay = await LoopbackRelay.StartAsync(setting);
        using var denied = await relay.RequestAsync(HttpMethod.Post, RelayApi.Exchange, "fixture");
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [TestMethod]
    public async Task UnlistedAccountCannotExchangeRenewOrUseAnExistingRelaySession()
    {
        await using var relay = await LoopbackRelay.StartAsync("142, 73");
        var ct = relay.Token;
        // Both synthetic accounts have the same login. Only the numeric ID is authoritative.
        var allowed = await relay.MachineAsync("other");
        Assert.AreEqual(Tunnel, await allowed.CreateAsync("web", ct));
        var denied = await Assert.ThrowsExactlyAsync<RelayRequestException>(() => relay.MachineAsync());
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);

        var previous = relay.Sessions.Issue(42, null)!;
        using var renewal = new HttpRequestMessage(HttpMethod.Post, RelayApi.Exchange)
        {
            Content = JsonContent.Create(new RelayRenewal(previous.Token), RelayJson.Default.RelayRenewal)
        };
        renewal.Headers.Authorization = new("Bearer", "fixture");
        using var rejected = await relay.Http.SendAsync(renewal, ct);
        Assert.AreEqual(HttpStatusCode.Forbidden, rejected.StatusCode);
        using var catalog = await relay.RequestAsync(HttpMethod.Get, RelayApi.Tunnels, previous.Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, catalog.StatusCode);
        using var socket = AuthorizedSocket($"Bearer {previous.Token}");
        var host = new UriBuilder(relay.Origin) { Scheme = "wss", Path = $"{RelayApi.Tunnels}/web/host" };
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(host.Uri, relay.Transport, ct));
        Assert.AreEqual(HttpStatusCode.Forbidden, socket.HttpStatusCode);
    }

    [TestMethod]
    public async Task ExchangeRequiresOurOAuthAppAndTheApiRejectsOtherCredentials()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        foreach (var invalid in new string?[] { null, "invalid", "foreign", "no-id", "no-name" })
        {
            using var response = await relay.RequestAsync(HttpMethod.Post, RelayApi.Exchange, invalid);
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        using var raw = await relay.RequestAsync(HttpMethod.Get, RelayApi.Tunnels, "fixture");
        Assert.AreEqual(HttpStatusCode.Unauthorized, raw.StatusCode);
        var machine = await relay.MachineAsync();
        var session = relay.Sessions.Find(await machine.Login.TokenAsync(relay.Token))!;
        var registry = relay.Registry;
        registry.Allocate(session.User, "lab", true);
        var host = registry.Claim(session, "lab");
        registry.Publish(session, host.Id, 3000);
        var pair = registry.Begin(session.User, "lab", 3000);
        var other = await relay.MachineAsync();
        var unrelated = await other.Login.TokenAsync(relay.Token);
        using var denied = await relay.RequestAsync(HttpMethod.Delete, $"{RelayApi.Root}/hosts/{host.Id}", unrelated);
        Assert.AreEqual(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.ThrowsExactly<RelayError>(() => registry.Take(relay.Sessions.Find(unrelated)!, pair.Id));
        Assert.AreSame(pair, registry.Take(session, pair.Id));
        Assert.ThrowsExactly<RelayError>(() => registry.Take(session, pair.Id));
        registry.End(pair);
        registry.Release(host);
    }

    [TestMethod]
    public async Task RelayRejectsPlainHttpMalformedBearersAndNonSocketHostRequests()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        var ct = relay.Token;
        using var health = await relay.Http.GetAsync(new Uri(relay.InsecureOrigin, "/healthz"), ct);
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        using var plain = await relay.Http.GetAsync(new Uri(relay.InsecureOrigin, "/login"), ct);
        Assert.AreEqual(HttpStatusCode.BadRequest, plain.StatusCode);
        foreach (string invalid in new[] { "Basic Zm9v", "Bearer", $"Bearer {new string('a', 4097)}" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, RelayApi.Tunnels);
            request.Headers.Add("Authorization", invalid);
            using var result = await relay.Http.SendAsync(request, ct);
            Assert.AreEqual(HttpStatusCode.Unauthorized, result.StatusCode);
        }
        using var outage = await relay.RequestAsync(HttpMethod.Post, RelayApi.Exchange, "unavailable");
        Assert.AreEqual(HttpStatusCode.BadGateway, outage.StatusCode);
        var owner = await relay.MachineAsync();
        using var regular = await relay.RequestAsync(HttpMethod.Get, $"{RelayApi.Tunnels}/web/host", await owner.Login.TokenAsync(ct));
        Assert.AreEqual(HttpStatusCode.BadRequest, regular.StatusCode);
        Assert.IsEmpty(await owner.ListAsync(ct));
    }

    private static async Task WithWebSocketPairAsync(Func<WebSocket, WebSocket, CancellationToken, Task> exercise)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        using var peer = new TcpClient();
        await peer.ConnectAsync((IPEndPoint)socket.LocalEndpoint, ct);
        using var accepted = await socket.AcceptTcpClientAsync(ct);
        using var server = WebSocket.CreateFromStream(accepted.GetStream(), true, null, Timeout.InfiniteTimeSpan);
        using var host = WebSocket.CreateFromStream(peer.GetStream(), false, null, Timeout.InfiniteTimeSpan);
        await exercise(server, host, ct);
    }

    [TestMethod]
    public Task RelayBlockLimitCountsPayloadAcrossFragments() => WithWebSocketPairAsync(async (sender, receiver, ct) =>
    {
        var payload = RandomNumberGenerator.GetBytes(16 * 1024);
        var block = new byte[RelayWire.BlockSize];
        ValueTask SendAsync(ReadOnlyMemory<byte> fragment, bool final) =>
            sender.SendAsync(fragment, WebSocketMessageType.Binary, final, ct);
        Task<int> ReadAsync() => RelayWire.ReadMessageAsync(receiver, block, WebSocketMessageType.Binary, ct);

        await SendAsync(payload.AsMemory(0, 1), final: false);
        await SendAsync(payload.AsMemory(1), final: false);
        await SendAsync(ReadOnlyMemory<byte>.Empty, final: true);
        Assert.AreEqual(payload.Length, await ReadAsync());
        CollectionAssert.AreEqual(payload, block);

        // The empty continuation must not leak into the next read as a TCP half-close.
        await SendAsync("next"u8.ToArray(), final: true);
        Assert.AreEqual(4, await ReadAsync());
        Assert.IsTrue(block.AsSpan(0, 4).SequenceEqual("next"u8));

        await SendAsync(payload, final: false);
        await SendAsync(payload.AsMemory(0, 1), final: true);
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(ReadAsync);
        Assert.Contains("size limit", error.Message);
    });

    [TestMethod]
    public Task RelayCloseCannotCompleteAnUnfinishedBlock() => WithWebSocketPairAsync(async (sender, receiver, ct) =>
    {
        var fragment = "abc"u8.ToArray();
        await sender.SendAsync(fragment.AsMemory(), WebSocketMessageType.Binary, endOfMessage: false, ct);
        await sender.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => RelayWire.ReceiveAsync(receiver, new byte[fragment.Length], ct));
    });

    [TestMethod]
    public Task RelayRejectsOversizedAndInvalidHostNoticesBeforeOpeningATarget() => WithWebSocketPairAsync(async (server, host, ct) =>
    {
        async Task Send(string value, WebSocketMessageType kind = WebSocketMessageType.Text) =>
            await server.SendAsync(Encoding.UTF8.GetBytes(value).AsMemory(), kind, true, ct);
        async Task RejectAsync(string value, string reason, WebSocketMessageType kind = WebSocketMessageType.Text)
        {
            await Send(value, kind);
            var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => RelayWire.ReadNoticeAsync(host, ct));
            Assert.Contains(reason, error.Message);
        }
        foreach (var bad in new[] { "null", Notice(Guid.Empty, 80), Notice(Guid.NewGuid(), -1), Notice(Guid.NewGuid(), 65536) })
            await RejectAsync(bad, "control");
        var id = Guid.NewGuid();
        await Send(Notice(id, 65535));
        Assert.AreEqual(new RelayNotice(id, 65535), await RelayWire.ReadNoticeAsync(host, ct));
        await RejectAsync("binary", "type", WebSocketMessageType.Binary);
        await Send("!");
        Assert.Contains("subscription", (await Assert.ThrowsExactlyAsync<InvalidDataException>(() => RelayWire.WatchAsync(host, ct))).Message);
        await RejectAsync(new string('a', 1024), "size limit");
        static string Notice(Guid id, int port) => JsonSerializer.Serialize(new RelayNotice(id, port), RelayJson.Default.RelayNotice);
    });

    [TestMethod]
    public void PortAndStreamLimitsArePerAccountAndReleasedOnDisconnect()
    {
        var clock = new FakeTimeProvider();
        using var sessions = new RelaySessions(clock);
        using var meter = new Meter(nameof(PortAndStreamLimitsArePerAccountAndReleasedOnDisconnect));
        var registry = new TunnelRegistry(clock, meter);
        var grant = sessions.Issue(1, null)!;
        var account = sessions.Find(grant.Token)!;
        var other = sessions.Find(sessions.Issue(2, null)!.Token)!;
        Assert.Contains("different user", Assert.ThrowsExactly<RelayError>(() => sessions.Issue(other.User, grant.Token)).Message);
        foreach (var user in new[] { account, other }) registry.Allocate(user.User, "web", false);
        var host = registry.Claim(account, "web");
        var neighbor = registry.Claim(other, "web");
        registry.Publish(other, neighbor.Id, 1);
        foreach (var port in Enumerable.Range(1, RelayApi.PortLimit)) registry.Publish(account, host.Id, port);
        Assert.Contains("port", Assert.ThrowsExactly<RelayError>(() => registry.Publish(account, host.Id, 65536)).Message);
        Assert.ThrowsExactly<RelayError>(() => registry.Publish(account, host.Id, 0));
        registry.Publish(account, host.Id, 1);
        Assert.AreEqual(429, Assert.ThrowsExactly<RelayError>(() => registry.Publish(account, host.Id, 1024)).Status);
        var streams = Enumerable.Range(0, RelayApi.StreamLimit).Select(_ => registry.Begin(account.User, "web", 1)).ToArray();
        Assert.AreEqual(429, Assert.ThrowsExactly<RelayError>(() => registry.Begin(account.User, "web", 1)).Status);
        var separate = registry.Begin(other.User, "web", 1);
        registry.Withdraw(account, host.Id, 1);
        Assert.IsTrue(streams.All(s => s.Withdrawn.IsCancellationRequested));
        Assert.IsFalse(separate.Withdrawn.IsCancellationRequested);
        Assert.ThrowsExactly<RelayError>(() => registry.Withdraw(account, host.Id, 1));
        foreach (var stream in streams) registry.End(stream);
        Assert.AreEqual(0, registry.List(account.User).Single().Connections);
        Assert.ThrowsExactly<RelayError>(() => registry.Take(account, streams[0].Id));
        registry.End(registry.Begin(account.User, "web", 2));
        registry.End(separate);
        registry.Release(host);
        registry.Release(neighbor);
    }

    [TestMethod]
    public void ReleasedHostInvalidatesSubscriptionsAndCannotUnpublishItsReplacement()
    {
        var clock = new FakeTimeProvider();
        using var meter = new Meter(nameof(ReleasedHostInvalidatesSubscriptionsAndCannotUnpublishItsReplacement));
        var registry = new TunnelRegistry(clock, meter);
        using var sessions = new RelaySessions(clock);
        var token = sessions.Issue(42, null)!;
        var owner = sessions.Find(token.Token)!;
        registry.Allocate(owner.User, "web", false);
        var host = registry.Claim(owner, "web");
        registry.Publish(owner, host.Id, 65535);
        var subscriptions = Enumerable.Range(0, RelayApi.StreamLimit).Select(_ => registry.Watch(owner.User, "web", 65535)).ToArray();
        Assert.Contains("capacity", Assert.ThrowsExactly<RelayError>(() => registry.Watch(owner.User, "web", 65535)).Message);
        registry.Unwatch(owner.User);
        var extra = registry.Watch(owner.User, "web", 65535);
        registry.Release(host);
        Assert.IsTrue(extra.IsCancellationRequested && subscriptions.All(s => s.IsCancellationRequested));
        Assert.IsTrue(host.Lifetime.Ended.IsCancellationRequested);
        Assert.IsTrue(host.Notices.Reader.Completion.IsCompleted);
        Assert.IsFalse(registry.List(owner.User).Single().Hosted);
        var replacement = registry.Claim(owner, "web");
        registry.Publish(owner, replacement.Id, 65535);
        Assert.Contains("not found", Assert.ThrowsExactly<RelayError>(() => registry.Withdraw(owner, host.Id, 65535)).Message);
        registry.Release(host);
        Assert.IsTrue(registry.List(owner.User).Single().Ports is [65535]);
        registry.Release(replacement);
        var deadline = clock.GetUtcNow().AddDays(14);
        clock.Advance(TimeSpan.FromSeconds(token.ExpiresIn));
        Assert.IsNull(sessions.Find(token.Token));
        sessions.Expire();
        Assert.IsTrue(owner.Ended.IsCancellationRequested);
        clock.AdjustTime(deadline.AddTicks(-1));
        registry.Expire();
        Assert.AreEqual(deadline, registry.List(owner.User).Single().ExpiresAt);
        clock.Advance(TimeSpan.FromTicks(1));
        registry.Expire();
        Assert.IsEmpty(registry.List(owner.User));
    }

    [TestMethod]
    public async Task IdleAllocationsAndUnusedSessionsExpireWithoutCrowdingOutActiveNames()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        var first = await relay.MachineAsync();
        var registry = relay.Registry;
        Assert.Contains("lowercase", Assert.ThrowsExactly<RelayError>(() => registry.Allocate(42, "../invalid", false)).Message);
        for (var n = 0; n < 64; n++) registry.Allocate(42, $"job-{n}", false);
        var full = await Assert.ThrowsExactlyAsync<RelayRequestException>(() => first.CreateAsync("extra", relay.Token));
        Assert.AreEqual(HttpStatusCode.TooManyRequests, full.StatusCode);
        var current = await first.Login.TokenAsync(relay.Token);
        for (var n = 1; n < 32; n++) Assert.IsNotNull(relay.Sessions.Issue(42, null));
        using var rejected = await relay.RequestAsync(HttpMethod.Post, RelayApi.Exchange, "fixture");
        Assert.AreEqual(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.IsNotNull(relay.Sessions.Issue(42, current));
        await relay.MachineAsync("other");
        relay.Clock.AdjustTime(relay.Clock.GetUtcNow().AddDays(14).AddMinutes(-1));
        registry.Allocate(42, "job-0", true);
        relay.Clock.Advance(TimeSpan.FromMinutes(1));
        await relay.UntilAsync(() => registry.List(42).Length == 1);
        Assert.AreEqual("lab/job-0", (await first.ListAsync(relay.Token)).Single().Tunnel);
    }

    [TestMethod]
    public void MissingOAuthSecretPreventsStartup()
    {
        using var github = HttpStub.Respond(_ => throw new AssertFailedException("Unexpected external request."));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Configuration["GitHub:ClientSecret"] = "";
        Assert.ThrowsExactly<InvalidOperationException>(() => RelayApplication.Build(builder, github, TimeProvider.System));
    }

    [TestMethod]
    [DataRow("*", true, HttpStatusCode.Unauthorized)]
    [DataRow("73", false, HttpStatusCode.Forbidden)]
    public async Task InvalidOrUnlistedGitHubAccountNeverReceivesADashboardCookie(string users, bool rejectGitHub, HttpStatusCode expected)
    {
        await using var relay = await LoopbackRelay.StartAsync(users);
        relay.RejectGitHub = rejectGitHub;
        using var rejected = await AuthorizeBrowserAsync(relay);
        Assert.AreEqual(expected, rejected.StatusCode);
        await AssertDashboardSignedOutAsync(relay);
    }

    private static async Task<HttpResponseMessage> AuthorizeBrowserAsync(LoopbackRelay relay)
    {
        using var login = await relay.Http.GetAsync("/login", relay.Token);
        var query = System.Web.HttpUtility.ParseQueryString(login.Headers.Location!.Query);
        Assert.AreEqual(RelayApi.ClientId, query["client_id"]);
        Assert.AreEqual("S256", query["code_challenge_method"]);
        Assert.AreEqual(new Uri(relay.Origin, "/auth/github/callback").AbsoluteUri, query["redirect_uri"]);
        var callback = $"{query["redirect_uri"]}?code=fixture&state={Uri.EscapeDataString(query["state"]!)}";
        return await relay.Http.GetAsync(callback, relay.Token);
    }

    private static async Task<SetCookieHeaderValue> SignInBrowserAsync(LoopbackRelay relay)
    {
        using var signedIn = await AuthorizeBrowserAsync(relay);
        Assert.AreEqual(HttpStatusCode.Redirect, signedIn.StatusCode);
        return SetCookieHeaderValue.ParseList([.. signedIn.Headers.GetValues("Set-Cookie")]).Single(c => c.Name == "__Host-relay");
    }

    private static async Task AssertDashboardSignedOutAsync(LoopbackRelay relay)
    {
        using var catalog = await relay.Http.GetAsync("/?handler=Catalog", relay.Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, catalog.StatusCode);
        Assert.AreEqual("welcome", Screen(await relay.Http.GetStringAsync("/", relay.Token)).Page);
    }

    [TestMethod]
    public async Task DashboardCookieSurvivesRestartButPollingDoesNotExtendTheSevenDayLifetime()
    {
        await using var relay = await LoopbackRelay.StartAsync("42");
        var cookie = await SignInBrowserAsync(relay);
        var expires = relay.Clock.GetUtcNow().AddDays(7);
        Assert.IsTrue(cookie.HttpOnly && cookie.Secure);
        Assert.AreEqual(expires.ToUnixTimeSeconds(), cookie.Expires?.ToUnixTimeSeconds());

        relay.Clock.AdjustTime(expires.AddMinutes(-1));
        await relay.RestartAsync();
        using var active = await relay.Http.GetAsync("/?handler=Catalog", relay.Token);
        Assert.AreEqual(HttpStatusCode.OK, active.StatusCode);
        relay.Clock.AdjustTime(expires.AddMinutes(1));
        await AssertDashboardSignedOutAsync(relay);
    }

    [TestMethod]
    public async Task RemovingAnAccountFromTheAllowlistInvalidatesItsDashboardCookie()
    {
        await using var relay = await LoopbackRelay.StartAsync("42");
        await SignInBrowserAsync(relay);
        relay.AllowedUsers = "73";
        await relay.RestartAsync();
        await AssertDashboardSignedOutAsync(relay);
    }

    [TestMethod]
    public async Task BrowserSignInUsesPkceAndCookieIsNotAnApiBearer()
    {
        await using var relay = await LoopbackRelay.StartAsync("42");
        var browser = relay.Http;
        var ct = relay.Token;
        Assert.AreEqual("welcome", Screen(await browser.GetStringAsync("/", ct)).Page);
        await SignInBrowserAsync(relay);
        var dashboard = await browser.GetStringAsync("/", ct);
        Assert.AreEqual("test-user", Screen(dashboard).User);
        Assert.AreEqual($"devtunnelsvc server add azure https://{relay.Origin.Authority}", Screen(dashboard).Command);
        Assert.DoesNotContain("devtunnelsvc login --server", dashboard);
        Assert.DoesNotContain("test-only", dashboard);
        Assert.IsNull(Screen(dashboard).Error);
        using var denied = await browser.GetAsync(RelayApi.Tunnels, ct);
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var forged = await browser.PostAsync("/?handler=Create", null, ct);
        Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
        var verification = FormValue(dashboard, "__RequestVerificationToken");
        async Task<string> Submit(string handler, HttpStatusCode expected = HttpStatusCode.Redirect)
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "dash", ["__RequestVerificationToken"] = verification });
            using var result = await browser.PostAsync($"/?handler={handler}", content, ct);
            Assert.AreEqual(expected, result.StatusCode);
            return await result.Content.ReadAsStringAsync(ct);
        }
        await Submit("Create");
        var duplicate = await Submit("Create", HttpStatusCode.Conflict);
        Assert.AreEqual("This tunnel already exists.", Screen(duplicate).Error);
        Assert.Contains("dash", await browser.GetStringAsync("/?handler=Catalog", ct));
        await Submit("Delete");
        Assert.IsEmpty(relay.Registry.List(42));
        await Submit("Logout");
        await AssertDashboardSignedOutAsync(relay);
    }

    [TestMethod]
    public async Task DashboardCannotDeleteAnotherAccountsTunnelOrAnActiveHost()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        await SignInBrowserAsync(relay);
        relay.Registry.Allocate(73, "web", ensure: false);
        await SubmitAsync(relay, "/?handler=Delete", new() { ["name"] = "web" }, HttpStatusCode.NotFound);
        Assert.HasCount(1, relay.Registry.List(73));
        await SubmitAsync(relay, "/?handler=Create", new() { ["name"] = "web" });
        using var session = new RelaySession(42, relay.Clock.GetUtcNow().AddMinutes(15));
        var host = relay.Registry.Claim(session, "web");
        var conflict = await SubmitAsync(relay, "/?handler=Delete", new() { ["name"] = "web" }, HttpStatusCode.Conflict);
        Assert.Contains("Unhost", Screen(conflict).Error!);
        relay.Registry.Release(host);
        await SubmitAsync(relay, "/?handler=Delete", new() { ["name"] = "web" });
        Assert.IsEmpty(relay.Registry.List(42));
        Assert.HasCount(1, relay.Registry.List(73));
    }

    [TestMethod]
    public async Task ApiContractDistinguishesGitHubExchangeFromPrivateRelayOperations()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        using var spec = JsonDocument.Parse(await relay.Http.GetStringAsync("/openapi/v1.json", relay.Token));
        var root = spec.RootElement;
        Assert.Contains("Relay", root.GetProperty("info").GetProperty("title").GetString()!);
        var schemes = root.GetProperty("components").GetProperty("securitySchemes");
        foreach (var scheme in new[] { "github", "relay" })
        {
            var definition = schemes.GetProperty(scheme);
            Assert.AreEqual("bearer", definition.GetProperty("scheme").GetString());
            Assert.IsFalse(string.IsNullOrWhiteSpace(definition.GetProperty("description").GetString()));
        }
        var paths = root.GetProperty("paths");
        Assert.IsTrue(paths.TryGetProperty(RelayApi.Tunnels, out _));
        Assert.IsTrue(paths.TryGetProperty(RelayApi.Exchange, out _));
        foreach (var path in paths.EnumerateObject())
        {
            var expected = path.Name == RelayApi.Exchange ? "github" : "relay";
            foreach (var operation in path.Value.EnumerateObject())
                Assert.AreEqual(expected, operation.Value.GetProperty("security")[0].EnumerateObject().Single().Name);
        }
    }
}

public sealed partial class ServiceTests
{
    [TestMethod]
    public async Task ShutdownCancelsAPendingRelayRestoreBeforeReleasingTheSharedHost()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var publishing = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var transport = new HttpClient(new HttpStub(async (request, ct) =>
        {
            if (request.Method != HttpMethod.Put) return Respond(request);
            Assert.AreEqual($"{RelayApi.Tunnels}/blue-tunnel", request.RequestUri!.AbsolutePath);
            publishing.TrySetResult(ct);
            await release.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }));
        await using var relays = new RelayServers(stateDirectory.FullName, Cli.Credentials, transport, transport, TimeProvider.System, events.Enqueue);
        relays.Add("lab", Origin);
        await relays.Get("lab").Login.ReplaceAsync(new("fixture"), limit.Token);
        mappings.Save([Host.OpenMapping()]);
        await using var service = CreateService(relays);
        var restoring = await publishing.Task.WaitAsync(limit.Token);
        var closing = service.ExecuteAsync(new("shutdown"), limit.Token);
        try
        {
            await closing.WaitAsync(limit.Token);
            Assert.IsTrue(restoring.IsCancellationRequested);
            Assert.AreEqual(Host.OpenMapping(), mappings.Read().Single());
        }
        finally
        {
            release.TrySetResult();
            await closing;
        }
    }

    [TestMethod]
    public async Task PendingRelayUpgradesAreBoundedAndCancelledWhenThePortIsRemoved()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server = new RelayServer("test", new Uri("https://relay.invalid"), Guid.NewGuid());
        int connecting = 0;
        using var http = new HttpClient(new HttpStub(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == RelayApi.Exchange)
                return HttpStub.Json(JsonSerializer.Serialize(new RelayAccess(new string('b', 64), 900)));
            Interlocked.Increment(ref connecting);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { Interlocked.Decrement(ref connecting); }
            throw new AssertFailedException("An incomplete upgrade should be cancelled.");
        }));
        var grant = new SessionCredential(server.Credentials(stateDirectory.FullName, Cli.Credentials),
            (_, _) => throw new AssertFailedException(), TimeProvider.System);
        using var login = new RelayLogin(server, grant, http, TimeProvider.System, events.Enqueue);
        await login.ReplaceAsync(new("synthetic"), deadline.Token);
        using var accepted = new TcpClient();
        var pendingHandle = accepted.Client.SafeHandle;
        await using (var streams = new RelayStreams(new(server, login, http, events.Enqueue), deadline.Token))
        {
            streams.Open(accepted, "/pending");
            for (int i = 1; i < RelayApi.StreamLimit; i++) streams.Open(new TcpClient(), "/pending");
            using var extra = new TcpClient();
            var handle = extra.Client.SafeHandle;
            streams.Open(extra, "/pending");
            Assert.IsTrue(handle.IsClosed);
            Assert.AreEqual(RelayApi.StreamLimit, Volatile.Read(ref connecting));
        }
        Assert.IsTrue(pendingHandle.IsClosed);
        Assert.AreEqual(0, Volatile.Read(ref connecting));
        Assert.IsFalse(deadline.IsCancellationRequested);
    }

    [TestMethod]
    public void InvalidRelayRegistrationFilesCannotRedirectARestoredLogin()
    {
        var directory = stateDirectory.FullName;
        var path = Path.Combine(directory, "relays.json");
        using var http = HttpStub.Respond(_ => throw new AssertFailedException("Must reject locally."));
        RelayServers Read() => new(directory, Cli.Credentials, http, http, TimeProvider.System, events.Enqueue);
        void Save(int version, params RelayServer[] rows) => StateFile.WriteAtomically(path,
            JsonSerializer.SerializeToUtf8Bytes(new RelayRegistrations(version, rows), MappingJson.Default.RelayRegistrations));
        var registration = new RelayServer("relay", new Uri("https://relay.invalid"), Guid.NewGuid());
        Save(2, registration);
        Assert.Contains("Invalid relay registrations", Assert.ThrowsExactly<InvalidDataException>(Read).Message);
        Save(1, registration, registration with { Origin = new Uri("https://another.invalid") });
        Assert.Contains("Duplicate", Assert.ThrowsExactly<InvalidDataException>(Read).Message);
        Save(1, registration with { Registration = Guid.Empty });
        Assert.Contains("Invalid relay registration", Assert.ThrowsExactly<InvalidDataException>(Read).Message);
        Save(1, registration with { Name = "../alias" });
        Assert.ThrowsExactly<ArgumentException>(Read);
        Save(1, registration with { Origin = new Uri("http://relay.invalid") });
        Assert.ThrowsExactly<ArgumentException>(Read);
        Save(1, [.. Enumerable.Repeat(registration, 33)]);
        Assert.ThrowsExactly<InvalidDataException>(Read);
        StateFile.WriteAtomically(path, "null"u8.ToArray());
        Assert.ThrowsExactly<InvalidDataException>(Read);
    }

    [TestMethod]
    public async Task FullRelayDirectoryRemainsReadableAndRemovalPersists()
    {
        using var http = HttpStub.Respond(_ => throw new AssertFailedException("Registration must work offline."));
        RelayServers Load() => new(stateDirectory.FullName, Cli.Credentials, http, http, TimeProvider.System, events.Enqueue);
        await using (var servers = Load())
        {
            for (var i = 0; i < 32; i++) servers.Add($"alias{i}", $"https://app{i}.invalid");
            Assert.Contains("limit", Assert.ThrowsExactly<InvalidOperationException>(() => servers.Add("last", "https://extra.invalid")).Message);
        }
        await using var full = Load();
        Assert.AreEqual("alias0", full.All[0].Server.Name);
        var removed = await full.RemoveAsync(full.Get("alias0"), CancellationToken.None);
        Assert.Contains("alias0", removed);
        await using var remaining = Load();
        Assert.HasCount(31, remaining.All);
        Assert.IsNull(remaining.Find("alias0"));
    }

    [TestMethod]
    public Task RelayGrantsStayBoundToTheSelectedOriginAndRegistration() => WithRelayServiceAsync(async (relay, registered, service) =>
    {
        var directory = stateDirectory.FullName;
        var ct = relay.Token;
        var legacy = new CredentialFile(directory, Cli.Credentials);
        legacy.Write(new("old-unscoped-grant"));
        Assert.Contains("signed out", await service.ExecuteAsync(new("status"), ct));
        await RegisterAsync(service, relay);
        var provider = registered.Get("lab");
        var server = provider.Server;
        var changed = server with { Origin = new Uri("https://changed.invalid") };
        Assert.IsNull(changed.Credentials(directory, Cli.Credentials).Read());
        var signIn = new Request("relay-login", SignIn: new("other"), Server: "lab") { RelayOrigin = changed.Origin.AbsoluteUri };
        Assert.Contains("changed", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ExecuteAsync(signIn, ct))).Message);
        Assert.AreEqual("old-unscoped-grant", legacy.Read()!.AccessToken);
        Assert.AreEqual("fixture", server.Credentials(directory, Cli.Credentials).Read()!.AccessToken);
        await provider.Login.ReplaceAsync(new("fixture", relay.Clock.GetUtcNow().AddMinutes(1), "renew-me"), ct);
        relay.Clock.Advance(TimeSpan.FromMinutes(16));
        await provider.ListAsync(ct);
        Assert.AreEqual("rotated", server.Credentials(directory, Cli.Credentials).Read()!.RefreshToken);
        Assert.Contains("already exists", Assert.ThrowsExactly<ArgumentException>(() => registered.Add("lab", relay.Origin.AbsoluteUri)).Message);
        Assert.Contains("server list", Assert.ThrowsExactly<ArgumentException>(() => registered.Get("absent")).Message);
        await service.ExecuteAsync(new("server-remove", Server: "lab"), ct);
        Assert.IsNull(server.Credentials(directory, Cli.Credentials).Read());
        registered.Add("lab", relay.Origin.AbsoluteUri);
        Assert.IsFalse(registered.Get("lab").Login.SignedIn);
        await service.ExecuteAsync(new("logout"), ct);
        Assert.IsNull(legacy.Read());
    });

    [TestMethod]
    public async Task OnlyValidRelayLeasesCanReplaceSavedSignInAndOutagesDoNotExtendTheirLifetime()
    {
        var now = new FakeTimeProvider();
        var server = new RelayServer("lab", new Uri("https://relay.invalid"), Guid.NewGuid());
        var store = server.Credentials(stateDirectory.FullName, Cli.Credentials);
        RelayAccess? answer = new(new string('A', 64), 900);
        int requests = 0;
        using var http = HttpStub.Respond(_ =>
        {
            requests++;
            return answer is null ? new(HttpStatusCode.BadGateway) : HttpStub.Json(JsonSerializer.Serialize(answer, RelayJson.Default.RelayAccess));
        });
        var grant = new SessionCredential(store, (_, _) => throw new AssertFailedException("Unexpected credential refresh."), now);
        using var login = new RelayLogin(server, grant, http, now, events.Enqueue);
        var ct = CancellationToken.None;
        Assert.Contains("login --server lab", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => login.TokenAsync(ct))).Message);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => login.ReplaceAsync(new("invalid grant"), ct));
        Assert.AreEqual(0, requests);
        await login.ReplaceAsync(new("first"), ct);
        var bearer = await login.TokenAsync(ct);
        foreach (var invalid in new[] { new RelayAccess("short", 900), new(bearer[1..] + "X", 900), new(bearer, 0), new(bearer, 901) })
        {
            answer = invalid;
            Assert.Contains("authentication", (await Assert.ThrowsExactlyAsync<InvalidDataException>(() => login.ReplaceAsync(new("new"), ct))).Message);
        }
        foreach (var invalid in new[] { "", "wrong\naccount", new string('a', 101) })
        {
            answer = new(bearer, 900) { Login = invalid };
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => login.ReplaceAsync(new("new"), ct));
        }
        Assert.AreEqual("first", store.Read()!.AccessToken);
        answer = null;
        var before = requests;
        now.Advance(TimeSpan.FromMinutes(12));
        Assert.AreEqual(bearer, await login.TokenAsync(ct));
        Assert.Contains("renewal deferred", events.Single());
        now.Advance(TimeSpan.FromSeconds(10));
        Assert.AreEqual(bearer, await login.TokenAsync(ct));
        Assert.AreEqual(before + 1, requests);
        now.Advance(TimeSpan.FromSeconds(20));
        Assert.AreEqual(bearer, await login.TokenAsync(ct));
        Assert.AreEqual(before + 2, requests);
        now.Advance(TimeSpan.FromSeconds(145));
        Assert.AreEqual(bearer, await login.TokenAsync(ct));
        now.Advance(TimeSpan.FromSeconds(5));
        await Assert.ThrowsExactlyAsync<RelayRequestException>(() => login.TokenAsync(ct));
    }

    private RelayServers OpenRelays(LoopbackRelay relay) =>
        new(stateDirectory.FullName, Cli.Credentials, relay.GitHub, relay.Transport, relay.Clock, events.Enqueue);

    private Task WithViewerServiceAsync(Func<LoopbackRelay, RelayServers, TestPipe, LocalServerStatus, Task> exercise) =>
        RelayTests.WithBrowserAsync(async (relay, _) =>
    {
        await using var registry = OpenRelays(relay);
        await using var service = CreateService(registry);
        registry.Add("other", relay.Origin.AbsoluteUri);
        registry.Add("lab", relay.Origin.AbsoluteUri);
        using var pipe = new TestPipe(30);
        using var errors = new StringWriter();
        var server = pipe.ServeAsync(service, errors, events.Enqueue);
        try
        {
            await pipe.SendAsync(Login("fixture") with { RelayOrigin = relay.Origin.AbsoluteUri });
            var status = LocalStatus.Parse(await pipe.SendAsync(new(LocalStatus.Command)));
            await exercise(relay, registry, pipe, status.Servers.Single(s => s.Name == "lab"));
            Assert.AreEqual("", errors.ToString());
        }
        finally { await pipe.StopAsync(server); }
    });

    [TestMethod]
    public Task NativeViewerUsesTheSelectedServiceSignInAndRejectsStaleTabs() =>
        WithViewerServiceAsync(async (relay, registry, pipe, lab) =>
        {
            var source = await relay.MachineAsync();
            await using var hosting = await source.OpenAsync(Mapping.Create(true, "lab/web", 8443, relay.Ports.Reserve()), pipe.Token);
            var open = Request.ForViewer(lab, new(DesktopAction.Open, "web", 8443));
            async Task<PortalDocument> SetupAsync() =>
                JsonSerializer.Deserialize(await pipe.SendAsync(open), DesktopJson.Default.DesktopReply)!.Document!;
            var setup = await SetupAsync();
            Assert.AreEqual("test-user", setup.Screen.User);
            Assert.AreEqual("https", setup.Screen.SelectedProtocol);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => pipe.SendAsync(open with { Server = "other" }));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => pipe.SendAsync(open with { RelayOrigin = "https://changed.invalid/" }));
            var action = DesktopRequest.Select(setup, new("connect", "site.invalid", Protocol: "https"));
            Assert.AreEqual(Guid.Empty, action.Key);
            var result = await pipe.SendAsync(Request.ForViewer(lab, action));
            var ticket = JsonSerializer.Deserialize(result, DesktopJson.Default.DesktopReply)!.Ticket!;
            var bearer = await registry.Get("lab").Login.TokenAsync(pipe.Token);
            Assert.DoesNotContain(bearer, result);
            Assert.IsEmpty(relay.Profiles.Read(42).Logins);
            Assert.IsEmpty(mappings.Read());
            using var preview = new ClientWebSocket();
            await DesktopSocket.OpenAsync(preview, relay.Origin, ticket, relay.Transport, pipe.Token);
            var first = new byte[64];
            await RelayWire.ReadMessageAsync(preview, first, WebSocketMessageType.Binary, pipe.Token);
            Assert.AreEqual(Wisp.Continue, first[0]);
            relay.Clock.Advance(TimeSpan.FromMinutes(12));
            await relay.UntilAsync(() => relay.Sessions.Find(bearer) is null);
            Assert.AreEqual(setup.Screen.User, (await SetupAsync()).Screen.User);
            await pipe.SendAsync(new("logout"));
            await Assert.ThrowsAsync<WebSocketException>(() => RelayWire.WatchAsync(preview, pipe.Token));
            await pipe.SendAsync(Login("other") with { RelayOrigin = lab.Origin });
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => pipe.SendAsync(Request.ForViewer(lab, new(DesktopAction.Add, Value: "stale"))));
            Assert.IsEmpty(relay.Profiles.Read(73).Keys);
            Assert.IsFalse(events.Any(line => line.Contains(ticket.Proof, StringComparison.Ordinal) || line.Contains("site.invalid", StringComparison.Ordinal)));
        });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeViewerReconnectSurvivesServiceRestartButNotAccountReplacement(bool releasedGrant)
    {
        using var vault = new RelayTests.TestVault();
        await using var relay = await LoopbackRelay.StartAsync(vault: vault);
        var ct = relay.Token;
        var host = await relay.MachineAsync();
        await using var route = await host.OpenAsync(Mapping.Create(true, "lab/web", 22, relay.Ports.Reserve()), ct);
        LocalServerStatus selected;
        await using (var registered = OpenRelays(relay))
        await using (var service = CreateService(registered))
        {
            registered.Add("lab", relay.Origin.AbsoluteUri);
            if (releasedGrant)
            {
                var file = registered.Get("lab").Server.Credentials(stateDirectory.FullName, Cli.Credentials);
                Assert.IsNull(file.Read());
                var released = """{"access_token":"fixture","expires_at":null,"refresh_token":null,"refresh_expires_at":null}"""u8.ToArray();
                StateFile.WriteAtomically(file.FilePath, Cli.Credentials.Protect(released));
            }
            else
            {
                var expiring = new GitHubCredential("fixture", relay.Clock.GetUtcNow().AddSeconds(30), "renew-me");
                await service.ExecuteAsync(new("relay-login", SignIn: expiring, Server: "lab") { RelayOrigin = relay.Origin.AbsoluteUri }, ct);
            }
            selected = LocalStatus.Parse(await service.ExecuteAsync(new(LocalStatus.Command), ct)).Servers.Single();
            Assert.AreNotEqual(Guid.Empty, selected.SignInId);
            await service.ExecuteAsync(new("shutdown"), ct);
        }

        var reopen = Request.ForViewer(selected, new(DesktopAction.Open, "web", 22, "ssh"));
        for (var restart = 0; restart < 2; restart++)
        {
            await using var relays = OpenRelays(relay);
            await using var resumed = CreateService(relays);
            var setup = JsonSerializer.Deserialize(await resumed.ExecuteAsync(reopen, ct), DesktopJson.Default.DesktopReply)!.Document!;
            Assert.AreEqual("test-user", setup.Screen.User);
            if (!releasedGrant)
                Assert.AreEqual("rotated", relays.Get("lab").Server.Credentials(stateDirectory.FullName, Cli.Credentials).Read()!.RefreshToken);
            if (restart == 0) continue;
            var replacement = new GitHubCredential("other") { SignInId = selected.SignInId };
            await resumed.ExecuteAsync(new("relay-login", SignIn: replacement, Server: "lab") { RelayOrigin = selected.Origin }, ct);
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => resumed.ExecuteAsync(reopen, ct));
            Assert.Contains("sign-in changed", error.Message);
        }
    }

    [TestMethod]
    [DataRow("close")]
    [DataRow("logout")]
    [DataRow("replace")]
    public Task PendingViewerDoesNotBlockOtherTabsOrServiceControl(string change) =>
        WithViewerServiceAsync(async (relay, _, pipe, lab) =>
        {
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            relay.ViewerHandler = async (socket, ct) =>
            {
                waiting.SetResult();
                try { await RelayWire.WatchAsync(socket, ct); }
                finally { ended.SetResult(); }
            };
            using var tab = CancellationTokenSource.CreateLinkedTokenSource(pipe.Token);
            var open = Request.ForViewer(lab, new(DesktopAction.Open, "web", 22));
            var pending = pipe.SendAsync(open, tab.Token);
            await waiting.Task.WaitAsync(pipe.Token);
            relay.ViewerHandler = null;
            Assert.Contains("signed in", await pipe.SendAsync(new("status")));
            var keys = await pipe.SendAsync(Request.ForViewer(lab, new(DesktopAction.Keys)));
            Assert.AreEqual("test-user", JsonSerializer.Deserialize(keys, DesktopJson.Default.DesktopReply)!.Document!.Screen.User);
            Assert.IsFalse(pending.IsCompleted);
            if (change == "close")
            {
                await tab.CancelAsync();
                await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
            }
            else
            {
                var command = change == "logout" ? new Request("logout") : Login("other") with { RelayOrigin = lab.Origin };
                await pipe.SendAsync(command);
                var cancelled = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => pending);
                Assert.Contains("changing", cancelled.Message);
            }
            await ended.Task.WaitAsync(pipe.Token);
            Assert.Contains("running", await pipe.SendAsync(new("status")));
        });

    [TestMethod]
    public Task NativeKeyManagerReadsAFullProfileOverTheServicePipe() =>
        WithViewerServiceAsync(async (relay, _, pipe, lab) =>
        {
            var pins = Enumerable.Range(1, 128).Select(i => new HostPin(new string('a', 32), i, $"SHA256:{new string('b', 43)}")).ToArray();
            var keys = Enumerable.Range(1, 16).Select(i => new SshKey(Guid.NewGuid(), $"key-{i}", "vault", "one", new byte[535], false)).ToArray();
            relay.Profiles.Update(42, profile => profile with { Hosts = pins, Keys = keys });
            var wire = await pipe.SendAsync(Request.ForViewer(lab, new(DesktopAction.Keys)));
            var document = JsonSerializer.Deserialize(wire, DesktopJson.Default.DesktopReply)!.Document!;
            CollectionAssert.AreEqual(pins.Select(p => new PortalHost(p.Tunnel, p.Port, p.Fingerprint)).ToArray(), document.Screen.Hosts);
            CollectionAssert.AreEqual(keys.Select(k => k.Id).ToArray(), document.KeyIds);
        });

    private async Task WithRelayServiceAsync(Func<LoopbackRelay, RelayServers, TunnelService, Task> exercise)
    {
        await using var relay = await LoopbackRelay.StartAsync();
        await using var registry = OpenRelays(relay);
        await using var service = CreateService(registry);
        await exercise(relay, registry, service);
    }

    private static async Task<string> RunRelayCommandAsync(TunnelService service, LoopbackRelay relay, params string[] args)
    {
        var result = await Cli.CaptureAsync(args, service.ExecuteAsync, RelayActions(relay));
        Assert.AreEqual(0, result.Code, result.Error);
        return result.Output;
    }

    [TestMethod]
    public Task HostSelectsDifferentAddressesOnTheSameTargetPort() => WithRelayServiceAsync(async (relay, _, service) =>
    {
        await RegisterAsync(service, relay);
        var targetPort = relay.Ports.Reserve();
        using var first = new TcpListener(IPAddress.Loopback, targetPort);
        using var second = new TcpListener(IPAddress.Parse("127.0.0.2"), targetPort);
        first.Start();
        second.Start();
        await RunRelayCommandAsync(service, relay, "host", $"web:8080:{targetPort}");
        var route = await RunRelayCommandAsync(service, relay, "host", $"web:8081:{targetPort}", "--target-ip", "127.0.0.2");
        Assert.Contains($"lab/web:8081 -> 127.0.0.2:{targetPort}", route);

        var clientPort = relay.Ports.Reserve();
        await RunRelayCommandAsync(service, relay, "connect", $"web:8081:{clientPort}");
        await VerifyCliForwardAsync(relay, clientPort, second);
        var otherPort = relay.Ports.Reserve();
        await RunRelayCommandAsync(service, relay, "connect", $"web:8080:{otherPort}");
        await VerifyCliForwardAsync(relay, otherPort, first);
    });

    private static async Task VerifyCliForwardAsync(LoopbackRelay relay, int port, TcpListener app)
    {
        using var caller = new TcpClient();
        await caller.ConnectAsync(IPAddress.Loopback, port, relay.Token);
        using var accepted = await app.AcceptTcpClientAsync(relay.Token);
        await RelayTests.RoundTripAsync(caller.GetStream(), accepted.GetStream(), relay.Token);
    }

    [TestMethod]
    public Task FirstRelaySupportsTheShortCliFromRegistrationThroughRemoval() => WithRelayServiceAsync(async (relay, registry, service) =>
    {
        Task<string> Run(params string[] args) => RunRelayCommandAsync(service, relay, args);
        Assert.Contains("server add", (await Cli.CaptureAsync(["login"], service.ExecuteAsync)).Error);
        Assert.Contains("Signed in to default", await Run("server", "add", relay.Origin.AbsoluteUri));
        Assert.Contains("(default)", await Run("server", "list"));
        var duplicate = await Cli.CaptureAsync(["server", "add", "https://different.invalid"], service.ExecuteAsync);
        Assert.Contains("server add NAME", duplicate.Error);
        Assert.AreEqual(relay.Origin, registry.All.Single().Server.Origin);
        Assert.AreEqual("default/web", (await Run("create", "web")).Trim());
        using var app = new TcpListener(IPAddress.Loopback, 0);
        app.Start();
        var port = relay.Ports.Reserve();
        await Run("host", $"web:8080:{((IPEndPoint)app.LocalEndpoint).Port}");
        await Run("connect", $"web:8080:{port}");
        Assert.Contains("8080", await Run("list"));
        await VerifyCliForwardAsync(relay, port, app);
        await Run("disconnect", "web:8080");
        await Run("unhost", "web:8080");
        Assert.Contains("Deleted default/web", await Run("delete", "web"));
        await Run("logout");
        Assert.Contains("Signed in", await Run("login"));
        await Run("server", "remove");
        Assert.IsEmpty(registry.All);
    });

    [TestMethod]
    public Task DefaultLoginStaysWithTheSelectedAliasWhenTheDefaultChangesDuringAuthorization() =>
        WithRelayServiceAsync(async (relay, registry, service) =>
        {
            registry.Add("one", relay.Origin.AbsoluteUri);
            registry.Add("two", relay.Origin.AbsoluteUri);
            var actions = Cli.NoLocalActions with
            {
                Login = async (_, _, ct) =>
                {
                    await service.ExecuteAsync(new("server-default", Server: "two"), ct);
                    return new("fixture");
                }
            };
            var result = await Cli.CaptureAsync(["login"], service.ExecuteAsync, actions);
            Assert.AreEqual(0, result.Code, result.Error);
            Assert.IsTrue(registry.Get("one").Login.SignedIn);
            Assert.IsFalse(registry.Get("two").Login.SignedIn);
            await registry.Get("two").Login.ReplaceAsync(new("other"), relay.Token);
            var listing = await TunnelListing.ReadAsync(registry.All, relay.Token);
            Assert.IsEmpty(listing.Tunnels);
            Assert.AreEqual("test-user", listing.Accounts["one"]);
            Assert.AreEqual("other-user", listing.Accounts["two"]);
            await service.ExecuteAsync(new("logout"), relay.Token);
            Assert.IsTrue(registry.All.All(r => !r.Login.SignedIn));
            Assert.IsEmpty((await TunnelListing.ReadAsync(registry.All, relay.Token)).Accounts);
        });

    [TestMethod]
    public Task CancelledRelaySignInLeavesRegistrationReadyForManualLogin() => WithRelayServiceAsync(async (relay, registry, service) =>
    {
        var actions = Cli.NoLocalActions with
        {
            Login = (_, options, _) =>
            {
                Assert.AreEqual(new LoginOptions(false, false), options);
                throw new OperationCanceledException();
            }
        };
        string[] add = ["server", "add", "lab", relay.Origin.AbsoluteUri, "--no-browser", "--no-clipboard"];
        var cancelled = await Cli.CaptureAsync(add, service.ExecuteAsync, actions);
        Assert.AreEqual(1, cancelled.Code);
        Assert.Contains("cancelled", cancelled.Error);
        Assert.Contains("login --server lab", cancelled.Error);
        Assert.IsFalse(registry.Get("lab").Login.SignedIn);
        Assert.Contains("already exists", (await Cli.CaptureAsync(add, service.ExecuteAsync)).Error);

        var retry = await Cli.CaptureAsync(["login", "--server", "lab"], service.ExecuteAsync, RelayActions(relay));
        Assert.AreEqual(0, retry.Code, retry.Error);
        Assert.Contains(relay.Origin.AbsoluteUri, retry.Output);
        Assert.IsTrue(registry.Get("lab").Login.SignedIn);
    });

    [TestMethod]
    public async Task RelayRegistrationUsesIsolatedCredentialsAndSurvivesServiceRestart()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        var ct = relay.Token;
        await using (var registered = OpenRelays(relay))
        await using (var service = CreateService(registered))
        {
            await RegisterAsync(service, relay);
            Assert.IsTrue(LocalStatus.Parse(await service.ExecuteAsync(new(LocalStatus.Command), ct)).SignedIn);
            Assert.AreEqual("lab/web", await service.ExecuteAsync(new("relay-create", "web", Server: "lab"), ct));
            Assert.Contains("lab/web", await service.ExecuteAsync(new("list"), ct));
            var route = new Request("host", "relay/lab/web", 8080, 3000);
            await service.ExecuteAsync(route, ct);
            await service.ExecuteAsync(route with { TunnelPort = 443, LocalPort = 3443 }, ct);
            await service.ExecuteAsync(route with { TunnelPort = 22, LocalPort = 3022 }, ct);
            await service.ExecuteAsync(new("unhost", "host:relay/lab/web:443"), ct);
            var switchUser = new Request("relay-login", Server: "lab", SignIn: new("other")) { RelayOrigin = relay.Origin.AbsoluteUri };
            Assert.Contains("mappings", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ExecuteAsync(switchUser, ct))).Message);
            var inUse = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ExecuteAsync(new("server-remove", Server: "lab"), ct));
            Assert.Contains("unhost", inUse.Message);
            Assert.Contains("disconnect", inUse.Message);
            await service.ExecuteAsync(new("shutdown"), ct);
        }
        void AssertOfflinePorts() => Assert.IsTrue(relay.Registry.List(42) is
            [{ Hosted: false, Ports: [], PortTraffic: [{ Port: 22 }, { Port: 8080 }] }]);
        AssertOfflinePorts();
        await relay.RestartAsync();
        AssertOfflinePorts();
        await using var reloaded = OpenRelays(relay);
        await using var restored = CreateService(reloaded);
        await relay.UntilAsync(() => events.Count(e => e == "Restored host mapping.") == 2);
        Assert.IsTrue(relay.Registry.List(42).Single().Ports is [22, 8080]);
        Assert.Contains("signed in", await restored.ExecuteAsync(new("server-list"), ct));
        await restored.ExecuteAsync(new("logout"), ct);
        AssertOfflinePorts();
        Assert.IsFalse(reloaded.Get("lab").Login.SignedIn);
        Assert.Contains("signed out", await restored.ExecuteAsync(new("server-list"), ct));
        Assert.IsEmpty(mappings.Read());
        await restored.ExecuteAsync(new("server-remove", Server: "lab"), ct);
        Assert.IsEmpty(reloaded.All);
        Assert.DoesNotContain("fixture", string.Join('\n', events));
    }

    private static async Task RegisterAsync(TunnelService service, LoopbackRelay relay)
    {
        Task<(int Code, string Output, string Error)> Command(params string[] args) => Cli.CaptureAsync(args, service.ExecuteAsync);
        foreach (var bad in new[] { "user@example.test", "http://not-tls", "https://example.test/path", "https://user@host", "https://example.test/?secret",
            "https://relay.test#fragment", "https://", "https://test.invalid\\path" })
            Assert.Contains("HTTPS", (await Command("server", "add", "lab", bad)).Error);
        var output = await RunRelayCommandAsync(service, relay, "server", "add", "lab", relay.Origin.AbsoluteUri);
        Assert.Contains($"Authorize only if you trust {relay.Origin.AbsoluteUri}", output);
        Assert.Contains("Signed in to lab", output);
        Assert.DoesNotContain("login --server lab", output);
        Assert.DoesNotContain("fixture", output);
        Assert.Contains("already exists", (await Command("server", "add", "lab", "https://other.example")).Error);
    }

    private static LocalActions RelayActions(LoopbackRelay relay) => Cli.NoLocalActions with
    {
        Login = (output, options, ct) =>
        {
            Assert.AreEqual(new LoginOptions(true, true), options);
            return new DeviceLogin(relay.GitHub, (_, _) => Task.CompletedTask).SignInAsync(output, ct);
        }
    };
}
