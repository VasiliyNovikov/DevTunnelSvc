using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text;
using DevTunnelSvc.Relay;
using DevTunnelSvc.Tunnels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Playwright;
using static BrowserFixture;

namespace DevTunnelSvc.Tests;

public sealed partial class RelayTests
{
    private static Task WithViewerAssetsAsync(Func<LoopbackRelay, TestVault, Task> run) =>
        WithBrowserAsync(run, LoopbackRelay.WebRoot(), sharedHost: true);

    private static async Task WithPageAsync(LoopbackRelay relay, Func<IPage, Task> test, int displayScale = 1, bool hasTouch = false)
    {
        var cookie = await SignInBrowserAsync(relay);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await BrowserFixture.LaunchAsync(playwright, displayScale);
        await using var context = await browser.NewContextAsync(new()
        {
            IgnoreHTTPSErrors = true, Locale = "en-US", DeviceScaleFactor = displayScale, HasTouch = hasTouch
        });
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
        await WatchCatalogAsync(page);
        await page.GotoAsync(relay.Origin.AbsoluteUri);
        await WaitForPortalAsync(page, "dashboard");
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
            await CheckBackgroundTabAsync(page);
            await using var workspace = await Portal(page).ElementHandleAsync();
            Assert.IsNotNull(workspace);
            await ChangeTunnelsAsync(page);
            string[] expected = ["0 bytes", "1 byte", "999 bytes", "1 KB", "1 MB", "9.86 MB", "1 GB"];
            CollectionAssert.AreEqual(expected, await page.EvaluateAsync<string[]>("catalog.rows.map(r => r.traffic)"));
            CollectionAssert.AreEqual(expected, await page.EvaluateAsync<string[]>("catalog.rows.flatMap(r => r.ports.map(p => p.traffic))"));
            Assert.IsTrue(await page.EvaluateAsync<bool>("catalog.rows.every(r => !r.online && r.ports.every(p => !p.enabled))"));
            var host = relay.Registry.Claim(session, "web-0");
            try
            {
                relay.Registry.Publish(session, host.Id, 8080);
                await page.WaitForFunctionAsync("() => catalog.rows[0].ports[0].enabled");
                string[] commands = ["devtunnelsvc host azure/web-0:8080", "devtunnelsvc connect azure/web-0:8080"];
                CollectionAssert.AreEqual(commands, await page.EvaluateAsync<string[]>("catalog.rows[0].commands"));
                await OpenPublishedPortAsync(page, () => relay.Registry.Withdraw(session, host.Id, 8080));
                relay.Registry.Publish(session, host.Id, 8080);
                await page.WaitForFunctionAsync("() => catalog.rows[0].ports[0]?.enabled");
                await CopyExamplesAsync(page, commands, relay.Origin);
                await CheckTrafficRefreshAsync(page, relay, commands[0]);
            }
            finally { relay.Registry.Release(host); }
            await page.WaitForFunctionAsync("() => !catalog.rows[0].ports[0].enabled");
            Assert.AreEqual(8080, await page.EvaluateAsync<int>("catalog.rows[0].ports[0].number"));
            Assert.IsFalse(await page.EvaluateAsync<bool>("catalog.rows.flatMap(r => r.commands).some(c => c.startsWith('devtunnelsvc connect '))"));
            await SignOutFromKeysAsync(page);
            Assert.IsTrue(await workspace.EvaluateAsync<bool>("root => root.isConnected"), "Dashboard actions restarted the browser application.");
        }, displayScale: 2);
    });

    private static async Task CheckBackgroundTabAsync(IPage dashboard)
    {
        var background = await dashboard.Context.NewPageAsync();
        try
        {
            // Hidden frames can finish loading long before the browser resumes painting.
            await background.Clock.InstallAsync();
            await background.AddInitScriptAsync("if (self !== top) window.requestAnimationFrame = () => 0;");
            var loading = new TaskCompletionSource<IRoute>(TaskCreationOptions.RunContinuationsAsynchronously);
            await background.RouteAsync("**/vendor/ui/client.js", route => loading.TrySetResult(route));
            var catalog = await background.RunAndWaitForResponseAsync(async () =>
            {
                await background.GotoAsync(dashboard.Url, new() { WaitUntil = WaitUntilState.DOMContentLoaded });
                var script = await loading.Task.WaitAsync(TimeSpan.FromSeconds(15));
                await background.Clock.FastForwardAsync(60_000);
                await Assertions.Expect(background.Locator("#workspace iframe")).ToHaveCountAsync(1);
                await script.ContinueAsync();
            }, "**/?handler=Catalog");
            Assert.IsTrue(catalog.Ok);
        }
        finally { await background.CloseAsync(); }
    }

    private static async Task ChangeTunnelsAsync(IPage page)
    {
        var portal = Portal(page);
        var history = await page.EvaluateAsync<int>("history.length");
        var size = page.ViewportSize!;
        await TypeInPortalAsync(page, size.Width - 96, 149, "draft");
        await page.Keyboard.PressAsync("Control+a");
        Assert.AreEqual("draft", await CopySelectionAsync(page));
        await portal.EvaluateAsync("""
            () => {
                const clipboardData = new DataTransfer();
                clipboardData.setData('text/plain', 'sample');
                document.activeElement.dispatchEvent(new ClipboardEvent('paste', { bubbles: true, cancelable: true, clipboardData }));
            }
            """);
        var create = await page.RunAndWaitForResponseAsync(() => page.Keyboard.PressAsync("Enter"), "**/?handler=Create");
        Assert.IsFalse(create.Request.IsNavigationRequest, "Creating a tunnel submitted the whole document.");
        await page.WaitForFunctionAsync("() => catalog.rows[0].name === 'sample'");
        await PaintAsync(portal);
        await ClickAsync(portal, 245, 222);
        await PaintAsync(portal);
        var delete = await page.RunAndWaitForResponseAsync(
            () => ClickAsync(portal, size.Width / 2 + 65, size.Height / 2 + 46), "**/?handler=Delete");
        Assert.IsFalse(delete.Request.IsNavigationRequest, "Deleting a tunnel submitted the whole document.");
        await page.WaitForFunctionAsync("() => !catalog.rows.some(r => r.name === 'sample')");
        Assert.AreEqual(history, await page.EvaluateAsync<int>("history.length"));
    }

    private static async Task CheckTrafficRefreshAsync(IPage page, LoopbackRelay relay, string command)
    {
        await page.Mouse.MoveAsync(47, 425);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(148, 425);
        await page.Mouse.UpAsync();
        var selected = await CopySelectionAsync(page);
        Assert.IsTrue(selected.Length > 0 && command.StartsWith(selected, StringComparison.Ordinal));
        // Clip the traffic label next to the first port, not the selected command below it.
        Task<byte[]> LabelAsync() => page.ScreenshotAsync(new() { Clip = new() { X = 284, Y = 308, Width = 66, Height = 22 } });
        var before = await LabelAsync();
        var pair = relay.Registry.Begin(42, "web-0", 8080);
        pair.CountToClient(2000);
        relay.Registry.End(pair);
        await page.WaitForFunctionAsync("() => catalog.rows[0].ports[0].traffic === '2 KB'");
        await PaintAsync(Portal(page));
        CollectionAssert.AreNotEqual(before, await LabelAsync(), "The new traffic value was not painted.");
        Assert.AreEqual(selected, await CopySelectionAsync(page), "A counter refresh discarded the selected CLI text.");
    }

    private static async Task CheckEditGesturesAsync(IPage page)
    {
        await TypeKeyNameAsync(page, "example");
        var editor = Portal(page);
        await editor.EvaluateAsync("""
            () => {
                const denied = async () => { throw new Error('No async clipboard in a sandbox.'); };
                Object.defineProperty(navigator, 'clipboard', { value: { readText: denied, writeText: denied } });
                document.execCommand = command => {
                    if (command !== 'copy') return false;
                    const clipboardData = new DataTransfer();
                    const event = new ClipboardEvent('copy', { bubbles: true, cancelable: true, clipboardData });
                    document.activeElement.dispatchEvent(event);
                    window.menuCopy = clipboardData.getData('text/plain');
                    return event.defaultPrevented;
                };
            }
            """);
        await LayoutShortcutAsync(editor, key: "a", code: "KeyQ");
        Assert.AreEqual("example", await CopySelectionAsync(page), "AZERTY Ctrl+A should select the key name.");
        await CheckEditMenuAsync(page, editor);
        var shortcuts = await editor.EvaluateAsync<string[]>("""
            () => [
                { key: 'l', code: 'KeyL', ctrlKey: true }, { key: 'f', code: 'KeyF', metaKey: true },
                { key: 'q', code: 'KeyA', ctrlKey: true },
                { key: '\u043c', code: 'KeyV', ctrlKey: true }, { key: 'Insert', code: 'Insert', shiftKey: true },
                { key: 'Insert', code: 'Insert', ctrlKey: true }, { key: 'Delete', code: 'Delete', shiftKey: true }
            ].filter(keys => !document.activeElement.dispatchEvent(new KeyboardEvent('keydown',
                { ...keys, bubbles: true, cancelable: true }))).map(keys => keys.code)
            """);
        await LayoutShortcutAsync(editor, key: "\u0444", code: "KeyA");
        var typed = await CopySelectionAsync(page);
        Assert.IsEmpty(shortcuts, $"Browser shortcuts consumed: {string.Join(',', shortcuts)}; text: {typed}");
        Assert.AreEqual("replacement", typed);
    }

    private static Task<bool> LayoutShortcutAsync(ILocator editor, string key, string code) => editor.EvaluateAsync<bool>("""
        (_, keys) => document.activeElement.dispatchEvent(new KeyboardEvent('keydown',
            { ...keys, bubbles: true, cancelable: true, ctrlKey: true }))
        """, new { key, code });

    private static async Task CheckEditMenuAsync(IPage page, ILocator editor)
    {
        // Select text before opening the menu so it offers all three actions.
        const int cut = 247, copy = 277, paste = 307;
        async Task ChooseAsync(float y)
        {
            await page.Keyboard.PressAsync("Control+a");
            var x = page.ViewportSize!.Width / 2 - 300;
            await page.Mouse.ClickAsync(x, 230, new() { Button = MouseButton.Right });
            await PaintAsync(editor);
            await page.Mouse.ClickAsync(x + 55, y);
            await PaintAsync(editor);
        }
        await ChooseAsync(copy);
        Assert.AreEqual("example", await editor.EvaluateAsync<string>("() => window.menuCopy"));
        await editor.EvaluateAsync("() => { window.menuCopy = null; }");
        await ChooseAsync(cut);
        Assert.AreEqual("example", await editor.EvaluateAsync<string>("() => window.menuCopy"));
        await page.Keyboard.PressAsync("Control+a");
        Assert.AreEqual("", await CopySelectionAsync(page), "Cut did not remove the copied selection.");
        await LayoutShortcutAsync(editor, key: "z", code: "KeyW");
        await page.Keyboard.PressAsync("Control+a");
        Assert.AreEqual("example", await CopySelectionAsync(page), "AZERTY Ctrl+Z should undo the cut.");
        await page.Keyboard.TypeAsync("pending");
        await page.EvaluateAsync("""
            () => {
                window.confirm = () => { window.requested = true; return window.allowPaste; };
                navigator.clipboard.readText = async () => { window.read = true; return 'replacement'; };
            }
            """);
        await ChooseAsync(paste);
        await page.WaitForFunctionAsync("() => window.requested");
        Assert.IsFalse(await page.EvaluateAsync<bool>("() => !!window.read"));
        await page.Keyboard.PressAsync("Control+a");
        Assert.AreEqual("pending", await CopySelectionAsync(page), "Declining paste should leave the field alone.");
        await page.EvaluateAsync("window.allowPaste = true");
        await ChooseAsync(paste);
        await page.WaitForFunctionAsync("() => window.read");
        await PaintAsync(editor);
    }

    private static async Task SignOutFromKeysAsync(IPage page)
    {
        var portal = Portal(page);
        var width = page.ViewportSize!.Width;
        await ClickAsync(portal, width - 145, 23);
        await WaitForPortalAsync(page, "keys");
        Assert.AreEqual("test-user", Screen(await page.ContentAsync()).User);
        await CheckEditGesturesAsync(page);
        await ClickAsync(portal, width - 64, 23);
        await WaitForPortalAsync(page, "welcome");
        Assert.IsNull(Screen(await page.ContentAsync()).User);
        Assert.AreEqual("/", new Uri(page.Url).PathAndQuery);
        Assert.AreEqual(401, await page.EvaluateAsync<int>("() => fetch('/?handler=Catalog').then(r => r.status)"));
    }

    private static async Task CopyExamplesAsync(IPage page, string[] commands, Uri origin)
    {
        await ExpandCommandsAsync(page);
        var width = page.ViewportSize!.Width;
        await ClickAsync(Portal(page), width - 145, 23);
        await WaitForPortalAsync(page, "keys");
        await page.GoBackAsync();
        await WaitForPortalAsync(page, "dashboard");
        await SubstituteClipboardAsync(page);
        await CopyAsync(page, width - 72, 162, $"devtunnelsvc server add azure https://{origin.Authority}");
        await CopyAsync(page, width - 95, 423, commands[0]);
        await CopyAsync(page, width - 95, 461, commands[1]);
    }

    private static async Task CheckWorkspaceAsync(IPage page)
    {
        var canvas = Portal(page).Locator("canvas");
        await Assertions.Expect(canvas).ToBeVisibleAsync(new() { Timeout = 45000 });
        Assert.IsTrue(await canvas.EvaluateAsync<bool>("c => c.width === c.clientWidth * devicePixelRatio"));
        Assert.IsTrue(await canvas.EvaluateAsync<bool>("() => self.origin === 'null'"));
        Assert.IsTrue(await canvas.EvaluateAsync<bool>("() => fetch('/?handler=Catalog').then(() => false, () => true)"));
        await CheckCatalogTextAsync(page, canvas, ColorScheme.Dark);
        await CheckCatalogTextAsync(page, canvas, ColorScheme.Light);
        // The canvas has no HTML buttons. Click the center of the right-aligned Create action.
        var bounds = await canvas.BoundingBoxAsync();
        Assert.IsNotNull(bounds);
        await ClickAsync(Portal(page), bounds.Width - 96, 149);
        await Assertions.Expect(Portal(page).Locator("input:focus,textarea:focus")).ToHaveCountAsync(1);
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(Portal(page).Locator("input:focus,textarea:focus")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("button,form:visible")).ToHaveCountAsync(0);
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
                    const scale = devicePixelRatio;
                    function hasInk(x, y, w, h) {
                        const pixels = ctx.getImageData(x * scale, y * scale, w * scale, h * scale).data;
                        let foreground = 0, background = 0;
                        for (let i = 0; i < pixels.length; i += 4) {
                            const value = (pixels[i] + pixels[i + 1] + pixels[i + 2]) / 3;
                            if (dark ? value > 165 : value < 105) foreground++;
                            if (dark ? value < 70 : value > 215) background++;
                        }
                        return foreground > 25 * scale * scale && background > w * h * scale * scale * .6;
                    }
                    // The middle of these short rows is blank, from the metrics down through the commands.
                    const middle = ctx.canvas.width / (2 * scale);
                    const fill = (x, y) => ctx.getImageData(x * scale, y * scale, 1, 1).data[0];
                    const page = fill(6, 222);
                    const row = fill(middle, 222);
                    const gap = Array.from({ length: 35 }, (_, i) => fill(middle, 290 + i)).filter(value => value === page);
                    return hasInk(84, 128, 120, 40) && hasInk(36, 204, 100, 20)
                        && hasInk(36, 224, 175, 20) && hasInk(285, 211, 85, 24)
                        && Math.abs(row - page) > 4 && fill(middle, 270) === row && gap.length >= 4;
                }
                """, new { png, dark = scheme == ColorScheme.Dark }),
            $"The {scheme} catalog needs legible labels and traffic, with a separate card around each tunnel and its commands.");
    }

    private static async Task OpenPublishedPortAsync(IPage page, Action withdraw)
    {
        await PaintAsync(Portal(page));
        var connection = await OpenPortAsync(page, 222);
        try
        {
            await WaitForPortalAsync(connection, "connect");
            var form = Screen(await connection.ContentAsync());
            Assert.AreEqual(8080, form.Port);
            Assert.AreEqual("web-0", form.Name);
            Assert.IsTrue(await connection.EvaluateAsync<bool>("window.opener === null"));
            await Assertions.Expect(Portal(page).Locator("canvas")).ToBeVisibleAsync();
            await ChooseSshAsync(connection);
            // Manage SSH keys is available only after switching this HTTP port to SSH.
            await ClickAsync(Portal(connection), connection.ViewportSize!.Width / 2 - 142, 385);
            await WaitForPortalAsync(connection, "keys");
            // Restore the previous in-document route after pairing but before the reloaded runtime subscribes.
            await connection.AddInitScriptAsync("""
                if (self === top && location.pathname === '/keys')
                    addEventListener('message', event => { if (event.data === 'portal-ready') history.back(); });
                """);
            await connection.ReloadAsync();
            await WaitForPortalAsync(connection, "connect");
            withdraw();
            var launch = await connection.RunAndWaitForResponseAsync(
                () => ClickAsync(Portal(connection), connection.ViewportSize!.Width / 2, 367), "**/connect");
            Assert.IsFalse(launch.Request.IsNavigationRequest, "A failed viewer launch reloaded the connection form.");
            Assert.AreEqual((int)HttpStatusCode.NotFound, launch.Status);
            await connection.WaitForFunctionAsync("() => document.body.dataset.ready && JSON.parse(document.body.dataset.screen).error");
            Assert.AreEqual("connect", Screen(await connection.ContentAsync()).Page);
        }
        finally { await connection.CloseAsync(); }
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
            await Task.WhenAny(connected.Task, page.Locator("body[data-failed=true]").WaitForAsync(new() { Timeout = 50000 }));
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
            var screen = page.Locator("#screen");
            await screen.FocusAsync();
            await page.Keyboard.PressAsync("Tab");
            await Assertions.Expect(screen).ToBeFocusedAsync();
            await page.Keyboard.PressAsync("ArrowRight");
            await Assertions.Expect(screen).ToBeFocusedAsync();
            await ClickAsync(page.Locator("#app"), 178, 23);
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
        await WithHostedViewerAsync(relay, vault, async (port, fingerprint) =>
        {
            await WithPageAsync(relay, async page =>
            {
                // Even a browser with a WebView host object must use the normal sandboxed WASM interface.
                await page.AddInitScriptAsync("if (self === top) (window.chrome ??= {}).webview = {};");
                await OpenSshAsync(page, relay.Origin, port, "app");
                await DecideHostAsync(page, message => message.Contains(fingerprint, StringComparison.Ordinal));
                await Assertions.Expect(page.Locator("body")).ToHaveAttributeAsync("data-status", "Connected", new() { Timeout = 15000 });
                await Assertions.Expect(page.Locator("#terminal canvas.avalonia-canvas")).ToBeVisibleAsync();
                await Assertions.Expect(page.Locator("#terminal canvas, iframe")).ToHaveCountAsync(1);
                await page.Touchscreen.TapAsync(104, 126);
                await PaintAsync(page.Locator("#app"));
                await Assertions.Expect(page.Locator("#terminal textarea")).ToBeFocusedAsync();
                if (OperatingSystem.IsWindows())
                    await page.WaitForFunctionAsync("() => window.received.includes('Hosted app')");
                else
                {
                    await SendTerminalLineAsync(page, "hosted");
                    await page.WaitForFunctionAsync("() => window.received.includes('1\\thosted')");
                }
                await CheckAlternateScreenAsync(page);
                await CheckWideGlyphsAsync(page);
                AssertHostTrusted(relay, vault, port, fingerprint);
                await CheckTerminalCopyAsync(page);
                var licenses = await page.Context.RunAndWaitForPageAsync(() => ViewerToolAsync(page, "Licenses"));
                try
                {
                    await Assertions.Expect(licenses.Locator("#app canvas.avalonia-canvas")).ToBeVisibleAsync(new() { Timeout = 30000 });
                    await Assertions.Expect(licenses).ToHaveTitleAsync("DevTunnelSvc Licenses");
                    Assert.IsTrue(await licenses.EvaluateAsync<bool>("window.opener === null"));
                }
                finally { await licenses.CloseAsync(); }
            }, hasTouch: true);
        });
    });

    [TestMethod]
    public Task GhosttyConnectsOnlyWithAFreshLaunch() => WithViewerAssetsAsync(async (relay, vault) =>
    {
        var host = PublishPort(relay, "web", 22);
        try
        {
            await WithPageAsync(relay, async page =>
            {
                // Let redemption succeed, then expire the grant before the viewer opens its socket.
                await page.RouteAsync("**/viewer/terminal.js", async route =>
                {
                    relay.Clock.Advance(TimeSpan.FromMinutes(1));
                    await route.ContinueAsync();
                });
                await OpenSshAsync(page, relay.Origin, 22, "app");
                await Assertions.Expect(page.Locator("body[data-failed=true]")).ToHaveAttributeAsync("data-status",
                    "SSH connection ended. Reconnect to try again.", new() { Timeout = 30000 });
                AssertHostRejected(relay, vault);
                await ViewerToolAsync(page, "Reconnect");
                await WaitForPortalAsync(page, "connect");
            });
        }
        finally { relay.Registry.Release(host); }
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
            await OpenSshAsync(page, relay.Origin, 2222, Environment.UserName);
            await DecideHostAsync(page, _ => false);
            await Assertions.Expect(page.Locator("body[data-failed=true]")).ToHaveAttributeAsync("data-status", "Host not trusted.", new() { Timeout = 30000 });
            AssertHostRejected(relay, vault);

            async Task ReconnectAsync(bool firstTrust)
            {
                await ViewerToolAsync(page, "Reconnect");
                await WaitForPortalAsync(page, "connect");
                await LoginAsync(page, Environment.UserName);
                await OpenViewerAsync(page, relay.Origin);
                if (firstTrust) await DecideHostAsync(page, _ => true);
                await page.WaitForFunctionAsync("() => window.received?.includes('Terminal ready')");
            }

            await ReconnectAsync(firstTrust: true);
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
            await ReconnectAsync(firstTrust: false);
            Assert.AreEqual(2, vault.Signatures);
        });
    });

    private static async Task SendTerminalLineAsync(IPage page, string text)
    {
        await page.Keyboard.TypeAsync(text);
        await page.Keyboard.PressAsync("Enter");
    }

    private static async Task CheckTerminalCopyAsync(IPage page)
    {
        await SubstituteClipboardAsync(page);
        var grid = await page.EvaluateAsync<float[]>("""
            () => {
                const ui = window.relayTerminal;
                ui.write(new TextEncoder().encode('\x1b[2J\x1b[Hfirst\r\nmiddle\r\nfinal'));
                return [innerWidth / ui.cols, (innerHeight - ui.top) / ui.rows, ui.top];
            }
            """);
        async Task CopyLine(int row, string expected)
        {
            var y = grid[2] + (row + .5f) * grid[1];
            await page.Mouse.MoveAsync(grid[0] / 2, y);
            await page.Mouse.DownAsync();
            await page.Mouse.MoveAsync(grid[0] * (expected.Length - .5f), y);
            await page.Mouse.UpAsync();
            // Move slightly during the Copy click. Toolbar capture must not extend the selection.
            await page.Mouse.MoveAsync(131, 23);
            await page.Mouse.DownAsync();
            await page.Mouse.MoveAsync(133, 23);
            await page.Mouse.UpAsync();
            await Assertions.Expect(page.Locator("body")).ToHaveAttributeAsync("data-status", "Copied.");
            Assert.AreEqual(expected, await page.EvaluateAsync<string>("window.copied"));
        }
        await CopyLine(1, "middle");
        await page.EvaluateAsync("exit => window.relayTerminal.paste(exit)", OperatingSystem.IsWindows() ? "y" : "\u0004");
        await Assertions.Expect(page.Locator("body")).ToHaveAttributeAsync("data-status", "Disconnected", new() { Timeout = 15000 });
        await CopyLine(2, "final");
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
                    const top = window.relayTerminal.top;
                    const h = Math.round((image.height - top) / window.relayTerminal.rows);
                    const context = document.createElement('canvas').getContext('2d');
                    context.drawImage(image, 0, -top);
                    const glyphs = [0, 1, 2, 3].map(i => context.getImageData(i * w, 0, w, h).data.filter((_, n) => n % 4 === 0));
                    const changed = i => glyphs[i].some((pixel, n) => pixel !== glyphs[i + 1][n]);
                    return changed(0) && changed(2) && glyphs.every(glyph => glyph.some(pixel => pixel > 64));
                }
                """, png), "The terminal did not draw distinct CJK and emoji glyphs.");
    }

    private static async Task OpenSshAsync(IPage page, Uri origin, int port, string username)
    {
        await using var workspace = await Portal(page).ElementHandleAsync();
        Assert.IsNotNull(workspace);
        await ClickAsync(Portal(page), page.ViewportSize!.Width - 145, 23);
        await WaitForPortalAsync(page, "keys");
        Assert.IsTrue(await workspace.EvaluateAsync<bool>("root => root.isConnected"), "Opening SSH keys restarted the browser application.");
        await TypeKeyNameAsync(page, "browser");
        var add = await page.RunAndWaitForResponseAsync(() => page.Keyboard.PressAsync("Enter"),
            new Uri(origin, "/keys?handler=Add").AbsoluteUri);
        Assert.AreEqual((int)HttpStatusCode.Redirect, add.Status);
        await page.WaitForFunctionAsync("() => document.body?.dataset.ready && JSON.parse(document.body.dataset.screen).keys.length === 1");
        var key = Screen(await page.ContentAsync()).Keys.Single();
        Assert.AreEqual("browser", key.Label);
        Assert.StartsWith("ssh-rsa ", key.PublicKey!);
        await CopyPublicKeyAsync(page, key.PublicKey!);
        await ClickAsync(Portal(page), 68, 23);
        await WaitForPortalAsync(page, "dashboard");
        Assert.IsTrue(await workspace.EvaluateAsync<bool>("root => root.isConnected"), "Changing keys restarted the browser application.");
        await SelectViewerAsync(page, origin, port, "ssh");
        await LoginAsync(page, username);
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
        await OpenViewerAsync(page, origin);
    }

    private static async Task DecideHostAsync(IPage page, Func<string, bool> trust)
    {
        var prompt = page.Locator("#app[aria-label^='Trust this SSH host? SHA256:']");
        await prompt.WaitForAsync();
        var message = await prompt.GetAttributeAsync("aria-label");
        Assert.IsNotNull(message);
        await PaintAsync(prompt);
        var size = page.ViewportSize!;
        await ClickAsync(prompt, size.Width / 2 + (trust(message) ? 135 : 217), size.Height / 2 + 68);
    }

    private static async Task SelectViewerAsync(IPage page, Uri origin, int port, string protocol)
    {
        Assert.AreEqual(port, await page.EvaluateAsync<int>("catalog.rows[0].ports.find(p => p.enabled).number"));
        await page.GotoAsync(new Uri(origin, $"/connect?name=web&port={port}").AbsoluteUri);
        await WaitForPortalAsync(page, "connect");
        var form = Screen(await page.ContentAsync());
        Assert.AreEqual(protocol, form.SelectedProtocol);
        Assert.AreEqual(port, form.Port);
    }

    private static async Task CheckZoomAsync(IPage page, string logicalWidth)
    {
        Task<double> WidthAsync() => page.EvaluateAsync<double>(logicalWidth);
        var baseline = await WidthAsync();
        async Task<double> ZoomAndResetAsync(string action)
        {
            await ViewerToolAsync(page, action);
            await page.WaitForFunctionAsync("() => document.body.dataset.zoom !== '1'");
            var width = await WidthAsync();
            await ViewerToolAsync(page, "Reset");
            await page.WaitForFunctionAsync("() => document.body.dataset.zoom === '1'");
            Assert.AreEqual(baseline, await WidthAsync());
            return width;
        }
        Assert.IsLessThan(baseline, await ZoomAndResetAsync("ZoomIn"));
        Assert.IsGreaterThan(baseline, await ZoomAndResetAsync("ZoomOut"));
    }

    private static async Task OpenViewerAsync(IPage page, Uri origin)
    {
        var ssh = Screen(await page.ContentAsync()).SelectedProtocol == "ssh";
        await ClickAsync(Portal(page), page.ViewportSize!.Width / 2, ssh ? 432 : 367);
        await page.WaitForURLAsync(new Uri(origin, "/Viewer").AbsoluteUri);
        Assert.IsTrue(await page.EvaluateAsync<bool>("crossOriginIsolated"));
        Assert.IsTrue(await page.EvaluateAsync<bool>("() => fetch('/?handler=Catalog').then(() => false, () => true)"));
    }
}
