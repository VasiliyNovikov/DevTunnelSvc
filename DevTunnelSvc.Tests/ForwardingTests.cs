using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json;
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
    private CancellationToken Token => timeout.Token;
    public void Dispose() => timeout.Dispose();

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
        await using var messages = new TunnelRelayTunnelClient(peer.Trace) { EnableE2EEncryption = false };
        peer.Ports.MessageFactory = messages;
        peer.Ports.AcceptLocalConnectionsForForwardedPorts = false;
        using var handler = Api(ports.TunnelPort, hosting: true, existingProtocol: existing, expectedProtocol: expected);
        await using var backend = peer.Backend(handler);
        await using var host = await ports.HostAsync(backend, requested, Token);
        await peer.Ports.WaitForForwardedPortAsync(ports.TunnelPort, Token);
        using var channel = await peer.Ports.ConnectToForwardedPortAsync(ports.TunnelPort, Token);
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
        using var selection = Listen();
        var localPort = Port(selection);
        var tunnelPort = Port(occupied);
        using var peer = new RelayPeer();
        using var handler = Api(tunnelPort);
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

    private static async Task RoundTripAsync(Stream caller, Stream app, CancellationToken ct)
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
    public async Task RejectedHostForwardIsNotReportedAsAConnectedHost()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var port = Listen();
        using var peer = new RelayPeer(allowForwarding: false);
        using var handler = Api(Port(port), hosting: true);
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
        using var handler = Api(Port(tunnelPort));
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
        using var reservation = Listen();
        var listenPort = Port(reservation);
        List<string> hostKeys = [];
        using var hostPeer = new RelayPeer();
        using var clientPeer = new RelayPeer(encrypted: true);
        await using var extensions = new TunnelRelayTunnelClient(hostPeer.Trace) { EnableE2EEncryption = true };
        hostPeer.Ports.MessageFactory = extensions;
        hostPeer.Ports.AcceptLocalConnectionsForForwardedPorts = false;
        using var hostApi = Api(tunnelPort, hosting: true, hostKeys: hostKeys);
        using var clientApi = Api(tunnelPort, hostKeys: hostKeys);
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
        using var hostChannel = await hostPeer.Ports.ConnectToForwardedPortAsync(tunnelPort, ct);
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
        using var ports = new HostPorts();
        using var relay = new PerClientRelay();
        using var handler = Api(ports.TunnelPort, hosting: true);
        await using var backend = relay.Backend(handler);
        await using var host = await ports.HostAsync(backend, null, ct);
        using var client = await relay.ConnectClientAsync(ct);
        var forwarding = client.GetService<PortForwardingService>()!;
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

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }
    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static HttpStub Api(int port, bool hosting = false, List<string>? hostKeys = null, string? existingProtocol = null, string expectedProtocol = "auto")
    {
        string Endpoint() => JsonSerializer.Serialize(new
        {
            connectionMode = "TunnelRelay",
            hostId = "local-test",
            hostRelayUri = "wss://relay.invalid/host",
            clientRelayUri = "wss://relay.invalid/client",
            hostPublicKeys = hostKeys
        });
        var protocol = existingProtocol;
        var scope = hosting ? "host" : "connect";
        return new(async (r, ct) =>
        {
            if (r.Method == HttpMethod.Get)
            {
                var query = System.Web.HttpUtility.ParseQueryString(r.RequestUri!.Query);
                Assert.AreEqual(scope, query["tokenScopes"]);
                Assert.AreEqual("True", query["includePorts"], true);
                var ports = protocol is null ? """[{"portNumber":1}]""" :
                    $$"""[{"portNumber":1},{"portNumber":{{port}},"protocol":"{{protocol}}","description":"keep","labels":["existing"]}]""";
                return HttpStub.Json($$"""{"tunnelId":"blue-tunnel","clusterId":"use2","accessTokens":{"{{scope}}":"test-token"},"ports":{{ports}},"endpoints":[{{Endpoint()}}]}""");
            }
            if (r.Method == HttpMethod.Put)
            {
                if (r.RequestUri!.AbsolutePath.Contains("/ports/", StringComparison.Ordinal))
                {
                    Assert.IsTrue(hosting, "Clients must not configure tunnel ports.");
                    Assert.AreNotEqual(expectedProtocol, protocol, "Do not rewrite an already configured port.");
                    Assert.Contains("*", r.Headers.GetValues(protocol is null ? "If-None-Match" : "If-Match"));
                    var body = JsonElement.Parse(await r.Content!.ReadAsStringAsync(ct));
                    Assert.AreEqual(port, body.GetProperty("portNumber").GetInt32());
                    var fields = body.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).Select(p => p.Name);
                    Assert.AreEqual("portNumber,protocol", string.Join(',', fields.Order(StringComparer.Ordinal)), "Do not overwrite unrelated port settings.");
                    protocol = body.GetProperty("protocol").GetString();
                    Assert.AreEqual(expectedProtocol, protocol);
                    return HttpStub.Json(body.GetRawText());
                }
                Assert.AreEqual(expectedProtocol, protocol, "Configure the port before opening the relay endpoint.");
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
    private sealed class HostPorts : IDisposable
    {
        private readonly TcpListener namesake = Listen();
        public TcpListener Target { get; } = Listen();
        public int TunnelPort => Port(namesake);

        public async Task<ILiveTunnel> HostAsync(TunnelBackend backend, string? protocol, CancellationToken ct)
        {
            var host = await backend.OpenAsync(Mapping.Create(true, "blue-tunnel.use2", TunnelPort, Port(Target), protocol), ct);
            Assert.AreEqual("Connected", host.State);
            return host;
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

    // Each relay connection is a loopback pair; a subclass serves the relay's side of the protocol it negotiates.
    private abstract class OfflineRelay : ITunnelRelayStreamFactory, IDisposable
    {
        private readonly TcpListener listener = Listen();
        public TraceSource Trace { get; } = new("offline relay", SourceLevels.Off);

        internal TunnelBackend Backend(HttpStub handler, Action<string>? log = null) =>
            new(() => Task.FromResult("local-test"), handler, this, writeEvent: log);

        public async Task<(Stream Stream, string SubProtocol)> CreateRelayStreamAsync(Uri uri, string? token, string[] protocols, TraceSource trace, CancellationToken ct)
        {
            var peer = new TcpClient();
            await peer.ConnectAsync(IPAddress.Loopback, Port(listener), ct);
            var relay = await listener.AcceptTcpClientAsync(ct);
            var protocol = Serve(uri.AbsolutePath == "/host", relay.GetStream(), ct);
            Assert.Contains(protocol, protocols);
            return (peer.GetStream(), protocol);
        }

        protected abstract string Serve(bool host, Stream stream, CancellationToken ct);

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
        public PortForwardingService Ports { get; }
        public TaskCompletionSource Authenticated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RelayPeer(bool encrypted = false, bool allowForwarding = true)
        {
            session = new SshServerSession(Forwarding(), Trace) { Credentials = new SshServerCredentials(key) };
            session.Authenticating += Trust;
            // SSH rejects port announcements sent after transport setup but before authentication.
            session.ClientAuthenticated += (_, _) => Authenticated.TrySetResult();
            session.Request += (_, e) => e.IsAuthorized = allowForwarding;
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

        private async Task AcceptAsync(Stream stream, CancellationToken ct)
        {
            try { await session.ConnectAsync(stream, ct); }
            catch (Exception ex) { Authenticated.TrySetException(ex); }
        }

        protected override void Dispose(bool disposing)
        {
            session.Dispose();
            key.Dispose();
            base.Dispose(disposing);
        }
    }

    // Relay protocol v1, the service default: each client has its own end-to-end SSH session with the host,
    // carried by a channel of the host's unencrypted relay session.
    private sealed class PerClientRelay : OfflineRelay
    {
        private readonly TaskCompletionSource<MultiChannelStream> hostSession = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource hostClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task HostClosed => hostClosed.Task;

        protected override string Serve(bool host, Stream stream, CancellationToken ct)
        {
            Assert.IsTrue(host);
            _ = AcceptHostAsync(new MultiChannelStream(stream, Trace), ct);
            return TunnelRelayConnection.HostWebSocketSubProtocol;
        }

        private async Task AcceptHostAsync(MultiChannelStream relay, CancellationToken ct)
        {
            relay.Closed += (_, _) => hostClosed.TrySetResult();
            try
            {
                await relay.ConnectAsync(ct);
                hostSession.TrySetResult(relay);
            }
            catch (Exception ex) { hostSession.TrySetException(ex); }
        }

        public async Task<SshClientSession> ConnectClientAsync(CancellationToken ct)
        {
            var relay = await hostSession.Task.WaitAsync(ct);
            var client = new SshClientSession(Forwarding(), Trace);
            client.Authenticating += Trust;
            client.Request += (_, e) => e.IsAuthorized = true;
            client.ActivateService<PortForwardingService>().AcceptLocalConnectionsForForwardedPorts = false;
            await client.ConnectAsync(await relay.OpenStreamAsync(TunnelRelayTunnelHost.ClientStreamChannelType, ct), ct);
            Assert.IsTrue(await client.AuthenticateAsync(new SshClientCredentials("tunnel", password: null), ct));
            return client;
        }

        protected override void Dispose(bool disposing)
        {
            if (hostSession.Task.IsCompletedSuccessfully)
                hostSession.Task.Result.Dispose();
            base.Dispose(disposing);
        }
    }
}
