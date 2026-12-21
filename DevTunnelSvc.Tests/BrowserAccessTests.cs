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
    private sealed class TestVault : ISshVault, IDisposable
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
        var page = await relay.Http.GetStringAsync("/", relay.Token);
        fields.Add("__RequestVerificationToken", FormValue(page, "__RequestVerificationToken"));
        using var form = new FormUrlEncodedContent(fields);
        using var result = await relay.Http.PostAsync(path, form, relay.Token);
        var content = await result.Content.ReadAsStringAsync(relay.Token);
        Assert.AreEqual(expected, result.StatusCode, path);
        if (path == "/connect" && expected == HttpStatusCode.OK && !fields.ContainsKey("native"))
        {
            Assert.AreEqual("origin", result.Headers.GetValues("Referrer-Policy").Single());
            var kind = fields["protocol"] == "ssh" ? "terminal" : "preview";
            var viewer = "https://" + ViewerHost(relay, kind);
            Assert.Contains($"form-action {viewer}", result.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Contains($"action=\"{viewer}/Viewer\"", content);
        }
        if ((int)expected >= 400) Assert.IsFalse(string.IsNullOrEmpty(Screen(content).Error));
        return content;
    }

    private static async Task WithBrowserAsync(Func<LoopbackRelay, TestVault, Task> run, string? webRoot = null, bool sharedHost = false)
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

    private static async Task<DesktopTicket> DesktopTicketAsync(LoopbackRelay relay, int port)
    {
        var key = relay.Profiles.Read(42).Keys.Single();
        var form = SshForm(port, key.Id, username: "app");
        form["native"] = "true";
        var response = await SubmitAsync(relay, "/connect", form, HttpStatusCode.OK);
        Assert.DoesNotContain("<script", response);
        return JsonSerializer.Deserialize(PageAttribute(response, "data-ticket"), PortalJson.Default.DesktopTicket)!;
    }

    [TestMethod]
    public Task DesktopTicketsRequireTheIssuingDashboardAndAnActiveLogin() => WithBrowserAsync(async (relay, _) =>
    {
        await SignInBrowserAsync(relay);
        await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "native" });
        var host = PublishPort(relay, "web", 22);
        try
        {
            await SubmitAsync(relay, "/connect", new()
            {
                ["name"] = "web",
                ["port"] = "22",
                ["native"] = "true",
                ["protocol"] = "http"
            }, HttpStatusCode.NotFound);
            var ticket = await DesktopTicketAsync(relay, 22);
            await Rejected(ticket, host: ViewerHost(relay, "terminal"));
            await Rejected(ticket, origin: relay.Origin.GetLeftPart(UriPartial.Authority));
            relay.Clock.Advance(TimeSpan.FromMinutes(1));
            await Rejected(ticket);
            await SignInBrowserAsync(relay);
            var fresh = await DesktopTicketAsync(relay, 22);
            await SubmitAsync(relay, "/?handler=Logout", []);
            await Rejected(fresh);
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

    private static Task WithDesktopViewerAsync(Func<LoopbackRelay, TestVault, int, string, Task> run) => WithBrowserAsync(async (relay, vault) =>
    {
        await SignInBrowserAsync(relay);
        await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "desktop" });
        await WithHostedViewerAsync(relay, vault, (port, fingerprint) => run(relay, vault, port, fingerprint));
    });

    [TestMethod]
    public Task DesktopSshRequiresAOneUseProofAndTrustBeforeSigning() =>
        WithDesktopViewerAsync(async (relay, vault, port, fingerprint) =>
        {
            var ct = relay.Token;
            var terminal = new SampleTerminal(fingerprint, accept: false);
            var ticket = await DesktopTicketAsync(relay, port);
            Task Open(DesktopTicket grant) => DesktopSsh.ConnectAsync(relay.Origin, grant, terminal, relay.Transport, ct);
            Assert.DoesNotContain(ticket.Proof, ticket.ToString());
            await Assert.ThrowsAsync<InvalidDataException>(() => Open(ticket with { Proof = "short" }));
            await Assert.ThrowsAsync<InvalidDataException>(() => Open(ticket with { Proof = "X" + ticket.Proof[1..] }));
            await Assert.ThrowsAsync<InvalidDataException>(() => DesktopSsh.ConnectAsync(relay.InsecureOrigin, ticket, terminal, relay.Transport, ct));
            await Assert.ThrowsAsync<WebSocketException>(() => Open(ticket with { Proof = new string('0', 64) }));
            await ExpectRejectedAsync(relay, new(relay.Origin.Authority, ticket.Id, ""), HttpStatusCode.NotFound);

            // Rejecting one tab's host must not revoke another tab's pending grant.
            var accepted = await DesktopTicketAsync(relay, port);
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
            await WaitForConnectionsAsync(relay);
        });

    [TestMethod]
    public Task DesktopSshRejectsAChangedHostWithoutPromptingOrSigning() =>
        WithDesktopViewerAsync(async (relay, vault, port, fingerprint) =>
        {
            var pin = AppAccess.Fingerprint("previous host"u8);
            relay.Profiles.Update(42, profile => profile with { Hosts = [new("web", port, pin)] });
            var viewer = new SampleTerminal(fingerprint, accept: false);
            var ticket = await DesktopTicketAsync(relay, port);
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
        internal string? Failure { get; private set; }
        internal bool Prompted { get; private set; }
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
            resize(28, 91);
            if (!OperatingSystem.IsWindows()) send("native\r"u8.ToArray());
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
        await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "host-key" });
        var duplicate = await SubmitAsync(relay, "/keys?handler=Add", new() { ["label"] = "host-key" }, HttpStatusCode.Conflict);
        Assert.Contains("already in use", duplicate);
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
    private static readonly string[] InvalidDesktopTargets = ["name=UPPER&port=22", "name=web&port=0", "name=web&port=65536"];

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
        using var desktop = await relay.Http.GetAsync("/connect?desktop=1&name=web&port=443", relay.Token);
        Assert.AreEqual(HttpStatusCode.NotFound, desktop.StatusCode);
        Assert.Contains("not enabled", await desktop.Content.ReadAsStringAsync(relay.Token));
    }

    [TestMethod]
    public Task ViewerOriginsCannotServeTheDashboardOrReuseALoggedOutSession() => WithBrowserAsync(async (relay, _) =>
    {
        var ct = relay.Token;
        var first = await SignInBrowserAsync(relay);
        using var dashboard = await relay.Http.GetAsync("/", ct);
        Assert.IsTrue(dashboard.Headers.CacheControl!.NoStore);
        Assert.AreEqual("no-referrer", dashboard.Headers.GetValues("Referrer-Policy").Single());
        var policy = dashboard.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'self'", policy);
        Assert.Contains("frame-ancestors 'none'", policy);
        Assert.DoesNotContain("wasm-unsafe-eval", policy);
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

    private static async Task<Viewer> GrantAsync(LoopbackRelay relay, string protocol, int port, Guid? key = null)
    {
        var host = ViewerHost(relay, protocol == "ssh" ? "terminal" : "preview");
        var page = await SubmitAsync(relay, "/connect", new()
        {
            ["name"] = "web",
            ["port"] = port.ToString(CultureInfo.InvariantCulture),
            ["protocol"] = protocol,
            ["address"] = "localhost",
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
        AssertViewer(launch, await launch.Content.ReadAsStringAsync(relay.Token), host, protocol, port, relay.Origin);
        using var repeat = await TransferAsync();
        Assert.AreEqual(HttpStatusCode.NotFound, repeat.StatusCode);
        return new(host, code, $"{cookie.Name}={cookie.Value}");
    }

    private static void AssertViewer(HttpResponseMessage response, string html, string host, string protocol, int port, Uri dashboard)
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
        Assert.Contains(web ? $"{protocol}://localhost:{port}/" : $"tester@web:{port}", html);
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
        Assert.Contains("hostname", await Invalid("http", "address", "x/../"));
        await Invalid("http", "address", "");
        await Invalid("http", "port", "0", HttpStatusCode.NotFound);
        await Invalid("http", "name", "UPPER", HttpStatusCode.NotFound);
        await Invalid("", "address", "localhost", HttpStatusCode.NotFound);
        Assert.Contains("not enabled", await Invalid("other", "address", "localhost"));
        foreach (var username in new[] { "", "abc\nxyz", new string('x', 129) })
            Assert.Contains("SSH username", await Invalid("ssh", "username", username));
        await Invalid("ssh", "username", "user", HttpStatusCode.NotFound);
    });

    [TestMethod]
    public Task DesktopViewerSignsInSeparatelyAndReturnsToTheValidatedLivePort() => WithBrowserAsync(async (relay, _) =>
    {
        foreach (var query in InvalidDesktopTargets)
        {
            using var denied = await relay.Http.GetAsync("/connect?desktop=1&" + query, relay.Token);
            Assert.AreEqual(HttpStatusCode.NotFound, denied.StatusCode);
        }
        const string page = "/connect?name=web&port=8022";
        using var unsigned = await relay.Http.GetAsync(page, relay.Token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, unsigned.StatusCode);
        using var signedIn = await AuthorizeBrowserAsync(relay, page + "&desktop=1&returnUrl=https://example.invalid/");
        Assert.AreEqual(HttpStatusCode.Redirect, signedIn.StatusCode);
        Assert.AreEqual(new Uri(relay.Origin, page), new Uri(relay.Origin, signedIn.Headers.Location!));
        using var offline = await relay.Http.GetAsync(page + "&desktop=1", relay.Token);
        Assert.AreEqual(HttpStatusCode.NotFound, offline.StatusCode);
        var host = PublishPort(relay, "web", 8022);
        try
        {
            for (var i = 0; i < 33; i++) await CheckProtocolAsync(relay, "port=8022&desktop=1", "ssh");
            Assert.HasCount(1, relay.Profiles.Read(42).Logins);
            await SignInBrowserAsync(relay);
            Assert.HasCount(2, relay.Profiles.Read(42).Logins);
        }
        finally { relay.Registry.Release(host); }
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
