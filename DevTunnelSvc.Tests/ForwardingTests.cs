using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Json;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Microsoft.DevTunnels.Connections;
using Microsoft.DevTunnels.Connections.Messages;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Events;
using Microsoft.DevTunnels.Ssh.Messages;
using Microsoft.DevTunnels.Ssh.Tcp;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed class ForwardingTests : IDisposable
{
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
    private readonly TestPorts testPorts = new();
    private CancellationToken Token => timeout.Token;
    public void Dispose() { testPorts.Dispose(); timeout.Dispose(); }

    [TestMethod]
    public void ParallelFixturesCannotClaimAPortBetweenListenerRestarts()
    {
        using var other = new TestPorts();
        var port = testPorts.Reserve();
        using var first = Listen(port);
        first.Stop();
        Assert.ThrowsExactly<SocketException>(() => other.Reserve(port));
        using var restarted = Listen(port);
    }

    [TestMethod]
    [DataRow(null, null, "auto")]
    [DataRow("http", null, "http")]
    [DataRow(null, "https", "https")]
    [DataRow("https", "https", "https")]
    [DataRow("https", "http", "https")]
    [DataRow("auto", "https", "auto")]
    public async Task HostMapsARelayChannelToTheTargetWithoutBindingTheTunnelPort(string? requested, string? existing, string expected)
    {
        using var ports = new HostPorts();
        using var peer = new RelayPeer();
        var relayed = peer.OpenHostChannels(requestEncryption: false);
        using var handler = Api([ports.TunnelPort], hosting: true, existingProtocol: existing, expectedProtocol: expected);
        await using var backend = peer.Backend(handler);
        await using var host = await ports.HostAsync(backend, requested, Token);
        await relayed.WaitForForwardedPortAsync(ports.TunnelPort, Token);
        using var channel = await relayed.ConnectToForwardedPortAsync(ports.TunnelPort, Token);
        Assert.IsNotNull(channel);
        using var app = await ports.Target.AcceptTcpClientAsync(Token);
        await RoundTripAsync(channel, app.GetStream(), Token);
        // The SDK's forwarder owns v2 channels; the host must not connect the same channel again.
        ports.AssertOnlyTargetConnected();
    }

    [TestMethod]
    public async Task ClientListensOnExactlyTheRequestedPortAndRefusesOtherTunnelPorts()
    {
        var ct = Token;
        using var target = Listen();
        using var occupied = Listen();
        using var selection = Listen(testPorts.Reserve());
        var localPort = Port(selection);
        var tunnelPort = Port(occupied);
        using var peer = new RelayPeer();
        using var handler = Api([tunnelPort]);
        var events = new ConcurrentQueue<string>();
        await using var backend = peer.Backend(handler, events.Enqueue);
        var opening = backend.OpenAsync(Mapping.Create(false, "blue-tunnel.use2", tunnelPort, localPort), ct);
        await peer.Authenticated.Task.WaitAsync(ct);
        Assert.IsNull(await peer.Ports.ForwardFromRemotePortAsync(IPAddress.Loopback, Port(target), "127.0.0.1", Port(target), ct));
        selection.Stop();
        using var forwarding = await peer.Ports.ForwardFromRemotePortAsync(IPAddress.Loopback, tunnelPort, "127.0.0.1", Port(target), ct);
        Assert.IsNotNull(forwarding);
        await using var client = await opening.WaitAsync(ct);
        Assert.AreEqual("Connected", client.State);
        using var caller = new TcpClient();
        await caller.ConnectAsync(IPAddress.Loopback, localPort, ct);
        using var app = await target.AcceptTcpClientAsync(ct);
        await RoundTripAsync(caller.GetStream(), app.GetStream(), ct);
        Assert.IsFalse(occupied.Pending());
        forwarding.Dispose();
        while (client.State == "Connected")
            await Task.Delay(20, ct);
        Assert.AreEqual("WaitingForPort", client.State);
        await client.DisposeAsync();
        var history = string.Join('\n', events);
        Assert.Contains("client relay:", history);
        Assert.Contains(" -> Connected.", history);
        Assert.Contains(" -> Disconnected", history);
        Assert.DoesNotContain("blue-tunnel", history);
        Assert.DoesNotContain("local-test", history);
        using var stopped = new TcpClient();
        await Assert.ThrowsExactlyAsync<SocketException>(() => stopped.ConnectAsync(IPAddress.Loopback, localPort, ct).AsTask());
    }

    internal static async Task ReachAppAsync(TcpListener app, int port, CancellationToken ct)
    {
        using var caller = new TcpClient();
        await caller.ConnectAsync(IPAddress.Loopback, port, ct);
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
    public async Task DroppedClientFindsTheNewHostEndpointAndRebindsItsOriginalListener()
    {
        using var target = Listen();
        using var port = Listen();
        var map = Mapping.Create(false, "blue-tunnel.use2", Port(port), testPorts.Reserve());
        using var first = new RelayPeer();
        using var next = new RelayPeer();
        var endpoint = "wss://relay.invalid/client";
        const string replacement = "wss://relay.invalid/replacement";
        first.Endpoints.Add(new(replacement), next);
        using var api = Api([map.TunnelPort], clientEndpoint: () => Volatile.Read(ref endpoint));
        await using var backend = first.Backend(api);
        var offline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = Track(map, backend, message =>
        {
            if (message.StartsWith("Retrying client mapping:", StringComparison.Ordinal)) offline.TrySetResult();
        });

        async Task ReachTarget(RelayPeer peer)
        {
            await peer.Authenticated.Task.WaitAsync(Token);
            using var forwarding = await peer.Ports.ForwardFromRemotePortAsync(IPAddress.Loopback, map.TunnelPort, "127.0.0.1", Port(target), Token);
            Assert.IsNotNull(forwarding);
            using var caller = new TcpClient();
            await caller.ConnectAsync(IPAddress.Loopback, map.LocalPort, Token);
            using var app = await target.AcceptTcpClientAsync(Token);
            await RoundTripAsync(caller.GetStream(), app.GetStream(), Token);
        }

        await ReachTarget(first);
        first.Unreachable = true;
        await first.DisconnectAsync(Token);
        await offline.Task.WaitAsync(Token);
        Volatile.Write(ref endpoint, replacement);
        await ReachTarget(next);
    }

    private static MappingSession Track(Mapping map, TunnelBackend backend, Action<string> write, ILiveTunnel? connected = null) =>
        new(map, ct => backend.OpenAsync(map, ct), (interval, ct) =>
        {
            Assert.AreEqual(TimeSpan.FromSeconds(30), interval);
            return Task.Delay(20, ct);
        }, write, connected);

    [TestMethod]
    public async Task RejectedHostForwardIsNotReportedAsAConnectedHost()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var port = Listen();
        using var peer = new RelayPeer { RejectedPort = Port(port) };
        using var handler = Api([Port(port)], hosting: true);
        await using var backend = new TunnelBackend(() => Task.FromResult("host"), handler, peer);
        var error = await Assert.ThrowsExactlyAsync<IOException>(() =>
            backend.OpenAsync(Mapping.Create(true, "blue-tunnel.use2", Port(port), 3000), limit.Token));
        Assert.Contains($"rejected tunnel port {Port(port)}", error.Message);
    }

    [TestMethod]
    public async Task BindFailureRejectsTheMappingInsteadOfPickingANearbyPort()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        using var conflict = Listen();
        using var tunnelPort = Listen();
        using var peer = new RelayPeer();
        using var handler = Api([Port(tunnelPort)]);
        await using var backend = peer.Backend(handler);
        var opening = backend.OpenAsync(Mapping.Create(false, "blue-tunnel.use2", Port(tunnelPort), Port(conflict)), ct);
        await peer.Authenticated.Task.WaitAsync(ct);
        var announcement = peer.Ports.ForwardFromRemotePortAsync(IPAddress.Loopback, Port(tunnelPort), "127.0.0.1", Port(conflict), ct);
        var error = await Assert.ThrowsExactlyAsync<IOException>(() => opening.WaitAsync(ct));
        Assert.Contains($"localhost:{Port(conflict)}", error.Message);
        Assert.IsInstanceOfType<SocketException>(error.InnerException);
        // The rejected request can race the failing client's disposal of its SSH session.
        try { using var rejected = await announcement; Assert.IsNull(rejected); }
        catch (SshConnectionException) when (opening.IsFaulted) { }
    }

    [TestMethod]
    public async Task EncryptedSdkClientAndHostForwardBytesAcrossThreeIndependentPorts()
    {
        var ct = Token;
        const int tunnelPort = 22; // Relay port only; neither peer binds a privileged local port.
        using var appListener = Listen();
        using var reservation = Listen(testPorts.Reserve());
        var listenPort = Port(reservation);
        List<string> hostKeys = [];
        using var hostPeer = new RelayPeer();
        using var clientPeer = new RelayPeer(encrypted: true);
        var relayed = hostPeer.OpenHostChannels(requestEncryption: true);
        using var hostApi = Api([tunnelPort], hosting: true, hostKeys: hostKeys);
        using var clientApi = Api([tunnelPort], hostKeys: hostKeys);
        await using var hostBackend = new TunnelBackend(() => Task.FromResult("host"), hostApi, hostPeer);
        await using var clientBackend = new TunnelBackend(() => Task.FromResult("client"), clientApi, clientPeer);
        await using var host = await hostBackend.OpenAsync(Mapping.Create(true, "blue-tunnel.use2", tunnelPort, Port(appListener)), ct);
        Assert.IsNotEmpty(hostKeys);
        var opening = clientBackend.OpenAsync(Mapping.Create(false, "blue-tunnel.use2", tunnelPort, listenPort), ct);
        await clientPeer.Authenticated.Task.WaitAsync(ct);
        reservation.Stop();
        using var announced = await clientPeer.Ports.StreamFromRemotePortAsync(IPAddress.Loopback, tunnelPort, ct);
        Assert.IsNotNull(announced);
        var incoming = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        announced.StreamOpened += (_, stream) => incoming.TrySetResult(stream);
        await using var connected = await opening.WaitAsync(ct);
        using var caller = new TcpClient();
        await caller.ConnectAsync(IPAddress.Loopback, listenPort, ct);
        using var clientChannel = await incoming.Task.WaitAsync(ct);
        using var hostChannel = await relayed.ConnectToForwardedPortAsync(tunnelPort, ct);
        Assert.IsNotNull(hostChannel);
        using var forwarding = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pump = Task.WhenAll(hostChannel.CopyToAsync(clientChannel, forwarding.Token), clientChannel.CopyToAsync(hostChannel, forwarding.Token));
        try
        {
            using var app = await appListener.AcceptTcpClientAsync(ct);
            await RoundTripAsync(caller.GetStream(), app.GetStream(), ct);
        }
        finally
        {
            await forwarding.CancelAsync();
            clientChannel.Dispose();
            hostChannel.Dispose();
            try { await pump.WaitAsync(ct); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException) { }
        }
    }

    [TestMethod]
    public async Task PerClientRelayHostForwardsOnlyTheMappedPortToTheTarget()
    {
        var ct = Token;
        using var ports = new HostPorts(testPorts.Reserve());
        using var relay = new PerClientRelay();
        using var handler = Api([ports.TunnelPort], hosting: true);
        await using var backend = relay.Backend(handler);
        await using var host = await ports.HostAsync(backend, null, ct);
        var forwarding = await relay.ConnectClientAsync(ct);
        await forwarding.WaitForForwardedPortAsync(ports.TunnelPort, ct);
        using var channel = await forwarding.ConnectToForwardedPortAsync(ports.TunnelPort, ct);
        using var app = await ports.Target.AcceptTcpClientAsync(ct);
        await RoundTripAsync(channel, app.GetStream(), ct);
        // The management API also lists port 1, which must not reach the client.
        CollectionAssert.AreEqual(new int?[] { ports.TunnelPort }, forwarding.RemoteForwardedPorts.Select(p => p.RemotePort).ToArray());
        ports.AssertOnlyTargetConnected();
        using var remaining = await forwarding.ConnectToForwardedPortAsync(ports.TunnelPort, ct);
        using var remainingApp = await ports.Target.AcceptTcpClientAsync(ct);

        // The target closing a connection ends the client's channel, and a refused one closes it at once.
        app.Dispose();
        Assert.AreEqual(0, await channel.ReadAsync(new byte[1], ct));
        ports.Target.Stop();
        using var refused = await forwarding.ConnectToForwardedPortAsync(ports.TunnelPort, ct);
        Assert.AreEqual(0, await refused.ReadAsync(new byte[1], ct));
        // Removing the host mapping leaves the relay and closes the connections that are still open.
        await host.DisposeAsync();
        Assert.AreEqual(0, await remainingApp.GetStream().ReadAsync(new byte[1], ct));
        await relay.HostClosed.WaitAsync(ct);
    }

    [TestMethod]
    public async Task PerClientRelayHostAddsAndRemovesAPortWithoutInterruptingAnother()
    {
        await using var tunnel = new TwoPortTunnel<PerClientRelay>(new());
        await AddAndRemoveASecondPortAsync(tunnel, tunnel.Relay.ConnectClientAsync);
        await tunnel.Relay.HostClosed.WaitAsync(Token);
    }

    [TestMethod]
    public async Task RelayHostAddsAndRemovesAPortWithoutInterruptingAnother()
    {
        await using var tunnel = new TwoPortTunnel<RelayPeer>(new());
        var relayed = tunnel.Relay.OpenHostChannels(requestEncryption: false);
        await AddAndRemoveASecondPortAsync(tunnel, _ => Task.FromResult(relayed));
    }

    [TestMethod]
    public async Task APortTheRelayRejectsLeavesTheTunnelsOtherPortHosted()
    {
        var ct = Token;
        await using var tunnel = new TwoPortTunnel<RelayPeer>(new());
        tunnel.Relay.RejectedPort = tunnel.Web.TunnelPort;
        var relayed = tunnel.Relay.OpenHostChannels(requestEncryption: false);
        await using var kept = await tunnel.Ssh.HostAsync(tunnel.Backend, null, ct);
        var rejected = await Assert.ThrowsExactlyAsync<IOException>(() => tunnel.Web.HostAsync(tunnel.Backend, null, ct));
        Assert.Contains($"rejected tunnel port {tunnel.Web.TunnelPort}", rejected.Message);
        await tunnel.Ssh.RoundTripThroughAsync(relayed, ct);
        // The rejected port left no route behind, so hosting it succeeds once the relay accepts it.
        tunnel.Relay.RejectedPort = null;
        await using var accepted = await tunnel.Web.HostAsync(tunnel.Backend, null, ct);
        await tunnel.Web.RoundTripThroughAsync(relayed, ct);
        await accepted.DisposeAsync();
        await kept.DisposeAsync();
        await tunnel.Relay.HostClosed.WaitAsync(ct);
    }

    // Removing one of a tunnel's host mappings withdraws only its port and closes only its connections.
    private async Task AddAndRemoveASecondPortAsync<TRelay>(TwoPortTunnel<TRelay> tunnel, Func<CancellationToken, Task<PortForwardingService>> reachHost)
        where TRelay : OfflineRelay
    {
        var ct = Token;
        await using var first = await tunnel.Ssh.HostAsync(tunnel.Backend, null, ct);
        var forwarding = await reachHost(ct);
        await forwarding.WaitForForwardedPortAsync(tunnel.Ssh.TunnelPort, ct);
        using var sshChannel = await forwarding.ConnectToForwardedPortAsync(tunnel.Ssh.TunnelPort, ct);
        using var sshApp = await tunnel.Ssh.Target.AcceptTcpClientAsync(ct);

        // The second mapping adds its port over the same relay connection while the first one stays open.
        await using var second = await tunnel.Web.HostAsync(tunnel.Backend, null, ct);
        await forwarding.WaitForForwardedPortAsync(tunnel.Web.TunnelPort, ct);
        using var webChannel = await forwarding.ConnectToForwardedPortAsync(tunnel.Web.TunnelPort, ct);
        using var webApp = await tunnel.Web.Target.AcceptTcpClientAsync(ct);
        await RoundTripAsync(webChannel, webApp.GetStream(), ct);
        Assert.AreEqual(1, tunnel.Relay.HostConnections);

        var withdrawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        forwarding.RemoteForwardedPorts.PortRemoved += (_, e) => { if (e.Port.RemotePort == tunnel.Web.TunnelPort) withdrawn.TrySetResult(); };
        await second.DisposeAsync();
        await withdrawn.Task.WaitAsync(ct);
        Assert.AreEqual(0, await webChannel.ReadAsync(new byte[1], ct));
        Assert.AreEqual(0, await webApp.GetStream().ReadAsync(new byte[1], ct));
        await RoundTripAsync(sshChannel, sshApp.GetStream(), ct);
        // The remaining port stays forwarded for new connections too, and a client that connects later is offered only it.
        await tunnel.Ssh.RoundTripThroughAsync(forwarding, ct);
        var later = await reachHost(ct);
        await tunnel.Ssh.RoundTripThroughAsync(later, ct);
        CollectionAssert.AreEqual(new int?[] { tunnel.Ssh.TunnelPort }, later.RemoteForwardedPorts.Select(p => p.RemotePort).ToArray());
        tunnel.Ssh.AssertOnlyTargetConnected();
        tunnel.Web.AssertOnlyTargetConnected();
        await first.DisposeAsync();
    }

    [TestMethod]
    public async Task HostMappingsOfATunnelRestoredTogetherShareOneRelayConnection()
    {
        var ct = Token;
        await using var tunnel = new TwoPortTunnel<PerClientRelay>(new());
        var hosts = await Task.WhenAll(tunnel.Ssh.HostAsync(tunnel.Backend, null, ct), tunnel.Web.HostAsync(tunnel.Backend, null, ct));
        Assert.AreEqual(1, tunnel.Relay.HostConnections);
        var forwarding = await tunnel.Relay.ConnectClientAsync(ct);
        await forwarding.WaitForForwardedPortAsync(tunnel.Ssh.TunnelPort, ct);
        await forwarding.WaitForForwardedPortAsync(tunnel.Web.TunnelPort, ct);
        foreach (var host in hosts) await host.DisposeAsync();
        await tunnel.Relay.HostClosed.WaitAsync(ct);
    }

    [TestMethod]
    public async Task HostingAPortReconnectsEveryPortOfATunnelWhoseRelayConnectionEnded()
    {
        var ct = Token;
        await using var tunnel = new TwoPortTunnel<PerClientRelay>(new());
        await using var first = await tunnel.Ssh.HostAsync(tunnel.Backend, null, ct);
        await EndConnectionAsync(tunnel.Relay, first, ct);

        // A failed reconnection keeps the tunnel's routes for the next attempt.
        await Assert.ThrowsExactlyAsync<WebSocketException>(() => tunnel.Web.HostAsync(tunnel.Backend, null, ct));
        Assert.AreEqual("Disconnected", first.State);
        tunnel.Relay.Unreachable = false;
        await using var second = await tunnel.Web.HostAsync(tunnel.Backend, null, ct);
        Assert.AreEqual("Connected", first.State);
        Assert.AreEqual(2, tunnel.Relay.HostConnections);
        var forwarding = await tunnel.Relay.ConnectClientAsync(ct);
        await tunnel.Ssh.RoundTripThroughAsync(forwarding, ct);
        await tunnel.Web.RoundTripThroughAsync(forwarding, ct);
        // The process's hosts share one relay endpoint: deleting the ended host's registration must not follow its replacement's.
        var endpoints = string.Join(' ', tunnel.Requests.Where(r => r.Contains("/endpoints/", StringComparison.Ordinal)).Select(r => r.Split(' ')[0]));
        Assert.DoesNotContain("PUT PUT", endpoints);
        Assert.EndsWith("PUT", endpoints);
    }

    [TestMethod]
    public async Task DroppedHostWaitsForAvailabilityThenRestoresBothRoutesOnOneConnection()
    {
        await using var tunnel = new TwoPortTunnel<PerClientRelay>(new());
        var occupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(string message)
        {
            if (message.StartsWith("Retrying host mapping: InvalidOperationException", StringComparison.Ordinal)) occupied.TrySetResult();
        }
        var first = await tunnel.Ssh.HostAsync(tunnel.Backend, null, Token);
        await using var ssh = Track(tunnel.Ssh.Map(null), tunnel.Backend, Observe, first);
        await using var web = Track(tunnel.Web.Map(null), tunnel.Backend, Observe, await tunnel.Web.HostAsync(tunnel.Backend, null, Token));
        tunnel.ReportedHosts = 1;
        await EndConnectionAsync(tunnel.Relay, first, Token);
        tunnel.Relay.Unreachable = false;
        await occupied.Task.WaitAsync(Token);
        Assert.AreEqual(1, tunnel.Relay.HostConnections);
        tunnel.ReportedHosts = 0;
        var forwarding = await tunnel.Relay.ConnectClientAsync(Token);
        await tunnel.Ssh.RoundTripThroughAsync(forwarding, Token);
        await tunnel.Web.RoundTripThroughAsync(forwarding, Token);
        Assert.AreEqual(2, tunnel.Relay.HostConnections);
    }

    [TestMethod]
    public async Task PerClientRelayHostRemovesThePortsOfAnEndedConnection()
    {
        await using var tunnel = new TwoPortTunnel<PerClientRelay>(new());
        await RemoveThePortsOfAnEndedConnectionAsync(tunnel);
    }

    [TestMethod]
    public async Task RelayHostRemovesThePortsOfAnEndedConnection()
    {
        await using var tunnel = new TwoPortTunnel<RelayPeer>(new());
        tunnel.Relay.OpenHostChannels(requestEncryption: false);
        await RemoveThePortsOfAnEndedConnectionAsync(tunnel);
    }

    // Unhosting and stopping the service must not depend on the relay connection the ports shared.
    private async Task RemoveThePortsOfAnEndedConnectionAsync<TRelay>(TwoPortTunnel<TRelay> tunnel) where TRelay : OfflineRelay
    {
        var ct = Token;
        await using var ssh = await tunnel.Ssh.HostAsync(tunnel.Backend, null, ct);
        await using var web = await tunnel.Web.HostAsync(tunnel.Backend, null, ct);
        await EndConnectionAsync(tunnel.Relay, ssh, ct);
        await web.DisposeAsync();
        await ssh.DisposeAsync();
    }

    // A relay's reason for closing can be lost, so it refuses connections until the host gives up reconnecting.
    private static async Task EndConnectionAsync(OfflineRelay relay, ILiveTunnel host, CancellationToken ct)
    {
        relay.Unreachable = true;
        await relay.DisconnectAsync(ct);
        while (host.State != "Disconnected") await Task.Delay(10, ct);
    }

    private static TcpListener Listen(int port = 0)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        return listener;
    }
    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static HttpStub Api(int[] ports, bool hosting = false, List<string>? hostKeys = null, string? existingProtocol = null, string expectedProtocol = "auto",
        ConcurrentQueue<string>? requests = null, Func<string>? clientEndpoint = null, Func<int>? hostCount = null)
    {
        string Endpoint() => JsonSerializer.Serialize(new
        {
            connectionMode = "TunnelRelay",
            hostId = "local-test",
            hostRelayUri = "wss://relay.invalid/host",
            clientRelayUri = clientEndpoint?.Invoke() ?? "wss://relay.invalid/client",
            hostPublicKeys = hostKeys
        });
        // Port 1 is configured outside the test and must never be forwarded.
        Dictionary<int, string> protocols = existingProtocol is null ? [] : new() { [ports[0]] = existingProtocol };
        string ListPorts() => "[" + string.Join(',', protocols.Select(p => $$"""{"portNumber":{{p.Key}},"protocol":"{{p.Value}}","description":"keep","labels":["existing"]}""")
            .Prepend("""{"portNumber":1}""")) + "]";
        var scope = hosting ? "host" : "connect";
        return new(async (r, ct) =>
        {
            requests?.Enqueue($"{r.Method} {r.RequestUri!.AbsolutePath}");
            if (r.Method == HttpMethod.Get)
            {
                var query = System.Web.HttpUtility.ParseQueryString(r.RequestUri!.Query);
                Assert.AreEqual(scope, query["tokenScopes"]);
                Assert.AreEqual("True", query["includePorts"], true);
                var status = JsonSerializer.Serialize(new { hostConnectionCount = hostCount?.Invoke() ?? 0 });
                return HttpStub.Json($$"""{"tunnelId":"blue-tunnel","clusterId":"use2","accessTokens":{"{{scope}}":"test-token"},"status":{{status}},"ports":{{ListPorts()}},"endpoints":[{{Endpoint()}}]}""");
            }
            if (r.Method == HttpMethod.Put)
            {
                if (r.RequestUri!.AbsolutePath.Contains("/ports/", StringComparison.Ordinal))
                {
                    Assert.IsTrue(hosting, "Clients must not configure tunnel ports.");
                    var body = JsonElement.Parse(await r.Content!.ReadAsStringAsync(ct));
                    var port = body.GetProperty("portNumber").GetInt32();
                    Assert.Contains(port, ports);
                    var configured = protocols.GetValueOrDefault(port);
                    Assert.AreNotEqual(expectedProtocol, configured, "Do not rewrite an already configured port.");
                    Assert.Contains("*", r.Headers.GetValues(configured is null ? "If-None-Match" : "If-Match"));
                    var fields = body.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).Select(p => p.Name);
                    Assert.AreEqual("portNumber,protocol", string.Join(',', fields.Order(StringComparer.Ordinal)), "Do not overwrite unrelated port settings.");
                    protocols[port] = body.GetProperty("protocol").GetString()!;
                    Assert.AreEqual(expectedProtocol, protocols[port]);
                    return HttpStub.Json(body.GetRawText());
                }
                Assert.IsTrue(protocols.Count > 0 && protocols.Values.All(p => p == expectedProtocol), "Configure the port before opening the relay endpoint.");
                if (hostKeys is not null)
                {
                    var body = JsonElement.Parse(await r.Content!.ReadAsStringAsync(ct));
                    hostKeys.AddRange(body.GetProperty("hostPublicKeys").EnumerateArray().Select(k => k.GetString()!));
                }
                return HttpStub.Json(Endpoint());
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        })
        { AllowAutoRedirect = false };
    }

    // A host's target, and a local listener on the tunnel port's number that no host may connect to.
    private sealed class HostPorts(int targetPort = 0) : IDisposable
    {
        private readonly TcpListener namesake = Listen();
        public TcpListener Target { get; } = Listen(targetPort);
        public int TunnelPort => Port(namesake);
        internal Mapping Map(string? protocol) => Mapping.Create(true, "blue-tunnel.use2", TunnelPort, Port(Target), protocol);

        public async Task<ILiveTunnel> HostAsync(TunnelBackend backend, string? protocol, CancellationToken ct)
        {
            var host = await backend.OpenAsync(Map(protocol), ct);
            Assert.AreEqual("Connected", host.State);
            return host;
        }

        // A connection to the forwarded tunnel port reaches the target, and data flows both ways.
        public async Task RoundTripThroughAsync(PortForwardingService forwarding, CancellationToken ct)
        {
            await forwarding.WaitForForwardedPortAsync(TunnelPort, ct);
            using var channel = await forwarding.ConnectToForwardedPortAsync(TunnelPort, ct);
            using var app = await Target.AcceptTcpClientAsync(ct);
            await RoundTripAsync(channel, app.GetStream(), ct);
        }

        // Each relayed connection reaches the target exactly once.
        public void AssertOnlyTargetConnected()
        {
            Assert.IsFalse(Target.Pending());
            Assert.IsFalse(namesake.Pending());
        }

        public void Dispose()
        {
            Target.Stop();
            namesake.Stop();
        }
    }

    // Two ports of one tunnel, each hosted to its own local target through an offline relay that this owns.
    private sealed class TwoPortTunnel<TRelay> : IAsyncDisposable where TRelay : OfflineRelay
    {
        private readonly HttpStub api;
        public TRelay Relay { get; }
        public HostPorts Ssh { get; } = new();
        public HostPorts Web { get; } = new();
        public TunnelBackend Backend { get; }
        public ConcurrentQueue<string> Requests { get; } = new();
        public int ReportedHosts { get; set; }

        public TwoPortTunnel(TRelay relay)
        {
            Relay = relay;
            api = Api([Ssh.TunnelPort, Web.TunnelPort], hosting: true, requests: Requests, hostCount: () => ReportedHosts);
            Backend = relay.Backend(api);
        }

        public async ValueTask DisposeAsync()
        {
            await Backend.DisposeAsync();
            api.Dispose();
            Ssh.Dispose();
            Web.Dispose();
            Relay.Dispose();
        }
    }

    // Each relay connection is a loopback pair; a subclass serves the relay's side of the protocol it negotiates.
    private abstract class OfflineRelay : ITunnelRelayStreamFactory, IDisposable
    {
        private readonly TcpListener listener = Listen();
        private readonly TaskCompletionSource hostClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int hostConnections;
        public TraceSource Trace { get; } = new("offline relay", SourceLevels.Off);
        public Task HostClosed => hostClosed.Task;
        public bool Unreachable { get; set; }
        public Dictionary<Uri, OfflineRelay> Endpoints { get; } = [];
        protected void OnHostClosed() => hostClosed.TrySetResult();

        internal TunnelBackend Backend(HttpStub handler, Action<string>? log = null) =>
            new(() => Task.FromResult("local-test"), handler, this, writeEvent: log);

        public async Task<(Stream Stream, string SubProtocol)> CreateRelayStreamAsync(Uri uri, string? token, string[] protocols, TraceSource trace, CancellationToken ct)
        {
            if (Endpoints.TryGetValue(uri, out var endpoint)) return await endpoint.CreateRelayStreamAsync(uri, token, protocols, trace, ct);
            if (Unreachable) throw new WebSocketException(WebSocketError.Faulted);
            var peer = new TcpClient();
            await peer.ConnectAsync(IPAddress.Loopback, Port(listener), ct);
            var relay = await listener.AcceptTcpClientAsync(ct);
            var host = uri.AbsolutePath == "/host";
            if (host) Interlocked.Increment(ref hostConnections);
            var protocol = Serve(host, relay.GetStream(), ct);
            Assert.Contains(protocol, protocols);
            return (peer.GetStream(), protocol);
        }

        public int HostConnections => Volatile.Read(ref hostConnections);

        protected abstract string Serve(bool host, Stream stream, CancellationToken ct);

        // Like the relay closing a host's session: the SDK reconnects only after a lost connection.
        public abstract Task DisconnectAsync(CancellationToken ct);

        protected static SshSessionConfiguration Forwarding()
        {
            var config = new SshSessionConfiguration();
            config.AddService(typeof(PortForwardingService));
            return config;
        }

        protected static void Trust(object? sender, SshAuthenticatingEventArgs e) =>
            e.AuthenticationTask = Task.FromResult<ClaimsPrincipal?>(new ClaimsPrincipal());

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            listener.Stop();
            Trace.Close();
        }
    }

    // Relay protocol v2: the relay is the SSH server for every host and client.
    private sealed class RelayPeer : OfflineRelay
    {
        private readonly SshServerSession session;
        private readonly IKeyPair key = SshAlgorithms.PublicKey.ECDsaSha2Nistp384.GenerateKeyPair();
        private TunnelRelayTunnelClient? connectMessages;
        public PortForwardingService Ports { get; }
        public TaskCompletionSource Authenticated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int? RejectedPort { get; set; }

        public RelayPeer(bool encrypted = false)
        {
            session = new SshServerSession(Forwarding(), Trace) { Credentials = new SshServerCredentials(key) };
            session.Authenticating += Trust;
            // SSH rejects port announcements sent after transport setup but before authentication.
            session.ClientAuthenticated += (_, _) => Authenticated.TrySetResult();
            session.Request += (_, e) => e.IsAuthorized = !(e.Request is PortForwardRequestMessage request && (int)request.Port == RejectedPort);
            session.Closed += (_, _) => OnHostClosed();
            session.ChannelOpening += (_, e) =>
            {
                if (e.IsRemoteRequest && e.Channel.ChannelType == "forwarded-tcpip")
                    e.OpeningTask = Task.FromResult<ChannelMessage>(new PortRelayConnectResponseMessage { IsE2EEncryptionEnabled = encrypted });
            };
            Ports = session.ActivateService<PortForwardingService>();
        }

        protected override string Serve(bool host, Stream stream, CancellationToken ct)
        {
            _ = AcceptAsync(stream, ct);
            return host ? TunnelRelayConnection.HostWebSocketSubProtocolV2 : TunnelRelayConnection.ClientWebSocketSubProtocolV2;
        }

        public override Task DisconnectAsync(CancellationToken ct) => session.CloseAsync(SshDisconnectReason.ByApplication);

        // Like the relay, open channels to the host with the SDK's connect messages and listen locally for no forwarded port.
        internal PortForwardingService OpenHostChannels(bool requestEncryption)
        {
            connectMessages = new TunnelRelayTunnelClient(Trace) { EnableE2EEncryption = requestEncryption };
            Ports.MessageFactory = connectMessages;
            Ports.AcceptLocalConnectionsForForwardedPorts = false;
            return Ports;
        }

        private async Task AcceptAsync(Stream stream, CancellationToken ct)
        {
            try { await session.ConnectAsync(stream, ct); }
            catch (Exception ex) { Authenticated.TrySetException(ex); }
        }

        protected override void Dispose(bool disposing)
        {
            connectMessages?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            session.Dispose();
            key.Dispose();
            base.Dispose(disposing);
        }
    }

    // Relay protocol v1, the service default: each client has its own end-to-end SSH session with the host,
    // carried by a channel of the host's unencrypted relay session.
    private sealed class PerClientRelay : OfflineRelay
    {
        private readonly List<SshClientSession> clients = [];
        private TaskCompletionSource<HostSession> hostSession = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override string Serve(bool host, Stream stream, CancellationToken ct)
        {
            Assert.IsTrue(host);
            _ = AcceptHostAsync(new HostSession(stream, Trace), ct);
            return TunnelRelayConnection.HostWebSocketSubProtocol;
        }

        private async Task AcceptHostAsync(HostSession relay, CancellationToken ct)
        {
            relay.Closed += (_, _) => OnHostClosed();
            try
            {
                await relay.ConnectAsync(ct);
                hostSession.TrySetResult(relay);
            }
            catch (Exception ex) { hostSession.TrySetException(ex); }
        }

        public override async Task DisconnectAsync(CancellationToken ct)
        {
            var replaced = await hostSession.Task.WaitAsync(ct);
            hostSession = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await replaced.CloseAsync(SshDisconnectReason.ByApplication);
            replaced.Dispose();
        }

        // Each client's SSH session with the host travels in a channel of the host's relay session.
        public async Task<PortForwardingService> ConnectClientAsync(CancellationToken ct)
        {
            var relay = await hostSession.Task.WaitAsync(ct);
            var client = new SshClientSession(Forwarding(), Trace);
            lock (clients) clients.Add(client);
            client.Authenticating += Trust;
            client.Request += (_, e) => e.IsAuthorized = true;
            var ports = client.ActivateService<PortForwardingService>();
            ports.AcceptLocalConnectionsForForwardedPorts = false;
            await client.ConnectAsync(await relay.OpenStreamAsync(TunnelRelayTunnelHost.ClientStreamChannelType, ct), ct);
            Assert.IsTrue(await client.AuthenticateAsync(new SshClientCredentials("tunnel", password: null), ct));
            return ports;
        }

        protected override void Dispose(bool disposing)
        {
            lock (clients)
                foreach (var client in clients) client.Dispose();
            if (hostSession.Task.IsCompletedSuccessfully)
                hostSession.Task.Result.Dispose();
            base.Dispose(disposing);
        }

        private sealed class HostSession(Stream stream, TraceSource trace) : MultiChannelStream(stream, trace)
        {
            public Task CloseAsync(SshDisconnectReason reason) => Session.CloseAsync(reason);
        }
    }
}
