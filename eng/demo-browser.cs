#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property StaticWebAssetsEnabled=false
#:package Microsoft.Playwright
#:include Repository.cs
#:include BrowserFixture.cs
#:project ../DevTunnelSvc/Relay/DevTunnelSvc.Relay.csproj
using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using DevTunnelSvc.Relay.Pages;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Playwright;

var windows = args is ["--windows", ..];
var options = windows ? args[1..] : args;
if (options is not ([] or ["--capture", _]) || (windows && !OperatingSystem.IsWindows()))
{
    Console.Error.WriteLine("Usage: dotnet eng/demo-browser.cs [--windows] [--capture DIRECTORY]");
    return 2;
}

// Reuse the relay's compiled views, but serve its physical web root without a second SDK asset manifest.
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

var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { WebRootPath = root, ContentRootPath = Repository.Root });
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddControllersWithViews();
await using var app = BrowserFixture.Loopback(builder);
var output = options is ["--capture", var path] ? Path.GetFullPath(path, Repository.Root) : null;
var marker = Guid.NewGuid().ToString("N");
var reused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
app.Use(async (context, next) =>
{
    if (context.Request.Host.Host != "127.0.0.1")
    {
        context.Response.StatusCode = 400;
        return;
    }
    var headers = context.Response.Headers;
    var request = context.Request;
    // The desktop capture closes the first viewer before opening the second.
    if (output is not null && request.Path == "/connect" && HttpMethods.IsGet(request.Method) && request.Query["desktop"] == "1")
    {
        const string name = "demo-viewer";
        if (request.Cookies[name] == marker) reused.TrySetResult();
        else context.Response.Cookies.Append(name, marker, new CookieOptions { HttpOnly = true, MaxAge = TimeSpan.FromMinutes(5) });
    }
    var forms = request.Path == "/connect" || request.Path == "/keys" ? "'self'" : "'none'";
    headers["Cross-Origin-Opener-Policy"] = "same-origin";
    headers["Cross-Origin-Embedder-Policy"] = "require-corp";
    headers.ContentSecurityPolicy = "default-src 'none'; script-src 'wasm-unsafe-eval' 'self' blob:; connect-src 'self' blob: data:; " +
        $"img-src 'self' data:; style-src 'self' 'unsafe-inline'; worker-src blob:; frame-ancestors 'none'; base-uri 'none'; form-action {forms}";
    await next();
});
app.UseStaticFiles();
app.MapGet("/vendor/gecko-0.0.1/gecko.wasm.zst", () => Results.File(gecko, "application/octet-stream"));
app.MapControllers();
app.MapGet("/demo.js", () => Results.File(Path.Combine(Repository.Root, "eng", "demo-browser.js"), "text/javascript"));
await app.StartAsync();
var origin = app.Urls.Single();
Console.WriteLine($"DevTunnelSvc Demo: {origin}/ (loopback, synthetic data and simulated shell only)");
if (output is not null) await CaptureAsync(origin, output);
if (windows)
{
    var demo = Path.Combine(Repository.Root, "eng", "demo.cs");
    string[] capture = output is null ? [] : ["--capture", Path.Combine(output, "windows.png")];
    var result = await Process.RunAsync("dotnet", [demo, "--viewers", origin, .. capture]);
    if (result.ExitCode != 0) return result.ExitCode;
    if (output is not null && !reused.Task.IsCompletedSuccessfully)
        throw new InvalidOperationException("Reopening a Windows viewer discarded the dashboard login.");
}
else if (output is null) await app.WaitForShutdownAsync();
await app.StopAsync();
return 0;

static async Task CaptureAsync(string origin, string path)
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
        await page.GotoAsync(origin + url);
        if (view == "terminal")
        {
            await Assertions.Expect(page.Locator("#Protocol")).ToHaveValueAsync("ssh");
            await page.Locator("#Username").FillAsync("demo");
            await page.ScreenshotAsync(new() { Path = Path.Combine(directory.FullName, "connect-ssh.png") });
            await page.Locator("#connection button").ClickAsync();
        }
        await page.Locator("body[data-ready]").WaitForAsync(new() { Timeout = 60000 });
        var output = Path.Combine(directory.FullName, view + ".png");
        await page.ScreenshotAsync(new() { Path = output });
        if (compact && !await page.Locator("#app canvas").EvaluateAsync<bool>("c => c.width === c.clientWidth * devicePixelRatio"))
            throw new InvalidOperationException("The high-DPI catalog canvas is being stretched.");
        if (view == "browser-dark") await CapturePreviewAsync(page, Path.Combine(directory.FullName, "gecko.png"));
        if (view == "browser") await CheckKeysAsync(page, origin);
        await page.CloseAsync();
        Console.WriteLine($"Captured {output}");
    }
}

static async Task CheckKeysAsync(IPage page, string origin)
{
    await page.GetByRole(AriaRole.Link, new() { Name = "SSH keys" }).ClickAsync();
    await page.Locator("#label").FillAsync("test-key");
    await page.GetByRole(AriaRole.Button, new() { Name = "Add key" }).ClickAsync();
    await Assertions.Expect(page.Locator("article h2")).ToHaveTextAsync(["demo", "test-key"]);
    await page.GotoAsync(origin + "/connect?name=lab-tools&port=2222");
    await Assertions.Expect(page.Locator("#Protocol")).ToHaveValueAsync("ssh");
    await Assertions.Expect(page.Locator("#Key option")).ToHaveTextAsync(["demo", "test-key"]);
    await page.GetByRole(AriaRole.Link, new() { Name = "Manage SSH keys" }).ClickAsync();
    await page.Locator("article").Filter(new() { HasText = "test-key" }).GetByRole(AriaRole.Button).ClickAsync();
    await Assertions.Expect(page.Locator("article h2")).ToHaveTextAsync(["demo"]);
    await page.GotoAsync(origin + "/connect?name=demo-api&port=8443");
    await Assertions.Expect(page.Locator("#Protocol")).ToHaveValueAsync("https");
    await page.Locator("#Protocol").SelectOptionAsync("ssh");
    await Assertions.Expect(page.Locator("#Username")).ToBeVisibleAsync();
    await Assertions.Expect(page.Locator("#Address")).ToBeHiddenAsync();
}

static async Task CapturePreviewAsync(IPage catalog, string output)
{
    // Click the 8080 chip in the actual XAML catalog, not a direct viewer URL.
    var preview = await catalog.Context.RunAndWaitForPageAsync(() =>
        catalog.Locator("#app").ClickAsync(new() { Position = new() { X = 255, Y = 121 } }), new() { Timeout = 10000 });
    try
    {
        await Assertions.Expect(preview.Locator("#Protocol")).ToHaveValueAsync("http");
        await Assertions.Expect(preview.Locator("#Address")).ToHaveValueAsync("localhost");
        await preview.Locator("#connection button").ClickAsync();
        await preview.Locator("body[data-ready]").WaitForAsync(new() { Timeout = 60000 });
        if (!await preview.EvaluateAsync<bool>("window.opener === null") || !await catalog.Locator("#app canvas").IsVisibleAsync())
            throw new InvalidOperationException("The preview must open independently of the catalog.");
        var navigation = preview.GetByRole(AriaRole.Group, new() { Name = "Navigation" });
        await Assertions.Expect(navigation.GetByRole(AriaRole.Button, new() { Name = "Refresh" }).Locator("svg")).ToBeVisibleAsync();
        await Assertions.Expect(preview.GetByRole(AriaRole.Textbox, new() { Name = "Current address" })).ToBeVisibleAsync();
        await Assertions.Expect(preview.GetByRole(AriaRole.Button, new() { Name = "Full screen" })).ToBeVisibleAsync();
        await preview.ScreenshotAsync(new() { Path = output });
        await preview.GetByRole(AriaRole.Button, new() { Name = "Zoom in" }).ClickAsync();
        await preview.GetByRole(AriaRole.Button, new() { Name = "Reset zoom (currently 110%)" }).ClickAsync();
        Console.WriteLine($"Captured {output}");
    }
    finally { await preview.CloseAsync(); }
}

namespace DevTunnelSvc.Demo
{
    [AutoValidateAntiforgeryToken]
    public sealed class DemoController : Controller
    {
        private static readonly ConcurrentDictionary<string, Guid> keys = new([new("demo", Guid.NewGuid())]);

        [HttpGet("/")]
        public IActionResult Catalog() => View("/DemoBrowser.cshtml");

        [HttpGet("/connect")]
        public IActionResult Connect(int port, string name, string? protocol)
        {
            var form = new ConnectModel { Name = name, Port = port, Protocol = protocol };
            form.SetChoices(preview: true, terminal: true, keys: [.. keys.OrderBy(k => k.Key).Select(k => (k.Value, k.Key))]);
            return View("/DemoConnect.cshtml", form);
        }

        [HttpPost("/connect")]
        public IActionResult Launch(int port, string name, string protocol, string? address, string? username, Guid key)
        {
            if (protocol == "ssh" && (string.IsNullOrWhiteSpace(username) || !keys.Values.Contains(key)))
                ModelState.AddModelError("", "Enter a demo username and choose an available key.");
            if (protocol != "ssh" && Uri.CheckHostName(address) == UriHostNameType.Unknown)
                ModelState.AddModelError("", "Enter a hostname without a URL or port.");
            if (!ModelState.IsValid) return Connect(port, name, protocol);
            return RedirectToAction(nameof(Viewer), new { port, name, protocol, address });
        }

        [HttpGet("/Viewer")]
        public IActionResult Viewer(int port, string name, string protocol, string? address)
        {
            if (port is < 1 or > 65535 || protocol is not ("ssh" or "http" or "https")) return BadRequest("Invalid demo connection.");
            var target = protocol == "ssh" ? null : $"{protocol}://{address}:{port}/";
            return View("/DemoBrowser.cshtml", (Name: name, Port: port, Address: target, Protocol: protocol));
        }

        [HttpGet("/keys")]
        public IActionResult Keys() => View("/DemoKeys.cshtml", keys.Keys.Order().ToArray());

        [HttpPost("/keys")]
        public IActionResult AddKey([Required, RegularExpression("^[a-z0-9][a-z0-9-]{0,31}$")] string label)
        {
            if (ModelState.IsValid && !keys.TryAdd(label, Guid.NewGuid())) ModelState.AddModelError("", "This key name is already in use.");
            return ModelState.IsValid ? RedirectToAction(nameof(Keys)) : Keys();
        }

        [HttpPost("/keys/revoke")]
        public IActionResult RemoveKey(string label) =>
            ModelState.IsValid && keys.TryRemove(label, out _) ? RedirectToAction(nameof(Keys)) : NotFound("No such demo key.");
    }
}
