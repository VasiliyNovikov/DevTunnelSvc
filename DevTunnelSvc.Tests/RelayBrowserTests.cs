using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using DevTunnelSvc.Relay;
using DevTunnelSvc.Tunnels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace DevTunnelSvc.Tests;

public sealed partial class RelayTests
{
    private static Task WithViewerAssetsAsync(Func<LoopbackRelay, TestVault, Task> run) =>
        WithBrowserAsync(run, LoopbackRelay.WebRoot(), sharedHost: true);

    private static async Task WithPageAsync(LoopbackRelay relay, Func<IPage, Task> test)
    {
        var cookie = await SignInBrowserAsync(relay);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new()
        {
            Channel = OperatingSystem.IsWindows() ? "msedge" : null
        });
        await using var context = await browser.NewContextAsync(new() { IgnoreHTTPSErrors = true, Locale = "en-US" });
        await context.AddCookiesAsync([new()
        {
            Name = cookie.Name.ToString(), Value = cookie.Value.ToString(), Url = relay.Origin.AbsoluteUri, Secure = true, HttpOnly = true
        }]);
        var page = await context.NewPageAsync();
        var diagnostics = new ConcurrentQueue<string>();
        page.PageError += (_, error) => diagnostics.Enqueue(error);
        page.RequestFailed += (_, request) => diagnostics.Enqueue(request.Failure ?? "Request failed.");
        page.Response += (_, response) => { if (!response.Ok) diagnostics.Enqueue($"{response.Status} {new Uri(response.Url).AbsolutePath}"); };
        page.Console += (_, line) => { if (line.Type == "error") diagnostics.Enqueue(line.Text); };
        await page.GotoAsync(relay.Origin.AbsoluteUri);
        try { await test(page); }
        catch
        {
            foreach (var entry in diagnostics.TakeLast(12)) Console.WriteLine(entry[..Math.Min(entry.Length, 300)]);
            Console.WriteLine(await page.Locator("body").InnerTextAsync());
            throw;
        }
    }

    [TestMethod]
    public async Task DashboardChoosesTrafficUnitsPerTunnel()
    {
        await using var relay = await LoopbackRelay.StartAsync(webRoot: LoopbackRelay.WebRoot());
        using var session = new RelaySession(42, relay.Clock.GetUtcNow().AddMinutes(15));
        int[] totals = [0, 1, 999, 1_000, 1_000_000, 9_864_815, 1_000_000_000];
        for (var i = 0; i < totals.Length; i++)
        {
            var name = $"web-{i}";
            relay.Registry.Allocate(session.User, name, ensure: false);
            var host = relay.Registry.Claim(session, name);
            host.Tunnel.CountToHost(totals[i]);
            relay.Registry.Release(host);
        }
        await WithPageAsync(relay, page => Assertions.Expect(page.Locator(".traffic"))
            .ToHaveTextAsync(["0 bytes", "1 byte", "999 bytes", "1 KB", "1 MB", "9.86 MB", "1 GB"]));
    }

    [TestMethod]
    public Task GeckoLoadsApplicationScriptsAndWebSocketsInsideTheTunnel() => WithViewerAssetsAsync(async (relay, _) =>
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.UseWebSockets();
        app.MapGet("/", () => Results.Content("""
            <!doctype html><title>Gecko test</title><script src="/site.js"></script>
            <body style="height:300vh;background:white"><h1>Test page</h1></body>
            """, "text/html"));
        app.MapGet("/site.js", () => Results.Content("""
            const socket = new WebSocket('ws://' + location.host + '/feed');
            socket.onopen = () => socket.send('ready');
            """, "text/javascript"));
        app.MapGet("/feed", async (HttpContext request) =>
        {
            using var socket = await request.WebSockets.AcceptWebSocketAsync();
            if ((await ReceiveAsync(socket, relay.Token, WebSocketMessageType.Text)).AsSpan().SequenceEqual("ready"u8))
                connected.TrySetResult();
        });
        await app.StartAsync(relay.Token);
        var map = Mapping.Create(true, Tunnel, 5173, new Uri(app.Urls.Single()).Port);
        await using var route = await (await relay.MachineAsync()).OpenAsync(map, relay.Token);
        await WithPageAsync(relay, async page =>
        {
            await SelectViewerAsync(page, relay.Origin, 5173, "http");
            await OpenViewerAsync(page, relay.Origin);
            await Task.WhenAny(connected.Task, page.Locator(".viewer-status.error").WaitForAsync(new() { Timeout = 50000 }));
            Assert.IsTrue(connected.Task.IsCompletedSuccessfully, "The embedded app did not reach its WebSocket.");
            await Assertions.Expect(page.Locator("#screen")).ToBeVisibleAsync();
            await CheckPreviewScrollbarAsync(page);
            await CheckZoomAsync(page, """
                () => {
                    const canvas = document.querySelector('#screen');
                    return canvas.width / canvas.getBoundingClientRect().width;
                }
                """);
            await page.GetByRole(AriaRole.Button, new() { Name = "Refresh" }).ClickAsync();
        });
    });

    private static async Task CheckPreviewScrollbarAsync(IPage page)
    {
        // The native scrollbar is painted into the canvas, not part of the viewer DOM.
        Task WaitForThumbAsync(double position) => page.WaitForFunctionAsync("""
            position => {
                const canvas = document.querySelector('#screen');
                const context = canvas.getContext('2d');
                const shade = y => context.getImageData(canvas.width - 3, canvas.height * y, 1, 1).data[0];
                return shade(position) + 50 < shade(.9);
            }
            """, position);
        await WaitForThumbAsync(.15);
        var bounds = await page.Locator("#screen").BoundingBoxAsync();
        Assert.IsNotNull(bounds);
        var x = bounds.X + bounds.Width - 3;
        await page.Mouse.MoveAsync(x, bounds.Y + bounds.Height * .15f);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(x, bounds.Y + bounds.Height * .5f);
        await page.Mouse.UpAsync();
        await WaitForThumbAsync(.5);
        await page.Mouse.ClickAsync(x, bounds.Y + bounds.Height * .1f);
        await WaitForThumbAsync(.15);
    }

    [TestMethod]
    public Task GeckoLoadsApplicationOverTlsOnlyWithATrustedCertificate() => WithViewerAssetsAsync(async (relay, _) =>
    {
        using var certificate = LoopbackRelay.IssueCertificate();
        using var site = new TcpListener(IPAddress.Loopback, 0);
        site.Start();
        var host = await relay.MachineAsync();
        await using var service = await host.OpenAsync(Host(site, 8443), relay.Token);
        await WithPageAsync(relay, async page =>
        {
            await SelectViewerAsync(page, relay.Origin, 8443, "https");
            await OpenViewerAsync(page, relay.Origin);
            using var client = await site.AcceptTcpClientAsync(relay.Token);
            await using var tls = new SslStream(client.GetStream());
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, relay.Token);
                Assert.Fail("The embedded browser trusted a self-signed server certificate.");
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException)
            {
                Assert.IsFalse(tls.IsAuthenticated);
                Assert.IsTrue(relay.Registry.List(42).Single().Bytes > 0);
            }
        });
    });

    [TestMethod]
    [DataRow("ed25519", null)]
    [DataRow("rsa", "rsa-sha2-512")]
    [DataRow("ed25519", "rsa-sha2-256")]
    public Task GhosttyConnectsToOpenSshWithAServerSideSigner(string hostKeyType, string? loginAlgorithm) => WithViewerAssetsAsync(async (relay, vault) =>
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("DEVTUNNELSVC_TEST_SSHD") != "1")
            Assert.Inconclusive("The real SSH terminal requires the disposable Linux sshd fixture.");
        using var sshd = new LoopbackSshd();
        vault.Key.KeySize = 3072;
        await sshd.StartAsync(relay.Token, $"ssh-rsa {Convert.ToBase64String(vault.PublicKey)}\n", hostKeyType, loginAlgorithm);
        var machine = await relay.MachineAsync();
        await using var route = await machine.OpenAsync(Mapping.Create(true, Tunnel, 2222, sshd.Port), relay.Token);
        await WithPageAsync(relay, async page =>
        {
            await page.Locator("a[href='/keys']").ClickAsync();
            await page.Locator("#label").FillAsync("browser");
            await page.Locator(".key-create button").ClickAsync();
            await Assertions.Expect(page.Locator(".public-key")).ToContainTextAsync("ssh-rsa ");
            await page.GotoAsync(relay.Origin.AbsoluteUri);
            await SelectViewerAsync(page, relay.Origin, 2222, "ssh");
            await page.Locator("#Username").FillAsync(Environment.UserName);
            var trust = false;
            page.Dialog += async (_, dialog) => await (trust ? dialog.AcceptAsync() : dialog.DismissAsync());
            await OpenViewerAsync(page, relay.Origin);
            await Assertions.Expect(page.Locator(".viewer-status.error")).ToHaveTextAsync("Host not trusted.", new() { Timeout = 30000 });
            Assert.AreEqual(0, vault.Signatures);
            Assert.IsEmpty(relay.Profiles.Read(42).Hosts);

            async Task ReconnectAsync()
            {
                await page.GetByRole(AriaRole.Link, new() { Name = "Reconnect" }).ClickAsync();
                await page.Locator("#Username").FillAsync(Environment.UserName);
                await OpenViewerAsync(page, relay.Origin);
                await page.Locator("body[data-ready]").WaitForAsync();
            }

            await page.AddInitScriptAsync("""
                Object.defineProperty(window, 'relayTerminal', { configurable: true, set(ui) {
                    window.received = '';
                    const render = ui.write;
                    ui.write = data => {
                        render(data);
                        window.received += new TextDecoder().decode(data);
                        if (window.received.includes('Terminal ready')) document.body.dataset.ready = 'true';
                        const echoes = window.received.split('loopback');
                        if (echoes.length >= 3 && echoes.at(-1).includes(`${ui.rows} ${ui.cols}`)) document.body.dataset.echo = 'true';
                    };
                    Object.defineProperty(window, 'relayTerminal', { configurable: true, value: ui });
                }});
                """);
            trust = true;
            await ReconnectAsync();
            await CheckZoomAsync(page, "window.relayTerminal.cols");
            var previous = await page.EvaluateAsync<int>("window.relayTerminal.cols");
            await page.SetViewportSizeAsync(930, 520);
            await page.WaitForFunctionAsync("width => window.relayTerminal.cols !== width", previous);
            await page.Keyboard.TypeAsync("loopback");
            await page.Keyboard.PressAsync("Enter");
            await page.Locator("body[data-echo]").WaitForAsync();
            Assert.AreEqual(1, vault.Signatures);

            // A new session must negotiate the login signature again, even with a pinned host.
            trust = false;
            await ReconnectAsync();
            Assert.AreEqual(2, vault.Signatures);
        });
    });

    private static async Task SelectViewerAsync(IPage page, Uri origin, int port, string protocol)
    {
        var number = port.ToString(CultureInfo.InvariantCulture);
        var link = page.Locator(".ports a");
        await Assertions.Expect(link).ToHaveTextAsync([number]);
        var address = await link.GetAttributeAsync("href");
        await page.GotoAsync(new Uri(origin, address).AbsoluteUri);
        await Assertions.Expect(page.Locator("#Protocol")).ToHaveValueAsync(protocol);
        await Assertions.Expect(page.Locator("#Port")).ToHaveValueAsync(number);
    }

    private static async Task CheckZoomAsync(IPage page, string logicalWidth)
    {
        Task<double> WidthAsync() => page.EvaluateAsync<double>(logicalWidth);
        var baseline = await WidthAsync();
        async Task<double> ZoomAndResetAsync(string action)
        {
            await page.GetByRole(AriaRole.Button, new() { Name = action }).ClickAsync();
            var width = await WidthAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Reset zoom" }).ClickAsync();
            Assert.AreEqual(baseline, await WidthAsync());
            return width;
        }
        Assert.IsLessThan(baseline, await ZoomAndResetAsync("Zoom in"));
        Assert.IsGreaterThan(baseline, await ZoomAndResetAsync("Zoom out"));
    }

    private static async Task OpenViewerAsync(IPage page, Uri origin)
    {
        await page.Locator("#connection button").ClickAsync();
        await page.WaitForURLAsync(new Uri(origin, "/Viewer").AbsoluteUri);
        Assert.IsTrue(await page.EvaluateAsync<bool>("crossOriginIsolated"));
        Assert.IsTrue(await page.EvaluateAsync<bool>("() => fetch('/?handler=Catalog').then(() => false, () => true)"));
    }
}
