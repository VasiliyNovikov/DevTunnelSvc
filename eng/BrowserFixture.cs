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
}
