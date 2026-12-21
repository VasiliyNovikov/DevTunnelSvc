using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Relay;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Playwright;

namespace DevTunnelSvc.Tests;

public sealed partial class RelayTests
{
    private static Task WithViewerAssetsAsync(Func<LoopbackRelay, TestVault, Task> run) =>
        WithBrowserAsync(run, LoopbackRelay.WebRoot(), sharedHost: true);

    private static async Task WithPageAsync(LoopbackRelay relay, Func<IPage, Task> test, int displayScale = 1)
    {
        var cookie = await SignInBrowserAsync(relay);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await BrowserFixture.LaunchAsync(playwright, displayScale);
        await using var context = await browser.NewContextAsync(new() { IgnoreHTTPSErrors = true, Locale = "en-US", DeviceScaleFactor = displayScale });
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
    public Task DashboardChoosesTrafficUnitsPerTunnel() => WithViewerAssetsAsync(async (relay, _) =>
    {
        using var session = new RelaySession(42, relay.Clock.GetUtcNow().AddMinutes(15));
        int[] totals = [0, 1, 999, 1_000, 1_000_000, 9_864_815, 1_000_000_000];
        for (var i = 0; i < totals.Length; i++)
        {
            var name = $"web-{i}";
            var host = PublishPort(relay, name, 8080);
            var pair = relay.Registry.Begin(session.User, name, 8080);
            pair.CountToHost(totals[i]);
            relay.Registry.End(pair);
            relay.Registry.Release(host);
        }
        await WithPageAsync(relay, async page =>
        {
            await CheckWorkspaceAsync(page);
            string[] expected = ["0 bytes", "1 byte", "999 bytes", "1 KB", "1 MB", "9.86 MB", "1 GB"];
            await Assertions.Expect(page.Locator(".traffic")).ToHaveTextAsync(expected);
            await Assertions.Expect(page.Locator(".port-traffic")).ToHaveTextAsync(expected);
            var card = page.Locator("article").First;
            await Assertions.Expect(card.Locator(".port-label")).ToHaveTextAsync("Last known ports");
            await Assertions.Expect(page.Locator(".ports a")).ToHaveCountAsync(0);
            var host = relay.Registry.Claim(session, "web-0");
            try
            {
                relay.Registry.Publish(session, host.Id, 8080);
                var link = card.Locator(".ports a");
                await Assertions.Expect(link).ToHaveTextAsync("8080", new() { Timeout = 15000 });
                await Assertions.Expect(card.Locator(".commands code"))
                    .ToHaveTextAsync(["devtunnelsvc host azure/web-0:8080", "devtunnelsvc connect azure/web-0:8080"]);
                await OpenPublishedPortAsync(page);
                var pair = relay.Registry.Begin(42, "web-0", 8080);
                pair.CountToClient(2000);
                relay.Registry.End(pair);
                await Assertions.Expect(card.Locator(".port-traffic")).ToHaveTextAsync("2 KB", new() { Timeout = 15000 });
            }
            finally { relay.Registry.Release(host); }
            await Assertions.Expect(card.Locator(".ports a")).ToHaveCountAsync(0, new() { Timeout = 15000 });
            await Assertions.Expect(card.Locator(".ports")).ToContainTextAsync("8080");
            await Assertions.Expect(card.Locator(".commands")).Not.ToContainTextAsync("devtunnelsvc connect");
        }, displayScale: 2);
    });

    private static async Task CheckWorkspaceAsync(IPage page)
    {
        var frame = page.FrameLocator("#workspace iframe");
        var canvas = frame.Locator("#app canvas");
        await Assertions.Expect(canvas).ToBeVisibleAsync(new() { Timeout = 45000 });
        Assert.IsTrue(await canvas.EvaluateAsync<bool>("c => c.width === c.clientWidth * devicePixelRatio"));
        Assert.IsTrue(await canvas.EvaluateAsync<bool>("() => self.origin === 'null'"));
        Assert.IsTrue(await canvas.EvaluateAsync<bool>("() => fetch('/?handler=Catalog').then(() => false, () => true)"));
        await CheckCatalogTextAsync(page, canvas, ColorScheme.Dark);
        await CheckCatalogTextAsync(page, canvas, ColorScheme.Light);
        // The canvas has no HTML buttons. Click the center of the right-aligned Create action.
        var bounds = await canvas.BoundingBoxAsync();
        Assert.IsNotNull(bounds);
        await frame.Locator("#app").ClickAsync(new() { Position = new() { X = bounds.Width - 96, Y = 45 } });
        await Assertions.Expect(page.Locator("#create")).ToBeVisibleAsync();
        await page.Keyboard.PressAsync("Escape");
        await page.GetByRole(AriaRole.Button, new() { Name = "Text view & CLI commands" }).ClickAsync();
        await Assertions.Expect(page.Locator("#text-view")).ToBeVisibleAsync();
    }

    private static async Task WaitForPixelsAsync(ILocator canvas, Func<string, Task<bool>> check, string failure)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!deadline.IsCancellationRequested)
        {
            var frame = await canvas.ScreenshotAsync();
            if (await check(Convert.ToBase64String(frame))) return;
        }
        Assert.Fail(failure);
    }

    private static async Task CheckCatalogTextAsync(IPage page, ILocator canvas, ColorScheme scheme)
    {
        await page.EmulateMediaAsync(new() { ColorScheme = scheme });
        await WaitForPixelsAsync(canvas, png => page.EvaluateAsync<bool>("""
                async ({ png, dark }) => {
                    const bytes = Uint8Array.from(atob(png), c => c.charCodeAt(0));
                    const image = await createImageBitmap(new Blob([bytes], { type: 'image/png' }));
                    const ctx = document.createElement('canvas').getContext('2d');
                    ctx.canvas.width = image.width;
                    ctx.canvas.height = image.height;
                    ctx.drawImage(image, 0, 0);
                    image.close();
                    // Keep the original device pixels: downsampling blends smaller status glyphs into the background.
                    function hasInk(x, y, w, h) {
                        const scale = devicePixelRatio;
                        const pixels = ctx.getImageData(x * scale, y * scale, w * scale, h * scale).data;
                        let foreground = 0, background = 0;
                        for (let i = 0; i < pixels.length; i += 4) {
                            const value = (pixels[i] + pixels[i + 1] + pixels[i + 2]) / 3;
                            if (dark ? value > 165 : value < 105) foreground++;
                            if (dark ? value < 70 : value > 215) background++;
                        }
                        return foreground > 25 * scale * scale && background > w * h * scale * scale * .6;
                    }
                    return hasInk(84, 12, 96, 50) && hasInk(36, 99, 100, 20)
                        && hasInk(36, 119, 175, 20) && hasInk(285, 106, 85, 24);
                }
                """, new { png, dark = scheme == ColorScheme.Dark }),
            $"The {scheme} catalog did not render contrasting headings, row labels and port traffic.");
    }

    private static async Task OpenPublishedPortAsync(IPage page)
    {
        await page.Locator("#view-toggle").ClickAsync();
        var view = page.FrameLocator("#workspace iframe").Locator("#app");
        var connection = await page.Context.RunAndWaitForPageAsync(() =>
            view.ClickAsync(new() { Position = new() { X = 255, Y = 121 } }));
        try
        {
            await Assertions.Expect(connection.Locator("#Port")).ToHaveValueAsync("8080");
            await Assertions.Expect(connection.Locator("#Name")).ToHaveValueAsync("web-0");
            Assert.IsTrue(await connection.EvaluateAsync<bool>("window.opener === null"));
        }
        finally { await connection.CloseAsync(); }
        await page.Locator("#view-toggle").ClickAsync();
    }

    [TestMethod]
    public Task GeckoLoadsApplicationScriptsAndWebSocketsInsideTheTunnel() => WithViewerAssetsAsync(async (relay, _) =>
    {
        await using var app = BrowserFixture.Loopback(WebApplication.CreateBuilder());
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
            await Assertions.Expect(page.Locator("#app .avalonia-native-host #screen")).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator("iframe")).ToHaveCountAsync(0);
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
    public Task GhosttyConnectsToHostedAppWithItsPublishedFingerprint() => WithViewerAssetsAsync(async (relay, vault) =>
    {
        var home = Directory.CreateTempSubdirectory("dts-browser-app-");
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
            var fingerprint = ((AppTunnel)route).Fingerprint;
            await WithPageAsync(relay, async page =>
            {
                await OpenSshAsync(page, relay.Origin, map.TunnelPort, "app",
                    message => message.Contains(fingerprint, StringComparison.Ordinal));
                await Assertions.Expect(page.Locator(".viewer-status")).ToHaveTextAsync("Connected", new() { Timeout = 15000 });
                await Assertions.Expect(page.Locator("#terminal canvas.avalonia-canvas")).ToBeVisibleAsync();
                await Assertions.Expect(page.Locator("#terminal canvas, iframe")).ToHaveCountAsync(1);
                if (OperatingSystem.IsWindows())
                    await page.WaitForFunctionAsync("() => window.received.includes('Hosted app')");
                else
                {
                    await SendTerminalLineAsync(page, "hosted");
                    await page.WaitForFunctionAsync("() => window.received.includes('1\\thosted')");
                }
                await CheckAlternateScreenAsync(page);
                await CheckWideGlyphsAsync(page);
                Assert.AreEqual(fingerprint, relay.Profiles.Read(42).Fingerprint("web", map.TunnelPort));
                Assert.AreEqual(1, vault.Signatures);
            });
        }
        finally { home.Delete(true); }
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
        await sshd.StartAsync($"ssh-rsa {Convert.ToBase64String(vault.PublicKey)}\n", hostKeyType, loginAlgorithm, relay.Token);
        var machine = await relay.MachineAsync();
        await using var route = await machine.OpenAsync(Mapping.Create(true, Tunnel, 2222, sshd.Port), relay.Token);
        await WithPageAsync(relay, async page =>
        {
            var trust = false;
            await OpenSshAsync(page, relay.Origin, 2222, Environment.UserName, _ => trust);
            await Assertions.Expect(page.Locator(".viewer-status.error")).ToHaveTextAsync("Host not trusted.", new() { Timeout = 30000 });
            Assert.AreEqual(0, vault.Signatures);
            Assert.IsEmpty(relay.Profiles.Read(42).Hosts);

            async Task ReconnectAsync()
            {
                await page.GetByRole(AriaRole.Link, new() { Name = "Reconnect" }).ClickAsync();
                await page.Locator("#Username").FillAsync(Environment.UserName);
                await OpenViewerAsync(page, relay.Origin);
                await page.WaitForFunctionAsync("() => window.received?.includes('Terminal ready')");
            }

            trust = true;
            await ReconnectAsync();
            await CheckZoomAsync(page, "window.relayTerminal.cols");
            var previous = await page.EvaluateAsync<int>("window.relayTerminal.cols");
            await page.SetViewportSizeAsync(930, 520);
            await page.WaitForFunctionAsync("width => window.relayTerminal.cols !== width", previous);
            await SendTerminalLineAsync(page, "loopback");
            await page.WaitForFunctionAsync("""
                () => {
                    const ui = window.relayTerminal;
                    const echoes = window.received.split('loopback');
                    return echoes.length >= 3 && echoes.at(-1).includes(`${ui.rows} ${ui.cols}`);
                }
                """);
            Assert.AreEqual(1, vault.Signatures);

            // A new session must negotiate the login signature again, even with a pinned host.
            trust = false;
            await ReconnectAsync();
            Assert.AreEqual(2, vault.Signatures);
        });
    });

    private static async Task SendTerminalLineAsync(IPage page, string text)
    {
        await page.Keyboard.TypeAsync(text);
        await page.Keyboard.PressAsync("Enter");
    }

    private static async Task CheckAlternateScreenAsync(IPage page)
    {
        var sent = await page.EvaluateAsync<string>("""
            () => {
                const ui = window.relayTerminal;
                const output = text => ui.write(new TextEncoder().encode(text));
                const wheel = deltaY => document.querySelector('#app').dispatchEvent(
                    new WheelEvent('wheel', { deltaY, cancelable: true, bubbles: true }));
                window.wheelInput = [];
                output('\x1b[?1049h\x1b[?1l');
                wheel(-33);
                output('\x1b[?1h');
                wheel(33);
                output('\x1b[?1049l');
                wheel(33);
                const sent = window.wheelInput.join('');
                delete window.wheelInput;
                return sent;
            }
            """);
        Assert.AreEqual("\x1b[A\x1bOB", sent);
    }

    private static async Task CheckWideGlyphsAsync(IPage page)
    {
        // Render four two-cell glyphs. Missing-glyph boxes would be identical even
        // though the SSH byte stream and the VT backing store contain the right text.
        await page.EvaluateAsync("""
            () => window.relayTerminal.write(new TextEncoder().encode(
                '\x1b[2J\x1b[H\x1b[?25l\u6f22\u5b57\u{1f680}\u{1f642}'))
            """);
        var surface = page.Locator("#terminal canvas.avalonia-canvas");
        await WaitForPixelsAsync(surface, png => page.EvaluateAsync<bool>("""
                async png => {
                    const image = new Image();
                    image.src = 'data:image/png;base64,' + png;
                    await image.decode();
                    const w = 2 * Math.round(image.width / window.relayTerminal.cols);
                    const h = Math.round(image.height / window.relayTerminal.rows);
                    const context = document.createElement('canvas').getContext('2d');
                    context.drawImage(image, 0, 0);
                    const glyphs = [0, 1, 2, 3].map(i => context.getImageData(i * w, 0, w, h).data.filter((_, n) => n % 4 === 0));
                    const changed = i => glyphs[i].some((pixel, n) => pixel !== glyphs[i + 1][n]);
                    return changed(0) && changed(2) && glyphs.every(glyph => glyph.some(pixel => pixel > 64));
                }
                """, png), "The terminal did not draw distinct CJK and emoji glyphs.");
    }

    private static async Task OpenSshAsync(IPage page, Uri origin, int port, string username, Func<string, bool> trust)
    {
        await page.Locator("a[href='/keys']").ClickAsync();
        await page.Locator("#label").FillAsync("browser");
        await page.Locator(".key-create button").ClickAsync();
        await Assertions.Expect(page.Locator(".public-key")).ToContainTextAsync("ssh-rsa ");
        await page.GotoAsync(origin.AbsoluteUri);
        await SelectViewerAsync(page, origin, port, "ssh");
        await page.Locator("#Username").FillAsync(username);
        await page.AddInitScriptAsync("""
            Object.defineProperty(window, 'relayTerminal', { configurable: true, set(ui) {
                window.received = '';
                const render = ui.write;
                const ready = ui.ready;
                ui.ready = (send, resize) => ready(
                    data => window.wheelInput ? window.wheelInput.push(data) : send(data), resize);
                const decoder = new TextDecoder();
                ui.write = data => {
                    render(data);
                    window.received += decoder.decode(data, { stream: true });
                };
                Object.defineProperty(window, 'relayTerminal', { configurable: true, value: ui });
            }});
            """);
        page.Dialog += async (_, dialog) => await (trust(dialog.Message) ? dialog.AcceptAsync() : dialog.DismissAsync());
        await OpenViewerAsync(page, origin);
    }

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
