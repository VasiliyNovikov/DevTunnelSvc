using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

internal static class BrowserFixture
{
    internal static WebApplication Loopback(WebApplicationBuilder builder)
    {
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        return builder.Build();
    }

    internal static Task<IBrowser> LaunchAsync(IPlaywright playwright, int displayScale = 1) => playwright.Chromium.LaunchAsync(new()
    {
        Channel = OperatingSystem.IsWindows() ? "msedge" : null,
        // Chromium's context-only DPR emulation doesn't scale ResizeObserver.devicePixelContentBoxSize.
        Args = displayScale == 1 ? [] : [$"--force-device-scale-factor={displayScale}"]
    });

    internal static ILocator Portal(IPage page) => page.FrameLocator("#workspace iframe").Locator("#app");

    // Observe only the public catalog snapshot delivered to the opaque XAML frame.
    internal static Task WatchCatalogAsync(IPage page) => page.AddInitScriptAsync("""
        if (top === self) {
            const send = MessagePort.prototype.postMessage;
            MessagePort.prototype.postMessage = function (data, ...other) {
                if (data?.kind === 'rows') window.catalog = JSON.parse(data.value);
                return send.call(this, data, ...other);
            };
        }
        """);

    internal static async Task WaitForPortalAsync(IPage page, string screen)
    {
        await page.WaitForFunctionAsync("""
            wanted => document.body?.dataset.ready && document.body.dataset.screen &&
                JSON.parse(document.body.dataset.screen).page === wanted && (wanted !== 'dashboard' || window.catalog)
            """, screen, new() { Timeout = 45000 });
        await Portal(page).Locator("canvas.avalonia-canvas").WaitForAsync();
        await PaintAsync(Portal(page));
    }

    internal static Task PaintAsync(ILocator surface) =>
        surface.EvaluateAsync("() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(() => done())))");

    internal static Task ClickAsync(ILocator surface, float x, float y) =>
        surface.ClickAsync(new() { Position = new() { X = x, Y = y } });

    internal static Task<IPage> OpenPortAsync(IPage catalog, float y) =>
        catalog.Context.RunAndWaitForPageAsync(() => ClickAsync(Portal(catalog), 251, y), new() { Timeout = 10000 });

    internal static async Task TypeInPortalAsync(IPage page, float x, float y, string text)
    {
        var portal = Portal(page);
        await ClickAsync(portal, x, y);
        await Assertions.Expect(portal.Locator("input:focus,textarea:focus")).ToHaveCountAsync(1);
        await page.Keyboard.TypeAsync(text);
        await PaintAsync(portal);
    }

    internal static Task LoginAsync(IPage page, string username) =>
        TypeInPortalAsync(page, page.ViewportSize!.Width / 2, 274, username);

    internal static Task ViewerToolAsync(IPage page, string name)
    {
        // The toolbar is right-aligned; positions are in logical pixels, independent of device scale.
        var offset = name switch
        {
            "Licenses" => 26, "Reconnect" => 60, "Fullscreen" => 94,
            "ZoomIn" => 134, "Reset" => 180, "ZoomOut" => 226,
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
        return ClickAsync(page.Locator("#app"), page.ViewportSize!.Width - offset, 23);
    }
}
