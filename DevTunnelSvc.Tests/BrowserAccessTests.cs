using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Relay;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using DevTunnelSvc.SshViewer;
using DevTunnelSvc.Tunnels;
using Microsoft.Net.Http.Headers;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Utilities;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace DevTunnelSvc.Tests;

public sealed partial class RelayTests
{
    internal sealed class TestVault : ISshVault, IDisposable
    {
        internal RSA Key { get; } = RSA.Create(2048);
        internal int Signatures { get; private set; }
        internal byte[]? LastLogin { get; private set; }

        internal byte[] PublicKey
        {
            get
            {
                var rsa = Key.ExportParameters(false);
                return OpenSshPublicKeyUtilities.EncodePublicKey(new RsaKeyParameters(false,
                    new BigInteger(1, rsa.Modulus!), new BigInteger(1, rsa.Exponent!)));
            }
        }

        public Task<SigningKey> CreateAsync(CancellationToken ct) => Task.FromResult(new SigningKey("test", "one", PublicKey));
        public Task<SigningKey> ReadAsync(ImportedKey key, CancellationToken ct) => Task.FromResult(new SigningKey(key.Name, key.Version, PublicKey));

        public Task<byte[]> SignAsync(SshKey key, string algorithm, byte[] payload, CancellationToken ct)
        {
            Signatures++;
            LastLogin = payload;
            var hash = algorithm == "rsa-sha2-512" ? HashAlgorithmName.SHA512 : HashAlgorithmName.SHA256;
            return Task.FromResult(Key.SignData(payload, hash, RSASignaturePadding.Pkcs1));
        }

        public void Dispose() => Key.Dispose();
    }

    private static string FormValue(string html, string field) =>
        html.Split($"name=\"{field}\"", StringSplitOptions.None)[1].Split("value=\"")[1].Split('"')[0];

    private static string PageAttribute(string html, string attribute) =>
        WebUtility.HtmlDecode(html.Split($"{attribute}=\"", StringSplitOptions.None)[1].Split('"')[0]);

    private static PortalPage Screen(string html) =>
        JsonSerializer.Deserialize(PageAttribute(html, "data-screen"), PortalJson.Default.PortalPage)!;

    [TestMethod]
    public Task TerminalKeyCapacityIsReleasedByRevocationNotBySwitchingDevices() => WithBrowserAsync(async (relay, _) =>
    {
        await SignInBrowserAsync(relay);
        for (var i = 1; i <= 16; i++)
            await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = $"key-{i}" });
        await SignInBrowserAsync(relay);
        Task<string> Extra(HttpStatusCode expected) => SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "extra" }, expected);
        Assert.Contains("key limit", await Extra(HttpStatusCode.TooManyRequests));
        var first = relay.Profiles.Read(42).Keys.First();
        await SubmitAsync(relay, "/keys?handler=Revoke", new() { ["id"] = first.Id.ToString() });
        await Extra(HttpStatusCode.Redirect);
        Assert.IsEmpty(relay.Profiles.Read(73).Keys);
    });

    private static async Task<string> SubmitAsync(LoopbackRelay relay, string path, Dictionary<string, string> fields,
        HttpStatusCode expected = HttpStatusCode.Redirect)
    {
        using var result = await PostFormAsync(relay, path, fields);
        var content = await result.Content.ReadAsStringAsync(relay.Token);
        Assert.AreEqual(expected, result.StatusCode, path);
        if ((int)expected >= 400)
        {
            Assert.IsFalse(string.IsNullOrEmpty(Screen(content).Error));
            AssertDashboardPolicy(result);
        }
        else if (path == "/connect" && expected == HttpStatusCode.OK)
            AssertViewerLaunch(relay, fields, result, content);
        return content;
    }

    private static async Task<HttpResponseMessage> PostFormAsync(LoopbackRelay relay, string path, Dictionary<string, string> fields, bool json = false)
    {
        var page = await relay.Http.GetStringAsync("/", relay.Token);
        fields["__RequestVerificationToken"] = FormValue(page, "__RequestVerificationToken");
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(fields) };
        if (json) request.Headers.Accept.ParseAdd("application/json");
        return await relay.Http.SendAsync(request, relay.Token);
    }

    private static void AssertDashboardPolicy(HttpResponseMessage response)
    {
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'self'", policy);
        Assert.Contains("form-action 'self'", policy);
        Assert.Contains("frame-ancestors 'none'", policy);
        Assert.DoesNotContain("wasm-unsafe-eval", policy);
    }

    private static void AssertViewerLaunch(LoopbackRelay relay, Dictionary<string, string> fields, HttpResponseMessage result, string content)
    {
        var policy = result.Headers.GetValues("Content-Security-Policy").Single();
        Assert.DoesNotContain("data-ticket", content);
        Assert.AreEqual("origin", result.Headers.GetValues("Referrer-Policy").Single());
        var kind = fields["protocol"] == "ssh" ? "terminal" : "preview";
        var viewer = "https://" + ViewerHost(relay, kind);
        Assert.Contains($"form-action {viewer}", policy);
        Assert.Contains($"action=\"{viewer}/Viewer\"", content);
        Assert.DoesNotContain("role=\"alert\"", content);
        Assert.DoesNotContain("could not start", content);
    }

    internal static async Task WithBrowserAsync(Func<LoopbackRelay, TestVault, Task> run, string? webRoot = null, bool sharedHost = false)
    {
        using var vault = new TestVault();
        await using var relay = await LoopbackRelay.StartAsync(vault: vault, webRoot: webRoot, sharedHost: sharedHost);
        await run(relay, vault);
    }

    private static async Task WithHostedViewerAsync(LoopbackRelay relay, TestVault vault, Func<int, string, Task> run)
    {
        var home = Directory.CreateTempSubdirectory("dts-viewer-app-");
        try
        {
            var folder = Path.Combine(home.FullName, ".ssh");
            StateFile.EnsureDirectory(folder);
            StateFile.WriteAtomically(Path.Combine(folder, "authorized_keys"),
                Encoding.ASCII.GetBytes($"ssh-rsa {Convert.ToBase64String(vault.PublicKey)}\n"));
            var access = new AppAccess(home.FullName, new(home.FullName), Cli.Credentials);
            var app = HostedApp.FromCli(OperatingSystem.IsWindows()
                ? [Path.Combine(Environment.SystemDirectory, "choice.exe"), "/M", "Hosted app"]
                : ["/usr/bin/cat", "-n"]);
            var map = Mapping.Create(true, Tunnel, 8022, relay.Ports.Reserve());
            var machine = await relay.MachineAsync();
            await using var route = await AppTunnel.OpenAsync(map, machine.OpenAsync, new AppEndpoint(app, access), Console.WriteLine, relay.Token);
            await run(map.TunnelPort, ((AppTunnel)route).Fingerprint);
        }
        finally { home.Delete(true); }
    }

    private static Dictionary<string, string> SshForm(int port, Guid key, string username) => new()
    {
        ["protocol"] = "ssh",
        ["username"] = username,
        ["name"] = "web",
        ["port"] = port.ToString(CultureInfo.InvariantCulture),
        ["key"] = key.ToString()
    };

    [TestMethod]
    public Task DesktopSetupUsesTheRelaySessionWithoutADashboardLogin() => WithBrowserAsync(async (relay, _) =>
    {
        var machine = await relay.MachineAsync();
        var ct = relay.Token;
        var host = PublishPort(relay, "web", 8022);
        try
        {
            var token = await machine.Login.TokenAsync(ct);
            using var socket = AuthorizedSocket($"Bearer {token}");
            var endpoint = new UriBuilder(relay.Origin) { Scheme = "wss", Path = "/api/v1/viewer" };
            await socket.ConnectAsync(endpoint.Uri, relay.Transport, ct);
            var request = """{"action":"open","name":"web","port":8022}"""u8.ToArray();
            await socket.SendAsync(request.AsMemory(), WebSocketMessageType.Text, true, ct);
            var buffer = new byte[4096];
            var size = await RelayWire.ReadMessageAsync(socket, buffer, WebSocketMessageType.Text, ct);
            using var reply = JsonDocument.Parse(buffer.AsMemory(0, size));
            var screen = reply.RootElement.GetProperty("document").GetProperty("screen");
            Assert.AreEqual("connect", screen.GetProperty("page").GetString());
            Assert.AreEqual("web", screen.GetProperty("name").GetString());
            Assert.AreEqual(8022, screen.GetProperty("port").GetInt32());
            Assert.IsTrue(screen.GetProperty("terminal").GetBoolean());
            Assert.IsTrue(screen.GetProperty("preview").GetBoolean());
            Assert.DoesNotContain(token, reply.RootElement.GetRawText());
            Assert.IsEmpty(relay.Profiles.Read(42).Logins);
        }
        finally { relay.Registry.Release(host); }
    });

    private static async Task<DesktopTicket> DesktopTicketAsync(RelayViewers viewers, int port, CancellationToken ct)
    {
        var setup = await viewers.RequestAsync(new(DesktopAction.Open, "web", port, "ssh"), ct);
        var request = DesktopRequest.Select(setup.Document!, new("connect", "app", 0, "ssh"));
        var reply = await viewers.RequestAsync(request, ct);
        return reply.Ticket!;
    }

    private static async Task<RelayTunnelProvider> DesktopWithKeyAsync(LoopbackRelay relay)
    {
        var machine = await relay.MachineAsync();
        var form = await machine.Viewers.RequestAsync(new(DesktopAction.Add, Value: "desktop"), relay.Token);
        Assert.AreEqual("desktop", form.Document!.Screen.Keys.Single().Label);
        return machine;
    }

    [TestMethod]
    public Task DesktopSetupRespectsPerAccountCapacityBeforeUpgrade() => WithBrowserAsync(async (relay, _) =>
    {
        var owner = await relay.MachineAsync();
        var other = await relay.MachineAsync("other");
        var keys = new DesktopRequest(DesktopAction.Keys);
        // Fill the account budget in memory without opening a pool of idle connections.
        for (var i = 0; i < RelayApi.StreamLimit; i++) relay.Registry.ReserveViewerControl(42);
        try
        {
            var full = await Assert.ThrowsExactlyAsync<RelayRequestException>(() => owner.Viewers.RequestAsync(keys, relay.Token));
            Assert.AreEqual(HttpStatusCode.TooManyRequests, full.StatusCode);
            var independent = await other.Viewers.RequestAsync(keys, relay.Token);
            Assert.AreEqual("other-user", independent.Document!.Screen.User);
        }
        finally
        {
            for (var i = 0; i < RelayApi.StreamLimit; i++) relay.Registry.ReleaseViewerControl(42);
        }
        Assert.AreEqual("test-user", (await owner.Viewers.RequestAsync(keys, relay.Token)).Document!.Screen.User);
    });

    [TestMethod]
    public Task ClosingAViewerAfterRelayRotationKeepsTheExistingHostLease() => WithBrowserAsync(async (relay, _) =>
    {
        var ct = relay.Token;
        var machine = await relay.MachineAsync();
        var original = await machine.Login.TokenAsync(ct);
        var owner = relay.Sessions.Find(original)!;
        await machine.CreateAsync("web", ct);
        var lease = relay.Registry.Claim(owner, "web");
        var rotated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        relay.BeforeExchangeReply = () =>
        {
            rotated.TrySetResult();
            return release.Task.WaitAsync(ct);
        };
        using var tab = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            relay.Registry.Publish(owner, lease.Id, 443);
            relay.Clock.Advance(TimeSpan.FromMinutes(13));
            var setup = machine.Viewers.RequestAsync(new(DesktopAction.Open, "web", 443), tab.Token);
            await rotated.Task.WaitAsync(ct);
            Assert.IsNull(relay.Sessions.Find(original));
            await tab.CancelAsync();
            release.TrySetResult();
            await Assert.ThrowsAsync<OperationCanceledException>(() => setup);
            var renewed = relay.Sessions.Find(await machine.Login.TokenAsync(ct));
            Assert.AreSame(owner, renewed);
            Assert.AreSame(lease, relay.Registry.Owner(renewed!, lease.Id));
        }
        finally
        {
            release.TrySetResult();
            relay.Registry.Release(lease);
        }
    });

    [TestMethod]
    public Task DesktopRejectsRetargetedFormsAndAmbiguousLaunchReplies() => WithBrowserAsync(async (relay, _) =>
    {
        var viewers = (await relay.MachineAsync()).Viewers;
        var open = new DesktopRequest(DesktopAction.Open, "web", 443, "https");
        var screen = new PortalPage("connect") { Name = "web", Port = 443, Protocol = "https", Preview = true };
        var connect = open with { Action = DesktopAction.Connect, Value = "site.invalid" };
        var ticket = new DesktopTicket(Guid.NewGuid(), new string('A', 64));
        async Task Reject(DesktopRequest request, DesktopReply reply)
        {
            relay.ViewerHandler = (socket, ct) => DesktopWire.SendAsync(socket, reply, DesktopJson.Default.DesktopReply, ct);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => viewers.RequestAsync(request, relay.Token));
        }

        foreach (var mismatch in new[]
        {
            screen with { Name = "other" }, screen with { Port = 8443 }, screen with { Protocol = "http" },
            screen with { Page = "keys" }, screen with { Keys = [new("unbound")] },
            screen with { Imports = [""] }, screen with { Hosts = [null!] }
        })
            await Reject(open, new(Document: new(mismatch, [])));
        await Reject(connect, new());
        await Reject(connect, new(new(screen, []), ticket));
        await Reject(connect, new(Ticket: ticket with { Proof = "short" }));
    });

    [TestMethod]
    public Task DesktopKeyChangesStayWithTheSignedInOwnerAndDisplayedKey() => WithBrowserAsync(async (relay, _) =>
    {
        var ct = relay.Token;
        var owner = (await relay.MachineAsync()).Viewers;
        var other = (await relay.MachineAsync("other")).Viewers;
        var form = (await owner.RequestAsync(new(DesktopAction.Keys), ct)).Document!;
        Assert.AreEqual("operator-key", form.Screen.Imports.Single());
        var added = await owner.RequestAsync(DesktopRequest.Select(form, new("add", "work", 0)), ct);
        var key = added.Document!.KeyIds.Single();
        Assert.IsEmpty(added.Document.Screen.Imports);
        Assert.StartsWith("ssh-rsa ", added.Document.Screen.Keys.Single().PublicKey!);
        var duplicate = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            owner.RequestAsync(new(DesktopAction.Add, Value: "work"), ct));
        Assert.AreEqual(PortalFields.DuplicateKeyName, duplicate.Message);
        var foreign = (await other.RequestAsync(new(DesktopAction.Keys), ct)).Document!;
        Assert.IsEmpty(foreign.Screen.Imports);
        Assert.IsEmpty(foreign.Screen.Keys);
        var revoke = DesktopRequest.Select(added.Document, new("revoke", Index: 0));
        Assert.AreEqual(key, revoke.Key);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => other.RequestAsync(revoke, ct));
        relay.Profiles.Update(42, p => p with { Hosts = [new("lab", 22, "one"), new("lab", 8022, "two")] });
        var trusted = (await owner.RequestAsync(new(DesktopAction.Keys), ct)).Document!;
        var changed = await owner.RequestAsync(DesktopRequest.Select(trusted, new("forget", Index: 1)), ct);
        Assert.AreEqual(new PortalHost("lab", 22, "one"), changed.Document!.Screen.Hosts.Single());
        var after = (await owner.RequestAsync(revoke, ct)).Document!;
        Assert.IsEmpty(after.KeyIds);
        Assert.IsEmpty(after.Screen.Imports);
        var generated = await owner.RequestAsync(DesktopRequest.Select(after, new("add", "new")), ct);
        Assert.AreEqual("new", generated.Document!.Screen.Keys.Single().Label);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => owner.RequestAsync(revoke, ct));
        Assert.AreEqual("new", relay.Profiles.Read(42).Keys.Single().Label);
        Assert.IsEmpty(relay.Profiles.Read(42).Logins.Concat(relay.Profiles.Read(73).Logins));
    });

    [TestMethod]
    public Task DesktopTicketsRequireTheIssuingRelayAndLiveServiceAuthorization() => WithBrowserAsync(async (relay, _) =>
    {
        var machine = await DesktopWithKeyAsync(relay);
        var viewers = machine.Viewers;
        var host = PublishPort(relay, "web", 22);
        try
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                viewers.RequestAsync(new(DesktopAction.Connect, "web", 80, "http", "localhost"), relay.Token));
            var ticket = await DesktopTicketAsync(viewers, 22, relay.Token);
            await SignInBrowserAsync(relay);
            using var web = await PostFormAsync(relay, "/connect/launch", new() { ["code"] = ticket.Id.ToString() });
            Assert.AreEqual(HttpStatusCode.NotFound, web.StatusCode);
            await Rejected(ticket, host: ViewerHost(relay, "terminal"));
            await Rejected(ticket, origin: relay.Origin.GetLeftPart(UriPartial.Authority));
            relay.Clock.Advance(TimeSpan.FromMinutes(1));
            await Rejected(ticket);
            var fresh = await DesktopTicketAsync(viewers, 22, relay.Token);
            var another = await DesktopTicketAsync(viewers, 22, relay.Token);
            await machine.ReplaceLoginAsync(new("other"), relay.Token);
            await Rejected(fresh);
            await Rejected(another);
        }
        finally { relay.Registry.Release(host); }

        async Task Rejected(DesktopTicket ticket, string? host = null, string? origin = null)
        {
            using var socket = AuthorizedSocket("Viewer " + ticket.Proof);
            if (host is not null) socket.Options.SetRequestHeader("Host", host);
            if (origin is not null) socket.Options.SetRequestHeader("Origin", origin);
            var target = new Viewer(relay.Origin.Authority, ticket.Id, "");
            await Assert.ThrowsAsync<WebSocketException>(() => target.OpenAsync(relay, socket));
            Assert.AreEqual(HttpStatusCode.NotFound, socket.HttpStatusCode);
        }
    });

    [TestMethod]
    public Task DesktopPreviewUsesOneGrantForConcurrentConnectionsAndClosesOnLogout() =>
        WithPreviewAsync(8080, async (relay, application, _) =>
        {
            var ct = relay.Token;
            var machine = await relay.MachineAsync();
            var grant = await machine.Viewers.RequestAsync(new(DesktopAction.Connect, "web", 8080, "http", "app.invalid"), ct);
            var ticket = grant.Ticket!;
            await SubmitAsync(relay, "/?handler=Logout", []);
            var site = new Uri("http://app.invalid:8080/");
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var session = DesktopPreview.ConnectAsync(relay.Origin, ticket, site, Serve, relay.Transport, ct);
            await Task.WhenAny(ready.Task, session).WaitAsync(ct);
            if (session.IsCompleted) await session;
            Assert.IsTrue(ready.Task.IsCompletedSuccessfully);
            await Assert.ThrowsAsync<WebSocketException>(() =>
                DesktopPreview.ConnectAsync(relay.Origin, ticket, site, Serve, relay.Transport, ct));
            await machine.ReplaceLoginAsync(null, ct);
            try { await session.WaitAsync(ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested && RelayWire.IsStreamEnd(ex)) { }
            await WaitForConnectionsAsync(relay);

            async Task Serve(Func<Stream, CancellationToken, Task> forward, CancellationToken closed)
            {
                await WithPreviewStreamAsync(application, forward, async (browser, target) =>
                {
                    await CheckPausedResponseAsync(relay, application, forward, overflow: false, closed);
                    await WithPreviewStreamAsync(application, forward, async (second, other) =>
                    {
                        var data = RandomNumberGenerator.GetBytes(200_000);
                        await second.WriteAsync(data, closed);
                        var received = new byte[data.Length];
                        await other.ReadExactlyAsync(received, closed);
                        CollectionAssert.AreEqual(data, received);
                    }, closed);
                    await CheckPausedResponseAsync(relay, application, forward, overflow: true, closed);
                    await RoundTripAsync(browser, target, closed);
                    ready.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, closed);
                }, closed);
            }
        });

    private static async Task CheckPausedResponseAsync(LoopbackRelay relay, TcpListener application,
        Func<Stream, CancellationToken, Task> forward, bool overflow, CancellationToken ct)
    {
        using var browser = new PausedResponse();
        var download = forward(browser, ct);
        using var source = await application.AcceptTcpClientAsync(ct);
        var response = source.GetStream();
        var data = RandomNumberGenerator.GetBytes(1024 * 1024);
        var before = relay.Registry.List(42).Single().Bytes;
        try
        {
            await response.WriteAsync(data.AsMemory(0, 1), ct);
            await browser.Writing.WaitAsync(ct);
            if (overflow)
            {
                // The suspended write still owns its first byte. One more MiB must close just this stream.
                await response.WriteAsync(data, ct);
                await Assert.ThrowsAsync<IOException>(() => download.WaitAsync(ct));
                await WaitForConnectionsAsync(relay, count: 1);
                return;
            }

            // Wait for each byte to cross the relay so TCP cannot coalesce the writes into one frame.
            const int burst = 80;
            for (var i = 1; i < burst; i++) await SendChunkAsync(i, length: 1);
            await SendChunkAsync(burst, data.Length - burst);
            source.Client.Shutdown(SocketShutdown.Send);
        }
        finally { browser.Resume(); }
        await download.WaitAsync(ct);
        CollectionAssert.AreEqual(data, browser.ToArray());

        async Task SendChunkAsync(int offset, int length)
        {
            await response.WriteAsync(data.AsMemory(offset, length), ct);
            await relay.UntilAsync(() => download.IsCompleted || relay.Registry.List(42).Single().Bytes == before + offset + length);
            if (download.IsCompleted) await download;
        }
    }

    private sealed class PausedResponse : MemoryStream
    {
        private readonly TaskCompletionSource writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Writing => writing.Task;
        internal void Resume() => resumed.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            writing.TrySetResult();
            await resumed.Task.WaitAsync(cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    private static async Task WithPreviewStreamAsync(TcpListener application, Func<Stream, CancellationToken, Task> forward,
        Func<Stream, Stream, Task> run, CancellationToken ct)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var browser = new TcpClient();
        await browser.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var peer = await listener.AcceptTcpClientAsync(ct);
        var bridge = forward(peer.GetStream(), ct);
        try
        {
            using var target = await application.AcceptTcpClientAsync(ct);
            await run(browser.GetStream(), target.GetStream());
        }
        finally
        {
            browser.Close();
            await bridge;
        }
    }

    private static Task WithDesktopViewerAsync(Func<LoopbackRelay, TestVault, RelayViewers, int, string, Task> run) => WithBrowserAsync(async (relay, vault) =>
    {
        var viewers = (await DesktopWithKeyAsync(relay)).Viewers;
        await WithHostedViewerAsync(relay, vault, (port, fingerprint) => run(relay, vault, viewers, port, fingerprint));
        Assert.IsEmpty(relay.Profiles.Read(42).Logins);
    });

    [TestMethod]
    public Task DesktopSshRequiresAOneUseProofAndTrustBeforeSigning() =>
        WithDesktopViewerAsync(async (relay, vault, viewers, port, fingerprint) =>
        {
            var ct = relay.Token;
            var terminal = new SampleTerminal(fingerprint, accept: false);
            var ticket = await DesktopTicketAsync(viewers, port, ct);
            Task Open(DesktopTicket grant) => DesktopSsh.ConnectAsync(relay.Origin, grant, terminal, relay.Transport, ct);
            Assert.DoesNotContain(ticket.Proof, ticket.ToString());
            await Assert.ThrowsAsync<InvalidDataException>(() => Open(ticket with { Proof = "short" }));
            await Assert.ThrowsAsync<InvalidDataException>(() => Open(ticket with { Proof = "X" + ticket.Proof[1..] }));
            await Assert.ThrowsAsync<InvalidDataException>(() => DesktopSsh.ConnectAsync(relay.InsecureOrigin, ticket, terminal, relay.Transport, ct));
            await Assert.ThrowsAsync<WebSocketException>(() => Open(ticket with { Proof = new string('0', 64) }));
            await ExpectRejectedAsync(relay, new(relay.Origin.Authority, ticket.Id, ""), HttpStatusCode.NotFound);

            // Rejecting one tab's host must not revoke another tab's pending grant.
            var accepted = await DesktopTicketAsync(viewers, port, ct);
            await Open(ticket);
            Assert.AreEqual("Host not trusted.", terminal.Failure);
            AssertHostRejected(relay, vault);
            await Assert.ThrowsAsync<WebSocketException>(() => Open(ticket));

            var approved = new SampleTerminal(fingerprint, accept: true);
            using var tab = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var session = DesktopSsh.ConnectAsync(relay.Origin, accepted, approved, relay.Transport, tab.Token);
            try
            {
                await approved.WaitForOutputAsync(session, ct);
                AssertHostTrusted(relay, vault, port, fingerprint);
                await Assert.ThrowsAsync<WebSocketException>(() => Open(accepted));
            }
            finally
            {
                await tab.CancelAsync();
                await session.WaitAsync(ct);
            }
            Assert.IsNotNull(approved.Resize);
            approved.Resize(30, 90);
            Assert.IsNull(approved.Failure, "A late window resize became an input error on a closed tab.");
            await WaitForConnectionsAsync(relay);
        });

    [TestMethod]
    public Task DesktopSshKeyRevocationOffersReconnectInTheTab() =>
        WithDesktopViewerAsync(async (relay, _, viewers, port, fingerprint) =>
        {
            var ct = relay.Token;
            var ticket = await DesktopTicketAsync(viewers, port, ct);
            var terminal = new SampleTerminal(fingerprint, accept: true);
            var running = DesktopSsh.ConnectAsync(relay.Origin, ticket, terminal, relay.Transport, ct);
            await terminal.WaitForOutputAsync(running, ct);
            var keys = await viewers.RequestAsync(new(DesktopAction.Keys), ct);
            await viewers.RequestAsync(DesktopRequest.Select(keys.Document!, new("revoke", Index: 0)), ct);
            await running.WaitAsync(ct);
            Assert.AreEqual("SSH connection ended. Reconnect to try again.", terminal.Failure);
            await WaitForConnectionsAsync(relay);
        });

    [TestMethod]
    public Task DesktopSshTreatsRemoteProgramExitAsADisconnect() =>
        WithDesktopViewerAsync(async (relay, _, viewers, port, fingerprint) =>
        {
            var viewer = new SampleTerminal(fingerprint, accept: true);
            var ticket = await DesktopTicketAsync(viewers, port, relay.Token);
            var session = DesktopSsh.ConnectAsync(relay.Origin, ticket, viewer, relay.Transport, relay.Token);
            await viewer.WaitForOutputAsync(session, relay.Token);
            await viewer.ExitAsync(relay.Token);
            await session.WaitAsync(relay.Token);
            Assert.IsNull(viewer.Failure, "The program exited normally, without a transport error.");
        });

    [TestMethod]
    public Task DesktopSshRejectsAChangedHostWithoutPromptingOrSigning() =>
        WithDesktopViewerAsync(async (relay, vault, viewers, port, fingerprint) =>
        {
            var pin = AppAccess.Fingerprint("previous host"u8);
            relay.Profiles.Update(42, profile => profile with { Hosts = [new("web", port, pin)] });
            var viewer = new SampleTerminal(fingerprint, accept: false);
            var ticket = await DesktopTicketAsync(viewers, port, relay.Token);
            await DesktopSsh.ConnectAsync(relay.Origin, ticket, viewer, relay.Transport, relay.Token);
            Assert.IsFalse(viewer.Prompted);
            Assert.Contains("host key changed", viewer.Failure!);
            Assert.AreEqual(0, vault.Signatures);
            Assert.AreEqual(pin, relay.Profiles.Read(42).Fingerprint("web", port));
        });

    private static void AssertHostRejected(LoopbackRelay relay, TestVault vault)
    {
        Assert.AreEqual(0, vault.Signatures);
        Assert.IsEmpty(relay.Profiles.Read(42).Hosts);
    }

    private static void AssertHostTrusted(LoopbackRelay relay, TestVault vault, int port, string fingerprint)
    {
        Assert.AreEqual(fingerprint, relay.Profiles.Read(42).Fingerprint("web", port));
        Assert.AreEqual(1, vault.Signatures);
    }

    private sealed class SampleTerminal(string expectedFingerprint, bool accept) : IViewerTerminal
    {
        private readonly StringBuilder output = new();
        private readonly TaskCompletionSource received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Action<byte[]>> input = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string? Failure { get; private set; }
        internal bool Prompted { get; private set; }
        internal Action<int, int>? Resize { get; private set; }
        public int Rows => 25;
        public int Columns => 80;

        public Task<bool> TrustAsync(string fingerprint, CancellationToken ct)
        {
            Prompted = true;
            Assert.AreEqual(expectedFingerprint, fingerprint);
            return Task.FromResult(accept);
        }

        public void Failed(string message) => Failure ??= message;

        public void Ready(Action<byte[]> send, Action<int, int> resize)
        {
            Resize = resize;
            resize(28, 91);
            if (!OperatingSystem.IsWindows()) send("native\r"u8.ToArray());
            input.SetResult(send);
        }

        internal async Task ExitAsync(CancellationToken ct)
        {
            var send = await input.Task.WaitAsync(ct);
            // Answer choice.exe, or give the POSIX terminal an EOF on an empty line.
            send(OperatingSystem.IsWindows() ? "y"u8.ToArray() : [4]);
        }

        public void Write(byte[] bytes)
        {
            output.Append(Encoding.UTF8.GetString(bytes));
            var expected = OperatingSystem.IsWindows() ? "Hosted app" : "1\tnative";
            if (output.ToString().Contains(expected, StringComparison.Ordinal)) received.TrySetResult();
        }

        internal async Task WaitForOutputAsync(Task session, CancellationToken ct)
        {
            await Task.WhenAny(session, received.Task).WaitAsync(ct);
            Assert.IsTrue(received.Task.IsCompletedSuccessfully, Failure ?? "The native terminal ended before receiving application output.");
        }
    }

    [TestMethod]
    public Task RelayBrowserKeysArePrivateAndPersistWithTheGitHubAccountOnly() => WithBrowserAsync(async (relay, vault) =>
    {
        var ct = relay.Token;
        using var denied = await relay.Http.GetAsync("/keys", ct);
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        await SignInBrowserAsync(relay);
        var html = await relay.Http.GetStringAsync("/keys", ct);
        var page = Screen(html);
        Assert.AreEqual("keys", page.Page);
        Assert.IsFalse(page.Demo);
        Assert.Contains("operator-key", page.Imports);
        using var forged = await relay.Http.PostAsync("/keys?handler=Add", null, ct);
        Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
        var badKey = await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "wrong name" }, HttpStatusCode.BadRequest);
        Assert.Contains("lowercase", badKey);
        Assert.AreEqual("wrong name", Screen(badKey).KeyLabel);
        await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "host-key" });
        var duplicate = await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "host-key", ["import"] = "operator-key" }, HttpStatusCode.Conflict);
        Assert.Contains("already in use", duplicate);
        Assert.AreEqual("operator-key", Screen(duplicate).SelectedImport);
        await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "other", ["import"] = "not-assigned" }, HttpStatusCode.NotFound);
        await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "work", ["import"] = "operator-key" });
        await relay.RestartAsync();
        var reloaded = Screen(await relay.Http.GetStringAsync("/keys", ct));
        Assert.Contains("ssh-rsa " + Convert.ToBase64String(vault.PublicKey), reloaded.Keys.Single(k => k.Label == "work").PublicKey!);
        Assert.IsEmpty(reloaded.Imports);
        await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "duplicate", ["import"] = "operator-key" }, HttpStatusCode.NotFound);
        await SignInBrowserAsync(relay);
        Assert.HasCount(2, relay.Profiles.Read(42).Keys);
        Assert.IsEmpty(relay.Profiles.Read(73).Keys);
        var id = relay.Profiles.Read(42).Keys[0].Id;
        await SubmitAsync(relay, "/keys?handler=Revoke", new() { ["id"] = id.ToString() });
        var imported = relay.Profiles.Read(42).Keys.Single();
        Assert.AreEqual("work", imported.Label);
        Assert.AreEqual("0123456789abcdef0123456789abcdef", imported.Version);
        await SubmitAsync(relay, "/keys?handler=Revoke", new() { ["id"] = imported.Id.ToString() });
        await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "again", ["import"] = imported.Name }, HttpStatusCode.NotFound);
        Assert.IsEmpty(relay.Profiles.Read(42).Keys);
    });

    private static readonly string[] ViewerFiles = ["/vendor/gecko-0.0.1/gecko.wasm.zst", "/vendor/ghostty-0.4.0/ghostty-web.js",
        "/relay.css", "/devtunnelsvc.png", "/viewer/browser.js", "/vendor/ui/workspace.html", "/vendor/ui/client.js",
        "/vendor/ui/_framework/dotnet.js", "/vendor/ui/_framework/dotnet.native.012345abcd.wasm"];
    private static readonly string[] NonDashboardHosts = ["terminal.localhost", "unconfigured.localhost"];

    [TestMethod]
    public Task KeyManagerPreservesOtherPinsAndTheWebPreviewOnTheSamePort() => WithPreviewAsync(22, async (relay, _, _) =>
    {
        var preview = await GrantAsync(relay, "http", 22);
        await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "work" });
        relay.Profiles.Update(42, profile => profile with
        {
            Hosts = [new("web", 22, "SHA256:first"), new("web", 2222, "SHA256:second"), new("lab", 22, "SHA256:third")]
        });
        var keys = await relay.Http.GetStringAsync("/keys", relay.Token);
        var pin = Screen(keys).Hosts.Single(host => host.Fingerprint == "SHA256:first");
        await SubmitAsync(relay, "/keys?handler=Forget", new() { ["name"] = pin.Name, ["port"] = pin.Port.ToString(CultureInfo.InvariantCulture) });
        await SubmitAsync(relay, "/keys?handler=Revoke", new() { ["id"] = PageAttribute(keys, "data-keys") });

        var remaining = Screen(await relay.Http.GetStringAsync("/keys", relay.Token));
        Assert.IsEmpty(remaining.Keys);
        CollectionAssert.AreEquivalent(new[] { new PortalHost("web", 2222, "SHA256:second"), new PortalHost("lab", 22, "SHA256:third") },
            remaining.Hosts);
        using var socket = preview.Socket();
        await preview.OpenAsync(relay, socket);
        Assert.AreEqual(Wisp.Continue, (await ReceiveAsync(socket, relay.Token))[0]);
    });

    [TestMethod]
    public Task LocalKeyNavigationSeparatesTheDisplayModelFromAccountActions() => WithBrowserAsync(async (relay, _) =>
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/keys");
        request.Headers.Accept.ParseAdd("application/json");
        await SignInBrowserAsync(relay);
        await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "navigation" });
        using var response = await relay.Http.SendAsync(request, relay.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.IsTrue(response.Headers.CacheControl!.NoStore);
        using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync(relay.Token));
        var screen = data.RootElement.GetProperty("screen");
        Assert.AreEqual("keys", screen.GetProperty("page").GetString());
        Assert.AreEqual("navigation", screen.GetProperty("keys")[0].GetProperty("label").GetString());
        var id = data.RootElement.GetProperty("keyIds")[0].GetGuid();
        Assert.AreEqual(relay.Profiles.Read(42).Keys.Single().Id, id);
        Assert.DoesNotContain(id.ToString(), screen.GetRawText());
    });

    [TestMethod]
    public async Task ViewerHostsServeOnlyIsolatedPagesAndCacheOnlyVersionedDependencies()
    {
        var files = Directory.CreateTempSubdirectory("dts-assets-");
        try
        {
            await WithBrowserAsync(async (relay, _) =>
            {
                await SignInBrowserAsync(relay);
                var textOnly = await relay.Http.GetStringAsync("/", relay.Token);
                Assert.Contains("The WebAssembly interface could not start", textOnly);
                Assert.DoesNotContain("<button", textOnly);
                foreach (var path in ViewerFiles)
                {
                    var asset = Path.Combine(files.FullName, path[1..].Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(asset)!);
                    await File.WriteAllTextAsync(asset, "fixture");
                    using var get = new HttpRequestMessage(HttpMethod.Get, path);
                    get.Headers.Host = "preview.localhost:" + relay.Origin.Port;
                    get.Headers.AcceptEncoding.ParseAdd("gzip");
                    using var response = await relay.Transport.SendAsync(get, relay.Token);
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, path);
                    if (path.StartsWith("/vendor/ui/", StringComparison.Ordinal))
                        AssertPublicWorkspaceAsset(response, path, relay.Origin.Port);
                    if (path.EndsWith(".wasm", StringComparison.Ordinal) ||
                        path.StartsWith("/vendor/gecko-", StringComparison.Ordinal) || path.StartsWith("/vendor/ghostty-", StringComparison.Ordinal))
                    {
                        Assert.IsTrue(response.Headers.CacheControl!.Public);
                        Assert.Contains("immutable", response.Headers.CacheControl.ToString());
                    }
                    else Assert.IsTrue(response.Headers.CacheControl!.NoStore);
                    if (path.EndsWith(".zst", StringComparison.Ordinal))
                        Assert.AreEqual("application/octet-stream", response.Content.Headers.ContentType!.MediaType);
                }
                foreach (var host in NonDashboardHosts)
                {
                    using var root = new HttpRequestMessage(HttpMethod.Get, "/");
                    root.Headers.Host = host + ":" + relay.Origin.Port;
                    using var rejected = await relay.Transport.SendAsync(root, relay.Token);
                    Assert.AreEqual(HttpStatusCode.NotFound, rejected.StatusCode);
                }
            }, files.FullName);
        }
        finally { files.Delete(true); }
    }

    private static void AssertPublicWorkspaceAsset(HttpResponseMessage response, string path, int port)
    {
        if (path.EndsWith(".wasm", StringComparison.Ordinal))
            Assert.Contains("gzip", response.Content.Headers.ContentEncoding);
        Assert.AreEqual("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.IsFalse(response.Headers.Contains("Access-Control-Allow-Credentials"));
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        if (path.EndsWith("workspace.html", StringComparison.Ordinal))
        {
            Assert.Contains("sandbox allow-scripts;", policy);
            Assert.Contains("frame-ancestors 'self'", policy);
            Assert.Contains($"connect-src https://preview.localhost:{port}/vendor/ui/;", policy);
            Assert.DoesNotContain("'unsafe-eval'", policy);
        }
        else Assert.DoesNotContain("wasm-unsafe-eval", policy);
    }

    [TestMethod]
    public async Task BothFeaturesAreOptIn()
    {
        await using var relay = await LoopbackRelay.StartAsync();
        await SignInBrowserAsync(relay);
        foreach (var page in new[] { "/keys", "/connect?name=web&port=443", "/Viewer" })
        {
            using var response = await relay.Http.GetAsync(page, relay.Token);
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }
        var dashboard = await relay.Http.GetStringAsync("/", relay.Token);
        Assert.IsFalse(Screen(dashboard).Terminal);
        Assert.IsFalse(Screen(dashboard).Preview);
        var machine = await relay.MachineAsync();
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            machine.Viewers.RequestAsync(new(DesktopAction.Open, "web", 443), relay.Token));
        Assert.Contains("enable viewer access", failure.Message);
    }

    [TestMethod]
    public Task ViewerOriginsCannotServeTheDashboardOrReuseALoggedOutSession() => WithBrowserAsync(async (relay, _) =>
    {
        var ct = relay.Token;
        var first = await SignInBrowserAsync(relay);
        using var dashboard = await relay.Http.GetAsync("/", ct);
        Assert.IsTrue(dashboard.Headers.CacheControl!.NoStore);
        Assert.AreEqual("no-referrer", dashboard.Headers.GetValues("Referrer-Policy").Single());
        AssertDashboardPolicy(dashboard);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = "preview.localhost:" + relay.Origin.Port;
        using var rejected = await relay.Transport.SendAsync(request, ct);
        Assert.AreEqual(HttpStatusCode.NotFound, rejected.StatusCode);
        var second = await SignInBrowserAsync(relay);
        await SubmitAsync(relay, "/?handler=Logout", []);
        await relay.RestartAsync();
        async Task<HttpStatusCode> CheckDevice(SetCookieHeaderValue login)
        {
            using var retry = new HttpRequestMessage(HttpMethod.Get, "/?handler=Catalog");
            retry.Headers.Add("Cookie", $"{login.Name}={login.Value}");
            using var response = await relay.Transport.SendAsync(retry, ct);
            return response.StatusCode;
        }
        Assert.AreEqual(HttpStatusCode.OK, await CheckDevice(first), "Signing out on one device signed out the other.");
        Assert.AreEqual(HttpStatusCode.Unauthorized, await CheckDevice(second));
    });

    private sealed record Viewer(string Host, Guid Code, string Proof)
    {
        internal ClientWebSocket Socket(string? origin = null)
        {
            var socket = new ClientWebSocket();
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.SetRequestHeader("Host", Host);
            socket.Options.SetRequestHeader("Origin", origin ?? "https://" + Host);
            socket.Options.SetRequestHeader("Cookie", Proof);
            return socket;
        }

        internal Task OpenAsync(LoopbackRelay relay, ClientWebSocket socket) =>
            socket.ConnectAsync(new UriBuilder(relay.Origin) { Scheme = "wss", Path = $"/view-socket/{Code}" }.Uri, relay.Transport, relay.Token);
    }

    private static string ViewerHost(LoopbackRelay relay, string kind) =>
        relay.SharedHost ? relay.Origin.Authority : $"{kind}.localhost:{relay.Origin.Port}";

    private static async Task<Viewer> GrantAsync(LoopbackRelay relay, string protocol, int port, Guid? key = null,
        (string Input, string Ascii)? previewHost = null)
    {
        var host = ViewerHost(relay, protocol == "ssh" ? "terminal" : "preview");
        var page = await SubmitAsync(relay, "/connect", new()
        {
            ["name"] = "web",
            ["port"] = port.ToString(CultureInfo.InvariantCulture),
            ["protocol"] = protocol,
            ["address"] = previewHost?.Input ?? "localhost",
            ["username"] = "tester",
            ["key"] = key.ToString()!
        }, HttpStatusCode.OK);
        var code = Guid.Parse(FormValue(page, "code"));
        var form = new Dictionary<string, string> { ["code"] = code.ToString() };
        async Task<HttpResponseMessage> TransferAsync()
        {
            using var post = new HttpRequestMessage(HttpMethod.Post, "/Viewer") { Content = new FormUrlEncodedContent(form) };
            post.Headers.Host = host;
            post.Headers.Add("Origin", relay.Origin.GetLeftPart(UriPartial.Authority));
            return await (relay.SharedHost ? relay.Http : relay.Transport).SendAsync(post, relay.Token);
        }
        using var launch = await TransferAsync();
        Assert.AreEqual(HttpStatusCode.OK, launch.StatusCode);
        var cookie = SetCookieHeaderValue.Parse(launch.Headers.GetValues("Set-Cookie").Single());
        Assert.IsTrue(cookie.Secure && cookie.HttpOnly);
        Assert.AreEqual($"__Host-view-{code:N}", cookie.Name.ToString());
        Assert.AreEqual("/", cookie.Path.ToString());
        Assert.AreEqual(SameSiteMode.Strict, cookie.SameSite);
        AssertViewer(launch, await launch.Content.ReadAsStringAsync(relay.Token), host, protocol, port, relay.Origin,
            previewHost?.Ascii ?? "localhost");
        using var repeat = await TransferAsync();
        Assert.AreEqual(HttpStatusCode.NotFound, repeat.StatusCode);
        return new(host, code, $"{cookie.Name}={cookie.Value}");
    }

    private static void AssertViewer(HttpResponseMessage response, string html, string host, string protocol, int port, Uri dashboard,
        string applicationHost)
    {
        string Header(string name) => response.Headers.GetValues(name).Single();
        Assert.AreEqual("require-corp", Header("Cross-Origin-Embedder-Policy"));
        Assert.AreEqual("same-origin", Header("Cross-Origin-Opener-Policy"));
        Assert.AreEqual("same-origin", Header("Cross-Origin-Resource-Policy"));
        Assert.AreEqual("nosniff", Header("X-Content-Type-Options"));
        var csp = Header("Content-Security-Policy");
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.Contains("worker-src blob:", csp);
        Assert.DoesNotContain("'self'", csp);
        var socket = html.Split("data-socket=\"")[1].Split('"')[0];
        Assert.Contains($"wss://{host}{socket} ", csp);
        Assert.DoesNotContain("'unsafe-eval'", csp);
        var web = protocol != "ssh";
        Assert.AreEqual(web, csp.Contains("script-src 'wasm-unsafe-eval' blob:", StringComparison.Ordinal));
        Assert.AreEqual(web, csp.Contains("connect-src blob: data:", StringComparison.Ordinal));
        Assert.AreEqual(web, csp.Contains("/vendor/gecko-", StringComparison.Ordinal));
        Assert.AreNotEqual(web, csp.Contains("/vendor/ghostty-", StringComparison.Ordinal));
        Assert.Contains($"https://{host}/vendor/ui/", csp);
        Assert.DoesNotContain("/vendor/ssh/", csp);
        Assert.Contains(web ? "/viewer/browser.js" : "/viewer/terminal.js", html);
        if (web) Assert.AreEqual($"{protocol}://{applicationHost}:{port}/", PageAttribute(html, "data-address"));
        else Assert.Contains($"tester@web:{port}", html);
        Assert.Contains($"{dashboard}connect?name=web&port={port}&protocol={protocol}", WebUtility.HtmlDecode(html));
    }

    [TestMethod]
    public Task SharedHostRequiresTheLaunchingLoginAsWellAsTheViewerProof() => WithBrowserAsync(async (relay, _) =>
    {
        var login = await SignInBrowserAsync(relay);
        await using var host = await (await relay.MachineAsync()).OpenAsync(
            Mapping.Create(true, Tunnel, 80, relay.Ports.Reserve()), relay.Token);
        var ticket = await GrantAsync(relay, "http", 80);
        await ExpectRejectedAsync(relay, ticket, HttpStatusCode.NotFound);
        Viewer Device(SetCookieHeaderValue cookie) => ticket with { Proof = $"{ticket.Proof}; {cookie.Name}={cookie.Value}" };
        await ExpectRejectedAsync(relay, Device(await SignInBrowserAsync(relay)), HttpStatusCode.NotFound);
        using var socket = Device(login).Socket();
        await ticket.OpenAsync(relay, socket);
        Assert.AreEqual(3, (await ReceiveAsync(socket, relay.Token))[0]);
        await ExpectRejectedAsync(relay, Device(login), HttpStatusCode.NotFound);
    }, sharedHost: true);

    private static async Task ExpectRejectedAsync(LoopbackRelay relay, Viewer viewer, HttpStatusCode status, string? origin = null)
    {
        using var rejected = viewer.Socket(origin);
        await Assert.ThrowsAsync<WebSocketException>(() => viewer.OpenAsync(relay, rejected));
        Assert.AreEqual(status, rejected.HttpStatusCode);
    }

    [TestMethod]
    public Task BrowserSessionsExpireAndFreeSlotsAcrossRestarts() => WithBrowserAsync(async (relay, _) =>
    {
        var deadline = relay.Clock.GetUtcNow().AddDays(7);
        await SignInBrowserAsync(relay);
        var ticket = relay.Profiles.Read(42).Logins.Single();
        relay.Profiles.Update(42, p => p with
        {
            Logins = [ticket, .. Enumerable.Range(0, 31).Select(_ => new BrowserLoginTicket(Guid.NewGuid(), deadline))]
        });
        using var refused = await AuthorizeBrowserAsync(relay);
        Assert.AreNotEqual(HttpStatusCode.Redirect, refused.StatusCode);
        relay.Clock.AdjustTime(deadline);
        await relay.RestartAsync();
        await AssertDashboardSignedOutAsync(relay);
        await SignInBrowserAsync(relay);
        Assert.HasCount(1, relay.Profiles.Read(42).Logins);
    });

    [TestMethod]
    public Task ViewerRequiresTheIsolatedOriginLiveRouteAndSingleUseProof() => WithBrowserAsync(async (relay, _) =>
    {
        await SignInBrowserAsync(relay);
        using var app = new TcpListener(IPAddress.Loopback, 0);
        app.Start();
        var machine = await relay.MachineAsync();
        var map = Host(app);
        await using var live = await machine.OpenAsync(map, relay.Token);
        var ticket = await GrantAsync(relay, "https", 8080);
        using var plain = await relay.Transport.GetAsync($"/view-socket/{ticket.Code}", relay.Token);
        Assert.AreEqual(HttpStatusCode.BadRequest, plain.StatusCode);
        await ExpectRejectedAsync(relay, ticket, HttpStatusCode.Forbidden, "https://other.invalid");
        await ExpectRejectedAsync(relay, ticket with { Proof = "invalid=1" }, HttpStatusCode.NotFound);
        await live.DisposeAsync();
        await using var renewed = await machine.OpenAsync(map, relay.Token);
        await ExpectRejectedAsync(relay, ticket, HttpStatusCode.NotFound);
        var expired = await GrantAsync(relay, "http", 8080);
        relay.Clock.Advance(TimeSpan.FromMinutes(1));
        await ExpectRejectedAsync(relay, expired, HttpStatusCode.NotFound);
        using var wrong = await relay.Http.GetAsync("/connect?name=web&port=443", relay.Token);
        Assert.AreEqual(HttpStatusCode.NotFound, wrong.StatusCode);
        await using var https = await machine.OpenAsync(map with { TunnelPort = 443 }, relay.Token);
        await CheckProtocolAsync(relay, "port=443", "https");
        await CheckProtocolAsync(relay, "port=8080", "http");
        await CheckProtocolAsync(relay, "port=8080&protocol=ssh", "ssh");
        Task<string> Invalid(string protocol, string field, string value, HttpStatusCode expected = HttpStatusCode.BadRequest) =>
            SubmitAsync(relay, "/connect", new() { ["name"] = "web", ["port"] = "8080", ["protocol"] = protocol, [field] = value }, expected);
        Assert.Contains("hostname without a URL, port or path", await Invalid("http", "address", "x/../"));
        Assert.AreEqual("", Screen(await Invalid("http", "address", "")).Address);
        await Invalid("http", "port", "0", HttpStatusCode.NotFound);
        await Invalid("http", "name", "UPPER", HttpStatusCode.NotFound);
        await Invalid("", "address", "localhost", HttpStatusCode.NotFound);
        Assert.Contains("not enabled", await Invalid("other", "address", "localhost"));
        foreach (var username in new[] { "", "abc\nxyz", new string('x', 129) })
            Assert.Contains("SSH username", await Invalid("ssh", "username", username));
        await Invalid("ssh", "username", "user", HttpStatusCode.NotFound);
    });

    [TestMethod]
    public Task DesktopSetupRequiresTheOwnersBearerAndDoesNotAcceptBrowserCredentials() => WithBrowserAsync(async (relay, _) =>
    {
        var ct = relay.Token;
        using var unsigned = await relay.Http.GetAsync("/connect?name=web&port=8022&desktop=1", ct);
        Assert.AreEqual(HttpStatusCode.Unauthorized, unsigned.StatusCode);
        Assert.IsNull(unsigned.Headers.Location);
        var login = await SignInBrowserAsync(relay);
        var uri = new UriBuilder(relay.Origin) { Scheme = "wss", Path = "/api/v1/viewer" }.Uri;
        using var browser = new ClientWebSocket();
        browser.Options.CollectHttpResponseDetails = true;
        browser.Options.SetRequestHeader("Cookie", $"{login.Name}={login.Value}");
        await Assert.ThrowsAsync<WebSocketException>(() => browser.ConnectAsync(uri, relay.Transport, ct));
        Assert.AreEqual(HttpStatusCode.Unauthorized, browser.HttpStatusCode);
        var owner = await relay.MachineAsync();
        using var crossOrigin = AuthorizedSocket($"Bearer {await owner.Login.TokenAsync(ct)}");
        crossOrigin.Options.SetRequestHeader("Origin", relay.Origin.GetLeftPart(UriPartial.Authority));
        await Assert.ThrowsAsync<WebSocketException>(() => crossOrigin.ConnectAsync(uri, relay.Transport, ct));
        Assert.AreEqual(HttpStatusCode.NotFound, crossOrigin.HttpStatusCode);
        var open = new DesktopRequest(DesktopAction.Open, "web", 8022);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => owner.Viewers.RequestAsync(open, ct));
        var host = PublishPort(relay, "web", 8022);
        try
        {
            var other = await relay.MachineAsync("other");
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => other.Viewers.RequestAsync(open, ct));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => owner.Viewers.RequestAsync(open with { Protocol = "unknown" }, ct));
            Assert.AreEqual("ssh", (await owner.Viewers.RequestAsync(open, ct)).Document!.Screen.SelectedProtocol);
            Assert.HasCount(1, relay.Profiles.Read(42).Logins);
            await SubmitAsync(relay, "/connect", new()
            {
                ["name"] = "web",
                ["port"] = "8022",
                ["protocol"] = "http",
                ["native"] = "true"
            }, HttpStatusCode.OK);
        }
        finally { relay.Registry.Release(host); }
    });

    [TestMethod]
    public Task PreparedViewerStaysBoundToTheLaunchingLoginAndRoute() => WithPreviewAsync(8080, async (relay, _, _) =>
    {
        var fields = new Dictionary<string, string> { ["name"] = "web", ["port"] = "8080", ["protocol"] = "http" };
        using var ready = await PostFormAsync(relay, "/connect", fields, json: true);
        Assert.AreEqual(HttpStatusCode.OK, ready.StatusCode);
        AssertDashboardPolicy(ready);
        using var response = JsonDocument.Parse(await ready.Content.ReadAsStringAsync(relay.Token));
        var code = response.RootElement.GetProperty("launch").GetGuid().ToString();
        Task<HttpResponseMessage> Open() => PostFormAsync(relay, "/connect/launch", new() { ["code"] = code });
        using var launch = await Open();
        var transfer = await launch.Content.ReadAsStringAsync(relay.Token);
        AssertViewerLaunch(relay, fields, launch, transfer);
        Assert.AreEqual(code, FormValue(transfer, "code"));
        await SignInBrowserAsync(relay);
        using var other = await Open();
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);
    });

    [TestMethod]
    public Task ConnectionFormKeepsTheChosenSshKeyAfterAnInputError() => WithPreviewAsync(8080, async (relay, _, _) =>
    {
        await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "first" });
        await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "second", ["import"] = "operator-key" });
        var selected = relay.Profiles.Read(42).Keys.Single(key => key.Imported);
        var response = await SubmitAsync(relay, "/connect", SshForm(8080, selected.Id, username: ""), HttpStatusCode.BadRequest);
        var form = Screen(response);
        Assert.AreEqual("connect", form.Page);
        Assert.AreEqual("web", form.Name);
        Assert.AreEqual("ssh", form.SelectedProtocol);
        Assert.AreEqual(selected.Label, form.Keys[form.SelectedKey].Label);
    });

    [TestMethod]
    [DataRow(2222, "ssh")]
    [DataRow(10022, "ssh")]
    [DataRow(10080, "http")]
    [DataRow(8443, "https")]
    [DataRow(5173, "http")]
    public Task ConnectSuggestsProtocolFromPublishedPort(int port, string protocol) =>
        WithPreviewAsync(port, (relay, _, _) => CheckProtocolAsync(relay, $"port={port}", protocol));

    private static async Task CheckProtocolAsync(LoopbackRelay relay, string query, string protocol)
    {
        var page = await relay.Http.GetStringAsync("/connect?name=web&" + query, relay.Token);
        var form = Screen(page);
        Assert.AreEqual(protocol, form.SelectedProtocol);
        Assert.AreEqual("localhost", form.Address);
    }

    private static async Task<byte[]> ReceiveAsync(WebSocket socket, CancellationToken ct, WebSocketMessageType type = WebSocketMessageType.Binary)
    {
        var packet = new byte[65541];
        var size = await RelayWire.ReadMessageAsync(socket, packet, type, ct);
        return packet[..size];
    }

    private static Task WaitForConnectionsAsync(LoopbackRelay relay, int count = 0) =>
        relay.UntilAsync(() => relay.Registry.List(42).Single().Connections == count);

    private static void AssertPortTraffic(LoopbackRelay relay, int port, long bytes) =>
        CollectionAssert.AreEqual(new[] { new RelayPortTraffic(port, bytes) }, relay.Registry.List(42).Single().PortTraffic);

    private static Task WithPreviewAsync(int port, Func<LoopbackRelay, TcpListener, IAsyncDisposable, Task> exercise) =>
        WithBrowserAsync(async (relay, _) =>
    {
        await SignInBrowserAsync(relay);
        using var target = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        var machine = await relay.MachineAsync();
        await using var publishing = await machine.OpenAsync(Host(target, port), relay.Token);
        await exercise(relay, target, publishing);
    });

    private static string LongPreviewHost(string firstLabel)
    {
        // Leave 13 bytes for the first label (xn--bcher-kva) in a 253-byte Wisp hostname.
        var label = new string('a', 63);
        return $"{firstLabel}.{label}.{label}.{label}.{new string('b', 39)}.invalid";
    }

    [TestMethod]
    [DataRow("B\u00fccher", "xn--bcher-kva", "bucher")]
    [DataRow("stra\u00dfe", "xn--strae-oqa", "strasse")]
    [DataRow("\u03c2", "xn--3xa", "xn--4xa")]
    public Task BrowserAndDesktopPreviewsUseOnlyTheSelectedInternationalizedHost(string label, string encoded, string other) =>
        WithPreviewAsync(8080, async (relay, target, _) =>
        {
            var address = LongPreviewHost(label);
            var expected = LongPreviewHost(encoded);
            await GrantAsync(relay, "http", 8080, previewHost: (address, expected));

            var ct = relay.Token;
            var machine = await relay.MachineAsync();
            var request = new DesktopRequest(DesktopAction.Connect, "web", 8080, "http", address);
            var reply = await machine.Viewers.RequestAsync(request, ct);
            using var socket = new ClientWebSocket();
            await DesktopSocket.OpenAsync(socket, relay.Origin, reply.Ticket!, relay.Transport, ct);
            await ReceiveAsync(socket, ct);

            Task Open(uint id, string host) => socket.SendAsync(new ArraySegment<byte>(Wisp.Open(id, new UriBuilder("http", host, 8080).Uri)),
                WebSocketMessageType.Binary, true, ct);
            await Open(1, expected);
            await Open(2, LongPreviewHost(other));
            CollectionAssert.AreEqual(new byte[] { 4, 2, 0, 0, 0, 0x48 }, await ReceiveAsync(socket, ct));
            using var app = await target.AcceptTcpClientAsync(ct);
            await app.GetStream().WriteAsync(new byte[] { 42 }, ct);
            CollectionAssert.AreEqual(new byte[] { 2, 1, 0, 0, 0, 42 }, await ReceiveAsync(socket, ct));
        });

    [TestMethod]
    public void PreviewFormChecksHostSyntaxWithoutApplyingIdnRules()
    {
        const string host = "\u05d01.invalid";
        Assert.IsNull(PortalFields.HostnameError(host));
        Assert.IsNotNull(PortalFields.HostnameError($"https://{host}"));
        Assert.IsNotNull(PortalFields.HostnameError($"{host}:443"));
        Assert.IsNotNull(PortalFields.HostnameError($"{host}/path"));
    }

    [TestMethod]
    [DataRow("Bu\u0308cher\u3002xn--3xa.invalid", "xn--bcher-kva.xn--3xa.invalid")]
    [DataRow("\u0e04\u0e33.invalid", "xn--42c6g8c.invalid")]
    [DataRow("\uff37\uff45\uff42.invalid", "web.invalid")]
    [DataRow("co\u2024op.invalid", null)]
    [DataRow("co\u00adop.invalid", null)]
    [DataRow("coop.invalid", "coop.invalid")]
    public void PreviewNormalizesUnicodeLabelsWithoutLosingCharacters(string address, string? expected) =>
        Assert.AreEqual(expected, PortalFields.PreviewHost(address));

    [TestMethod]
    public Task PreviewChecksTheHostnameLimitAfterIdnEncoding() => WithPreviewAsync(80, async (relay, _, _) =>
    {
        Task<string> Submit(string host, HttpStatusCode expected) => SubmitAsync(relay, "/connect",
            new() { ["protocol"] = "http", ["name"] = "web", ["port"] = "80", ["address"] = host }, expected);

        var limit = LongPreviewHost("b\u00fccher");
        Assert.IsNull(PortalFields.HostnameError(limit));
        await Submit(limit, HttpStatusCode.OK);
        await Submit(LongPreviewHost("xn--bcher-kva"), HttpStatusCode.OK);
        await Submit("\u05d01.invalid", HttpStatusCode.OK);
        var cyrillic = new string('\u0430', 57) + ".invalid";
        Assert.IsNull(PortalFields.HostnameError(cyrillic));
        await GrantAsync(relay, "http", 80, previewHost: (cyrillic, "xn--80" + new string('a', 57) + ".invalid"));

        var oversizedAscii = new string('a', 64) + ".invalid";
        var rejected = Screen(await Submit(oversizedAscii, HttpStatusCode.BadRequest));
        Assert.AreEqual(PortalFields.HostnameError(oversizedAscii), rejected.Error);

        // A trailing DNS root dot also consumes a byte on the wire.
        var oversizedLabel = new string('\u00fc', 58) + ".invalid";
        foreach (var host in new[] { oversizedLabel, LongPreviewHost("b\u00fcchers"), limit + ".", "co\u00adop.invalid" })
        {
            Assert.IsNull(PortalFields.HostnameError(host));
            var form = Screen(await Submit(host, HttpStatusCode.BadRequest));
            Assert.IsNotNull(form.Error);
            Assert.Contains("Punycode", form.Error);
            Assert.Contains("63 bytes per label", form.Error);
            Assert.Contains("253 bytes total", form.Error);
            Assert.AreEqual(host, form.Address);
        }
    });

    [TestMethod]
    public Task WispOnlyOpensTheGrantedAuthorityAndLogoutTerminatesTheStream() => WithPreviewAsync(80, async (relay, target, _) =>
    {
        var snapshot = new MetricSnapshot();
        using var provider = snapshot.Listen();
        var ct = relay.Token;
        var grant = await GrantAsync(relay, "http", 80);
        using var viewer = grant.Socket();
        await grant.OpenAsync(relay, viewer);
        await ExpectRejectedAsync(relay, grant, HttpStatusCode.NotFound);
        var credit = await ReceiveAsync(viewer, ct);
        Assert.AreEqual(3, credit[0]);
        Assert.AreEqual(8, BinaryPrimitives.ReadInt32LittleEndian(credit.AsSpan(5)));
        Task Send(byte[] packet) => viewer.SendAsync(new ArraySegment<byte>(packet), WebSocketMessageType.Binary, true, ct);
        foreach (var packet in new byte[][]
        {
            [1, 1, 0, 0, 0, 1, 80, 0],
            [1, 1, 0, 0, 0, 1, 80, 0, .. "external.example"u8],
            [1, 1, 0, 0, 0, 1, 22, 0, .. "localhost"u8],
            [1, 1, 0, 0, 0, 2, 80, 0, .. "localhost"u8]
        })
        {
            await Send(packet);
            CollectionAssert.AreEqual(new byte[] { 4, 1, 0, 0, 0, 0x48 }, await ReceiveAsync(viewer, ct));
        }
        Assert.IsFalse(target.Pending());
        await Send([2, 1, 0, 0, 0, 1]);
        await Send([1, 2, 0, 0, 0, 1, 80, 0, .. "localhost"u8]);
        var bytes = RandomNumberGenerator.GetBytes(31000);
        await Send([2, 2, 0, 0, 0, .. bytes]);
        using var application = await target.AcceptTcpClientAsync(ct);
        var received = new byte[bytes.Length];
        await application.GetStream().ReadExactlyAsync(received, ct);
        CollectionAssert.AreEqual(bytes, received);
        for (byte n = 0; n < 7; n++) await Send([2, 2, 0, 0, 0, n]);
        Assert.AreEqual(3, (await ReceiveAsync(viewer, ct))[0]);
        await application.GetStream().WriteAsync("OK"u8.ToArray(), ct);
        CollectionAssert.AreEqual(new byte[] { 2, 2, 0, 0, 0, 79, 75 }, await ReceiveAsync(viewer, ct));
        await relay.UntilAsync(() => relay.Registry.List(42).Single().Bytes >= bytes.Length + 9);
        await Send([4, 2, 0, 0, 0, 2]);
        Assert.AreEqual(4, (await ReceiveAsync(viewer, ct))[0]);
        await Send([1, 3, 0, 0, 0, 1, 80, 0, .. "127.0.0.1"u8]);
        using var second = await target.AcceptTcpClientAsync(ct);
        await SubmitAsync(relay, "/?handler=Logout", []);
        await WaitForConnectionsAsync(relay);
        snapshot.AssertTraffic(provider, bytes.Length + 7, 2);
        AssertPortTraffic(relay, 80, bytes.Length + 9);
        await AssertDashboardSignedOutAsync(relay);
    });

    [TestMethod]
    public Task MalformedWispMessagesDoNotOpenOrRedirectAStream() => WithPreviewAsync(80, async (relay, target, _) =>
    {
        foreach (var malformed in new byte[][] { [1, 2], [1, 0, 0, 0, 0, 1, 80, 0, .. "localhost"u8] })
        {
            var grant = await GrantAsync(relay, "http", 80);
            using var socket = grant.Socket();
            await grant.OpenAsync(relay, socket);
            await ReceiveAsync(socket, relay.Token);
            await socket.SendAsync(new ArraySegment<byte>(malformed), WebSocketMessageType.Binary, true, relay.Token);
            await Assert.ThrowsAsync<WebSocketException>(() => ReceiveAsync(socket, relay.Token));
        }
        Assert.IsFalse(target.Pending());
    });

    [TestMethod]
    public Task WebPreviewBoundsParallelConnectionsAndReleasesTheirCapacity() => WithPreviewAsync(8080, async (relay, target, host) =>
    {
        var ticket = await GrantAsync(relay, "http", 8080);
        using var client = ticket.Socket();
        await ticket.OpenAsync(relay, client);
        await ReceiveAsync(client, relay.Token);
        Task Open(byte id) => client.SendAsync(new ArraySegment<byte>([1, id, 0, 0, 0, 1, 0x90, 0x1f, .. "localhost"u8]),
            WebSocketMessageType.Binary, true, relay.Token);
        for (byte id = 1; id <= 13; id++) await Open(id);
        CollectionAssert.AreEqual(new byte[] { 4, 13, 0, 0, 0, 0x49 }, await ReceiveAsync(client, relay.Token));
        await WaitForConnectionsAsync(relay, 12);
        using var first = await target.AcceptTcpClientAsync(relay.Token);
        first.Client.Shutdown(SocketShutdown.Send);
        Assert.AreEqual(4, (await ReceiveAsync(client, relay.Token))[0]);
        await Open(14);
        await WaitForConnectionsAsync(relay, 12);
        await host.DisposeAsync();
        await WaitForConnectionsAsync(relay);
    });

    [TestMethod]
    public Task PendingViewersAreLimitedAndExpireWithoutConsumingThePublishedPort() => WithBrowserAsync(async (relay, _) =>
    {
        await SignInBrowserAsync(relay);
        var tunnel = Mapping.Create(true, Tunnel, 1, relay.Ports.Reserve());
        await using var route = await (await relay.MachineAsync()).OpenAsync(tunnel, relay.Token);
        Task<string> Reserve(HttpStatusCode code) => SubmitAsync(relay, "/connect",
            new() { ["protocol"] = "http", ["port"] = "1", ["name"] = "web", ["address"] = "localhost" }, code);
        for (var n = 0; n < 16; n++) await Reserve(HttpStatusCode.OK);
        await Reserve(HttpStatusCode.TooManyRequests);
        Assert.AreEqual(0, relay.Registry.List(42).Single().Connections);
        relay.Clock.Advance(TimeSpan.FromMinutes(1));
        await Reserve(HttpStatusCode.OK);
    });

    [TestMethod]
    public Task BrowserSshSignsOnlyTheObservedExchangeAndRemembersTheVerifiedHost() => WithBrowserAsync(async (relay, vault) =>
    {
        var snapshot = new MetricSnapshot();
        using var provider = snapshot.Listen();
        await SignInBrowserAsync(relay);
        await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "terminal" });
        var key = relay.Profiles.Read(42).Keys.Single();
        using var app = new TcpListener(IPAddress.Loopback, 0);
        app.Start();
        var owner = await relay.MachineAsync();
        var ct = relay.Token;
        await using var hosted = await owner.OpenAsync(Host(app, 22), ct);
        await CheckProtocolAsync(relay, "port=22", "ssh");
        using var hostKey = RSA.Create(2048);
        var (exchange, request) = Exchange(hostKey, HashAlgorithmName.SHA512);
        var grant = await GrantAsync(relay, "ssh", 22, key.Id);
        using var web = grant.Socket();
        await grant.OpenAsync(relay, web);
        using var target = await app.AcceptTcpClientAsync(ct);
        var hello = JsonSerializer.Deserialize(await ReceiveAsync(web, ct, WebSocketMessageType.Text), TerminalJson.Default.SshGreeting);
        Assert.AreEqual("tester", hello!.Username);
        Assert.IsEmpty(hello.Fingerprint);
        CollectionAssert.AreEqual(key.PublicKey, hello.PublicKey);
        var greeting = "SSH-2.0-browser\r\n"u8.ToArray();
        await web.SendAsync(new ArraySegment<byte>(greeting), WebSocketMessageType.Binary, true, ct);
        var relayed = new byte[greeting.Length];
        await target.GetStream().ReadExactlyAsync(relayed, ct);
        CollectionAssert.AreEqual(greeting, relayed);
        await target.GetStream().WriteAsync(exchange, ct);
        var size = 0;
        while (size < exchange.Length) size += (await ReceiveAsync(web, ct)).Length;
        await relay.UntilAsync(() => relay.Registry.List(42).Single().Bytes == exchange.Length + greeting.Length);
        AssertPortTraffic(relay, 22, exchange.Length + greeting.Length);
        async Task<SshReply> Sign()
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(request, TerminalJson.Default.SshLogin);
            await web.SendAsync(new ArraySegment<byte>(body), WebSocketMessageType.Text, true, ct);
            return JsonSerializer.Deserialize(await ReceiveAsync(web, ct, WebSocketMessageType.Text), TerminalJson.Default.SshReply)!;
        }
        var result = await Sign();
        Assert.IsNull(result.Error);
        Assert.IsTrue(vault.Key.VerifyData(vault.LastLogin!, result.Signature!, HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1));
        byte[] expected = [.. Field(request.Session), 50, .. Field("tester"u8.ToArray()), .. Field("ssh-connection"u8.ToArray()),
            .. Field("publickey"u8.ToArray()), 1, .. Field("rsa-sha2-512"u8.ToArray()), .. Field(key.PublicKey)];
        CollectionAssert.AreEqual(expected, vault.LastLogin!);
        Assert.AreEqual(request.Host, relay.Profiles.Read(42).Fingerprint("web", 22));
        Assert.AreEqual(request.Host, Screen(await relay.Http.GetStringAsync("/keys", ct)).Hosts.Single().Fingerprint);
        Assert.IsNull((await Sign()).Signature);
        await ExpectSshRejectionCloseAsync(web, ct);
        await WaitForConnectionsAsync(relay);
        snapshot.AssertTraffic(provider, greeting.Length, exchange.Length);
        Assert.AreEqual(1, vault.Signatures);
        await RejectChangedHostAsync(relay, key, app, request.Host);
        var stillOpen = await GrantAsync(relay, "ssh", 22, key.Id);
        await SubmitAsync(relay, "/keys?handler=Forget", new() { ["name"] = "web", ["port"] = "22" });
        await ExpectRejectedAsync(relay, stillOpen, HttpStatusCode.NotFound);
        Assert.IsEmpty(relay.Profiles.Read(42).Hosts);
        var revoking = await GrantAsync(relay, "ssh", 22, key.Id);
        using var connected = revoking.Socket();
        await revoking.OpenAsync(relay, connected);
        using var second = await app.AcceptTcpClientAsync(ct);
        await SubmitAsync(relay, "/keys?handler=Revoke", new() { ["id"] = key.Id.ToString() });
        await WaitForConnectionsAsync(relay);
    });

    private static async Task RejectChangedHostAsync(LoopbackRelay relay, SshKey key, TcpListener app, string trusted)
    {
        var grant = await GrantAsync(relay, "ssh", 22, key.Id);
        using var client = grant.Socket();
        await grant.OpenAsync(relay, client);
        using var next = await app.AcceptTcpClientAsync(relay.Token);
        var hello = await ReceiveAsync(client, relay.Token, WebSocketMessageType.Text);
        Assert.AreEqual(trusted, JsonSerializer.Deserialize(hello, TerminalJson.Default.SshGreeting)!.Fingerprint);
        using var changed = RSA.Create(2048);
        var (wire, request) = Exchange(changed, HashAlgorithmName.SHA256);
        await next.GetStream().WriteAsync(wire, relay.Token);
        var received = 0;
        while (received < wire.Length) received += (await ReceiveAsync(client, relay.Token)).Length;
        var message = JsonSerializer.SerializeToUtf8Bytes(request, TerminalJson.Default.SshLogin);
        await client.SendAsync(new ArraySegment<byte>(message), WebSocketMessageType.Text, true, relay.Token);
        var response = JsonSerializer.Deserialize(await ReceiveAsync(client, relay.Token, WebSocketMessageType.Text), TerminalJson.Default.SshReply)!;
        Assert.IsNull(response.Signature);
        Assert.IsNotNull(response.Error);
        Assert.Contains("host key changed", response.Error);
        await ExpectSshRejectionCloseAsync(client, relay.Token);
        Assert.AreEqual(trusted, relay.Profiles.Read(42).Fingerprint("web", 22));
    }

    private static async Task ExpectSshRejectionCloseAsync(WebSocket socket, CancellationToken ct)
    {
        var end = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[1]), ct);
        Assert.AreEqual(WebSocketMessageType.Close, end.MessageType);
        Assert.AreEqual(WebSocketCloseStatus.PolicyViolation, end.CloseStatus);
    }

    [TestMethod]
    public void ForeignOrMismatchedExchangeCannotObtainAnSshLogin()
    {
        using var key = RSA.Create(2048);
        var (wire, login) = Exchange(key, HashAlgorithmName.SHA256);
        var handshake = new SshHandshake();
        Assert.ThrowsExactly<RelayError>(() => handshake.Authorize(login, "user", []));
        foreach (var bad in new[] { login with { Host = "other" }, login with { Session = new byte[32] }, login with { Algorithm = "ssh-rsa" } })
        {
            var check = new SshHandshake();
            foreach (var value in wire) check.Observe([value]);
            Assert.ThrowsExactly<RelayError>(() => check.Authorize(bad, "user", []));
        }
        foreach (var malformed in new byte[][] { [0, 0, 0, 0, 0, 0], [0, 0, 0, 6, 2, 20], [0, 0, 0, 6, 5, 20], [0, 0, 255, 255, 4, 20] })
        {
            var parser = new SshHandshake();
            parser.Observe("SSH-2.0-x\r\n"u8);
            Assert.ThrowsExactly<RelayError>(() => parser.Observe(malformed));
        }
        Assert.ThrowsExactly<RelayError>(() => new SshHandshake().Observe(new byte[65537]));
        foreach (var malformed in new byte[][] { [0, 0, 0, 1], [0, 0, 0, 0], [0, 0, 0, 1, 3] })
            Assert.ThrowsExactly<RelayError>(() => HostProof.Parse(malformed));
    }

    [TestMethod]
    [DataRow(256)]
    [DataRow(384)]
    [DataRow(521)]
    public void BrowserSshAcceptsSignedNistHostKeysButNotADifferentSession(int bits)
    {
        using var host = ECDsa.Create(bits switch { 256 => ECCurve.NamedCurves.nistP256, 384 => ECCurve.NamedCurves.nistP384, _ => ECCurve.NamedCurves.nistP521 });
        var digest = bits switch { 256 => HashAlgorithmName.SHA256, 384 => HashAlgorithmName.SHA384, _ => HashAlgorithmName.SHA512 };
        var algorithm = Encoding.ASCII.GetBytes($"ecdsa-sha2-nistp{bits}");
        var point = host.ExportParameters(false).Q;
        byte[] key = [.. Field(algorithm), .. Field(Encoding.ASCII.GetBytes($"nistp{bits}")), .. Field([4, .. point.X!, .. point.Y!])];
        var id = RandomNumberGenerator.GetBytes(bits == 521 ? 64 : bits / 8);
        var signature = host.SignData(id, digest);
        var half = signature.Length / 2;
        VerifyExchange(key, id, algorithm, [.. Field(signature[..half]), .. Field(signature[half..])]);
    }

    [TestMethod]
    public void BrowserSshAcceptsSignedEd25519HostKeysButNotADifferentSession()
    {
        var host = new Ed25519PrivateKeyParameters(RandomNumberGenerator.GetBytes(32));
        var id = RandomNumberGenerator.GetBytes(32);
        var signer = SignerUtilities.GetSigner("Ed25519");
        signer.Init(true, host);
        signer.BlockUpdate(id, 0, id.Length);
        VerifyExchange(OpenSshPublicKeyUtilities.EncodePublicKey(host.GeneratePublicKey()), id, "ssh-ed25519"u8.ToArray(), signer.GenerateSignature());
    }

    private static void VerifyExchange(byte[] key, byte[] id, byte[] algorithm, byte[] signature)
    {
        var (wire, login) = SignedExchange(key, id, algorithm, signature);
        var valid = new SshHandshake();
        valid.Observe(wire);
        var proof = valid.Authorize(login, "guest", key);
        CollectionAssert.AreEqual(id, proof[4..(4 + id.Length)]);
        var mismatch = new SshHandshake();
        mismatch.Observe(wire);
        id[0] ^= 1;
        Assert.ThrowsExactly<RelayError>(() => mismatch.Authorize(login, "guest", key));
    }

    private static byte[] Field(byte[] data)
    {
        byte[] packet = [0, 0, 0, 0, .. data];
        BinaryPrimitives.WriteInt32BigEndian(packet, data.Length);
        return packet;
    }

    private static (byte[] Wire, SshLogin Login) Exchange(RSA host, HashAlgorithmName digest)
    {
        var hash = RandomNumberGenerator.GetBytes(32);
        var signature = host.SignData(hash, digest, RSASignaturePadding.Pkcs1);
        var rsa = host.ExportParameters(false);
        byte[] publicKey = [.. Field("ssh-rsa"u8.ToArray()), .. Field(rsa.Exponent!), .. Field([0, .. rsa.Modulus!])];
        var algorithm = digest == HashAlgorithmName.SHA512 ? "rsa-sha2-512" : "rsa-sha2-256";
        return SignedExchange(publicKey, hash, Encoding.ASCII.GetBytes(algorithm), signature);
    }

    private static (byte[] Wire, SshLogin Login) SignedExchange(byte[] publicKey, byte[] hash, byte[] algorithm, byte[] signature)
    {
        static byte[] Frame(byte type, params byte[][] fields) => Field([4, type, .. fields.SelectMany(Field), 0, 0, 0, 0]);
        var fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(publicKey)).TrimEnd('=');
        byte[] proof = [.. Field(algorithm), .. Field(signature)];
        return ([.. "SSH-2.0-fixture\r\n"u8, .. Frame(20), .. Frame(31, publicKey, [1], proof)], new(hash, fingerprint, "rsa-sha2-512"));
    }
}
