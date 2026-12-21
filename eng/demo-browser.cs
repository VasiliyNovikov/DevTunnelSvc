#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property StaticWebAssetsEnabled=false
#:package Microsoft.Playwright
#:include Repository.cs
#:include BrowserFixture.cs
#:project ../DevTunnelSvc/RelayProtocol/DevTunnelSvc.RelayProtocol.csproj
#:include ../DevTunnelSvc/Relay/Pages/WebDocument.cs
using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Relay.Pages;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Playwright;
using static BrowserFixture;

var windows = args is ["--windows", ..];
var options = windows ? args[1..] : args;
if (options is not ([] or ["--capture", _]) || (windows && !OperatingSystem.IsWindows()))
{
    Console.Error.WriteLine("Usage: dotnet eng/demo-browser.cs [--windows] [--capture DIRECTORY]");
    return 2;
}

// Only the inert document shell and public assets are shared with the relay, never its controllers.
var root = Path.Combine(Repository.Source, "Relay", "wwwroot");
var vendor = Path.Combine(root, "vendor");
var gecko = Path.Combine(vendor, "gecko-0.0.1", "gecko.wasm.zst");
if (!File.Exists(Path.Combine(vendor, "ui", "client.js")) ||
    !File.Exists(Path.Combine(vendor, "ghostty-0.4.0", "ghostty-vt.wasm")) ||
    !File.Exists(gecko))
{
    Console.Error.WriteLine("Prepare the local assets first: dotnet eng/relay-assets.cs --terminal --preview");
    return 2;
}

var output = options is ["--capture", var path] ? Path.GetFullPath(path, Repository.Root) : null;
var host = new DemoHost(output is not null);
await using var app = host.Build(root, gecko);
await app.StartAsync();
var origin = app.Urls.Single();
Console.WriteLine($"DevTunnelSvc Demo: {origin}/ (loopback, synthetic data and simulated shell only)");
if (output is not null) await DemoBrowser.CaptureAsync(origin, output);
if (windows)
{
    var demo = Path.Combine(Repository.Root, "eng", "demo.cs");
    string[] capture = output is null ? [] : ["--capture", Path.Combine(output, "windows.png")];
    var result = await Process.RunAsync("dotnet", [demo, "--viewers", origin, .. capture]);
    if (result.ExitCode != 0) return result.ExitCode;
    if (output is not null && !host.Reused)
        throw new InvalidOperationException("Reopening a Windows viewer discarded the dashboard login.");
}
else if (output is null) await app.WaitForShutdownAsync();
await app.StopAsync();
return 0;

internal sealed class DemoHost(bool capture)
{
    private readonly string marker = Guid.NewGuid().ToString("N");
    internal bool Reused { get; private set; }

    internal WebApplication Build(string root, string gecko)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { WebRootPath = root, ContentRootPath = Repository.Root });
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddControllersWithViews();
        var app = BrowserFixture.Loopback(builder);
        app.Use(ServeAsync);
        app.UseStaticFiles();
        app.MapGet("/vendor/gecko-0.0.1/gecko.wasm.zst", () => Results.File(gecko, "application/octet-stream"));
        app.MapControllers();
        app.MapGet("/demo.js", () => Results.File(Path.Combine(Repository.Root, "eng", "demo-browser.js"), "text/javascript"));
        return app;
    }

    private Task ServeAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (request.Host.Host != "127.0.0.1")
        {
            context.Response.StatusCode = 400;
            return Task.CompletedTask;
        }
        if (capture && request.Path == "/connect" && HttpMethods.IsGet(request.Method) && request.Query["desktop"] == "1")
        {
            const string name = "demo-viewer";
            if (request.Cookies[name] == marker) Reused = true;
            else context.Response.Cookies.Append(name, marker, new CookieOptions { HttpOnly = true, MaxAge = TimeSpan.FromMinutes(5) });
        }
        Policy(context);
        return next(context);
    }

    private static void Policy(HttpContext context)
    {
        var request = context.Request;
        var headers = context.Response.Headers;
        if (request.Path.StartsWithSegments("/vendor/ui")) headers.AccessControlAllowOrigin = "*";
        var forms = request.Path == "/connect" || request.Path == "/keys" || request.Path == "/" ? "'self'" : "'none'";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Cross-Origin-Embedder-Policy"] = "require-corp";
        var assets = $"http://{request.Host}/vendor/ui/";
        headers.ContentSecurityPolicy = request.Path == "/vendor/ui/workspace.html"
            ? $"default-src 'none'; script-src 'wasm-unsafe-eval' {assets}; connect-src {assets}; style-src 'unsafe-inline'; img-src data:; sandbox allow-scripts; frame-ancestors 'self'; base-uri 'none'; form-action 'none'"
            : "default-src 'none'; script-src 'wasm-unsafe-eval' 'self' blob:; connect-src 'self' blob: data:; " +
                $"img-src 'self' data:; style-src 'self' 'unsafe-inline'; worker-src blob:; frame-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action {forms}";
    }
}

internal static class DemoBrowser
{
    internal static async Task CaptureAsync(string origin, string path)
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await BrowserFixture.LaunchAsync(playwright);
        await using var highDpi = await BrowserFixture.LaunchAsync(playwright, displayScale: 3);
        var directory = Directory.CreateDirectory(path);
        foreach (var (view, url) in new[] { ("browser", "/"), ("browser-dark", "/"), ("browser-compact", "/"),
        ("terminal", "/connect?name=lab-tools&port=22") })
        {
            var compact = view == "browser-compact";
            var page = await (compact ? highDpi : browser).NewPageAsync(new()
            {
                ViewportSize = new() { Width = compact ? 370 : 1120, Height = 740 },
                DeviceScaleFactor = compact ? 3 : 1,
                ColorScheme = compact || view == "browser-dark" ? ColorScheme.Dark : ColorScheme.Light
            });
            page.PageError += (_, message) => Console.Error.WriteLine(message);
            await WatchCatalogAsync(page);
            await page.GotoAsync(origin + url);
            await WaitForPortalAsync(page, view == "terminal" ? "connect" : "dashboard");
            if (view == "terminal")
            {
                await LoginAsync(page, "demo");
                await page.ScreenshotAsync(new() { Path = Path.Combine(directory.FullName, "connect-ssh.png") });
                await page.Keyboard.PressAsync("Enter");
                await page.WaitForURLAsync("**/Viewer?*");
            }
            await page.Locator("body[data-ready]").WaitForAsync(new() { Timeout = 60000 });
            var output = Path.Combine(directory.FullName, view + ".png");
            await page.ScreenshotAsync(new() { Path = output });
            if (compact && !await Portal(page).Locator("canvas").EvaluateAsync<bool>("c => c.width === c.clientWidth * devicePixelRatio"))
                throw new InvalidOperationException("The high-DPI catalog canvas is being stretched.");
            if (view == "browser-dark") await CapturePreviewAsync(page, Path.Combine(directory.FullName, "gecko.png"));
            if (view == "browser") await CheckKeysAsync(page, origin, directory.FullName);
            await page.CloseAsync();
            Console.WriteLine($"Captured {output}");
        }
    }

    static async Task CheckKeysAsync(IPage page, string origin, string output)
    {
        async Task CaptureKeysAsync(string file)
        {
            await WaitForPortalAsync(page, "keys");
            await page.ScreenshotAsync(new() { Path = Path.Combine(output, file) });
        }

        await ClickAsync(Portal(page), 1060, 24);
        await CaptureKeysAsync("keys.png");
        await ClickAsync(Portal(page), 184, 243);
        await page.Keyboard.TypeAsync("test-key");
        await ClickAsync(Portal(page), 340, 245);
        await WaitForKeyAsync(page, true);
        await page.GotoAsync(origin + "/connect?name=lab-tools&port=2222");
        await WaitForPortalAsync(page, "connect");
        await WaitForKeyAsync(page, true);
        await page.ScreenshotAsync(new() { Path = Path.Combine(output, "connect.png") });
        await ClickAsync(Portal(page), 400, 384);
        await CaptureKeysAsync("keys-added.png");
        await ClickAsync(Portal(page), 213, 378);
        await WaitForKeyAsync(page, false);
        await page.GotoAsync(origin + "/connect?name=demo-api&port=8443");
        await WaitForPortalAsync(page, "connect");
        await page.ScreenshotAsync(new() { Path = Path.Combine(output, "connect-https.png") });
    }

    static Task<IJSHandle> WaitForKeyAsync(IPage page, bool added) => page.WaitForFunctionAsync("""
    added => document.body?.dataset.ready && JSON.parse(document.body.dataset.screen).keys.map(k => k.label).join() ===
        (added ? 'demo,test-key' : 'demo')
    """, added, new() { Timeout = 10000 });

    static async Task CapturePreviewAsync(IPage catalog, string output)
    {
        var preview = await OpenPortAsync(catalog, 167);
        try
        {
            await WaitForPortalAsync(preview, "connect");
            await preview.ScreenshotAsync(new() { Path = Path.ChangeExtension(output, "connect.png") });
            await ClickAsync(Portal(preview), 560, 367);
            await preview.WaitForURLAsync("**/Viewer?*");
            await preview.Locator("body[data-ready]").WaitForAsync(new() { Timeout = 60000 });
            if (!await preview.EvaluateAsync<bool>("window.opener === null") || !await Portal(catalog).Locator("canvas").IsVisibleAsync())
                throw new InvalidOperationException("The preview must open independently of the catalog.");
            await Assertions.Expect(preview.Locator("#app .avalonia-native-host #screen")).ToBeVisibleAsync();
            await Assertions.Expect(preview.Locator("button")).ToHaveCountAsync(0);
            await preview.ScreenshotAsync(new() { Path = output });
            await ViewerToolAsync(preview, "ZoomIn");
            await Assertions.Expect(preview.Locator("body")).ToHaveAttributeAsync("data-zoom", "1.1");
            await ViewerToolAsync(preview, "Reset");
            await Assertions.Expect(preview.Locator("body")).ToHaveAttributeAsync("data-zoom", "1");
            Console.WriteLine($"Captured {output}");
        }
        finally { await preview.CloseAsync(); }
    }

}

namespace DevTunnelSvc.Demo
{
    [AutoValidateAntiforgeryToken]
    public sealed class DemoController : Controller
    {
        private static readonly ConcurrentDictionary<string, Guid> keys = new([new("demo", Guid.NewGuid())]);
        private static readonly ConcurrentDictionary<string, int[]> tunnels = new([
            new("atlas-web", [8080]), new("demo-api", [443, 8443]), new("lab-tools", [22, 2222, 3000]), new("sandbox", [])
        ]);

        [HttpGet("/")]
        public IActionResult Catalog(string? handler)
        {
            if (handler == "Catalog") return new JsonResult(tunnels.OrderBy(t => t.Key).Select(t => Row(t.Key, t.Value)));
            return Dashboard();
        }

        private static object Row(string name, int[] ports)
        {
            var hosted = ports.Length > 0;
            var portTraffic = ports.Select(port => new
            {
                port,
                bytes = port switch
                {
                    22 => 202_630_000L,
                    8080 => 4_130L,
                    443 => 825_000L,
                    8443 => 10_000_000L,
                    _ => 0L
                }
            }).ToArray();
            return new
            {
                name,
                hosted,
                ports,
                portTraffic,
                bytes = portTraffic.Sum(t => t.bytes),
                connections = hosted ? ports.Length : 0,
                expiresAt = hosted ? null : "2027-03-15T14:30:00Z"
            };
        }

        [HttpPost("/")]
        public IActionResult Change(string handler, [Required, RegularExpression("^[a-z0-9][a-z0-9-]{0,31}$")] string name)
        {
            if (ModelState.IsValid && handler == "Create" && tunnels.TryAdd(name, [])) return Redirect("/");
            if (ModelState.IsValid && handler == "Delete" && tunnels.TryGetValue(name, out var ports) &&
                ports.Length == 0 && tunnels.TryRemove(name, out _)) return Redirect("/");
            return Dashboard("Cannot change this demo tunnel.");
        }

        private ContentResult Dashboard(string? error = null) => WebDocument.Portal(HttpContext,
            new("dashboard") { Demo = true, Terminal = true, Preview = true, Error = error });

        [HttpGet("/connect")]
        public IActionResult Connect(int port, string name, string? protocol) => Account(new("connect")
        { Name = name, Port = port, Protocol = protocol, Terminal = true, Preview = true });

        [HttpPost("/connect")]
        public IActionResult Launch(int port, string name, string protocol, string? address, string? username, Guid key, bool native)
        {
            if (protocol == "ssh" && (string.IsNullOrWhiteSpace(username) || !keys.Values.Contains(key)))
                ModelState.AddModelError("", "Enter a demo username and choose an available key.");
            if (protocol != "ssh" && Uri.CheckHostName(address) == UriHostNameType.Unknown)
                ModelState.AddModelError("", "Enter a hostname without a URL or port.");
            if (!ModelState.IsValid) return Connect(port, name, protocol);
            if (native && protocol == "ssh") return WebDocument.Native(new(Guid.NewGuid(), "demo-only"));
            return RedirectToAction(nameof(Viewer), new { port, name, protocol, address });
        }

        [HttpGet("/Viewer")]
        public IActionResult Viewer(int port, string name, string protocol, string? address)
        {
            if (port is < 1 or > 65535 || protocol is not ("ssh" or "http" or "https")) return BadRequest("Invalid demo connection.");
            var target = protocol == "ssh" ? null : $"{protocol}://{address}:{port}/";
            return WebDocument.Viewer($"{name}:{port}", target, Url.Action(nameof(Connect), new { name, port, protocol })!, null);
        }

        [HttpGet("/keys")]
        public IActionResult Keys() => Account(new("keys"));

        private ContentResult Account(PortalPage page)
        {
            var list = keys.OrderBy(k => k.Key).ToArray();
            return WebDocument.Portal(HttpContext, page with
            {
                Demo = true,
                Keys = [.. list.Select(k => new PortalKey(k.Key))],
                Error = Error
            }, list.Select(k => k.Value));
        }

        private string? Error => ModelState.IsValid ? null : "Check the demo values and try again.";

        [HttpPost("/keys")]
        public IActionResult ChangeKey(string handler, Guid id, string? label)
        {
            if (handler == "Add" && label is not null && System.Text.RegularExpressions.Regex.IsMatch(label, "^[a-z0-9][a-z0-9-]{0,31}$") && keys.TryAdd(label, Guid.NewGuid()))
                return RedirectToAction(nameof(Keys));
            if (handler == "Revoke" && keys.FirstOrDefault(k => k.Value == id).Key is { } name && keys.TryRemove(name, out _))
                return RedirectToAction(nameof(Keys));
            ModelState.AddModelError("", "Invalid demo key.");
            return Keys();
        }
    }
}
