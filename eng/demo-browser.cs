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
using System.Security.Cryptography;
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
        var forms = request.Path.StartsWithSegments("/connect") || request.Path == "/keys" || request.Path == "/" ? "'self'" : "'none'";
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
                await ClickAsync(Portal(page), page.ViewportSize!.Width / 2, 432);
                await Assertions.Expect(Portal(page).Locator("input:focus,textarea:focus")).ToHaveCountAsync(1);
                await PaintAsync(Portal(page));
                await page.ScreenshotAsync(new() { Path = Path.Combine(directory.FullName, "browser-validation.png") });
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
            if (view == "browser-dark")
            {
                await CapturePreviewAsync(page, Path.Combine(directory.FullName, "gecko.png"));
                await CaptureCommandsAsync(page, Path.Combine(directory.FullName, "browser-commands.png"));
            }
            if (view == "browser") await CheckKeysAsync(page, origin, directory.FullName);
            await page.CloseAsync();
            Console.WriteLine($"Captured {output}");
        }
    }

    private static async Task CaptureCommandsAsync(IPage page, string path)
    {
        await ExpandCommandsAsync(page);
        await page.ScreenshotAsync(new() { Path = path });
    }

    static async Task CheckKeysAsync(IPage page, string origin, string output)
    {
        async Task CaptureKeysAsync(string file)
        {
            await WaitForPortalAsync(page, "keys");
            await page.ScreenshotAsync(new() { Path = Path.Combine(output, file) });
        }

        await ClickAsync(Portal(page), page.ViewportSize!.Width - 145, 24);
        await CaptureKeysAsync("keys.png");
        var publicKey = await page.EvaluateAsync<string?>("JSON.parse(document.body.dataset.screen).keys[0].publicKey");
        if (string.IsNullOrEmpty(publicKey) || !publicKey.StartsWith("ssh-rsa ", StringComparison.Ordinal))
            throw new InvalidOperationException("The demo key is missing its public key.");
        await CopyPublicKeyAsync(page, publicKey);
        await page.Mouse.MoveAsync(86, 358);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(155, 358);
        await page.Mouse.UpAsync();
        var selected = await CopySelectionAsync(page);
        if (selected.Length == 0 || !publicKey.StartsWith(selected, StringComparison.Ordinal))
            throw new InvalidOperationException("The selected public key text could not be copied manually.");
        // Sort the new key first so its revoke button doesn't move with the wrapping of another key.
        await TypeKeyNameAsync(page, "build");
        await ClickAsync(Portal(page), 610, 230);
        await WaitForKeyAsync(page, true);
        await page.GotoAsync(origin + "/connect?name=lab-tools&port=2222");
        await WaitForPortalAsync(page, "connect");
        await WaitForKeyAsync(page, true);
        await page.ScreenshotAsync(new() { Path = Path.Combine(output, "connect.png") });
        await ClickAsync(Portal(page), 400, 384);
        await CaptureKeysAsync("keys-added.png");
        await ClickAsync(Portal(page), 970, 326);
        await WaitForKeyAsync(page, false);
        await page.GotoAsync(origin + "/connect?name=demo-api&port=8443");
        await WaitForPortalAsync(page, "connect");
        await page.ScreenshotAsync(new() { Path = Path.Combine(output, "connect-https.png") });
        await page.GotoAsync(origin + "/connect?name=lab-tools&port=3000");
        await WaitForPortalAsync(page, "connect");
        await ChooseSshAsync(page, Path.Combine(output, "protocols.png"));
        await LoginAsync(page, "demo");
        await page.Keyboard.PressAsync("Enter");
        await page.WaitForURLAsync("**/Viewer?*");
        await Assertions.Expect(page.Locator("body")).ToHaveAttributeAsync("data-address", "");
        await Assertions.Expect(page.Locator("body")).ToHaveAttributeAsync("data-label", "lab-tools:3000");
    }

    static Task<IJSHandle> WaitForKeyAsync(IPage page, bool added) => page.WaitForFunctionAsync("""
    added => document.body?.dataset.ready && JSON.parse(document.body.dataset.screen).keys.map(k => k.label).join() ===
        (added ? 'build,demo' : 'demo')
    """, added, new() { Timeout = 10000 });

    static async Task CapturePreviewAsync(IPage catalog, string output)
    {
        var preview = await OpenPortAsync(catalog, 222);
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
        private const string DemoUser = "demo-user";
        private string SignedOutCookie => $"demo-signed-out-{Request.Host.Port}";
        private bool SignedOut => Request.Cookies.ContainsKey(SignedOutCookie);
        private static readonly DemoKeys keys = new();
        private static readonly ConcurrentDictionary<string, int[]> tunnels = new([
            new("atlas-web", [8080]), new("demo-api", [443, 8443]), new("lab-tools", [22, 2222, 3000]), new("sandbox", [])
        ]);

        [HttpGet("/")]
        public IActionResult Catalog(string? handler)
        {
            if (SignedOut) return handler == "Catalog" ? Unauthorized() : WebDocument.Portal(HttpContext, new("welcome") { Demo = true });
            if (handler == "Catalog") return new JsonResult(tunnels.OrderBy(t => t.Key).Select(t => Row(t.Key, t.Value)));
            return Dashboard();
        }

        [HttpGet("/login")]
        public IActionResult Login()
        {
            Response.Cookies.Delete(SignedOutCookie);
            return Redirect("/");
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
        public IActionResult Change(string handler, [RegularExpression("^[a-z0-9][a-z0-9-]{0,31}$")] string? name)
        {
            if (handler == "Logout")
            {
                Response.Cookies.Append(SignedOutCookie, "1", new CookieOptions { HttpOnly = true });
                return Redirect("/");
            }
            if (SignedOut) return Unauthorized();
            if (ModelState.IsValid && !string.IsNullOrEmpty(name) && handler == "Create" && tunnels.TryAdd(name, [])) return Redirect("/");
            if (ModelState.IsValid && name is not null && handler == "Delete" && tunnels.TryGetValue(name, out var ports) &&
                ports.Length == 0 && tunnels.TryRemove(name, out _)) return Redirect("/");
            return Dashboard("Cannot change this demo tunnel.");
        }

        private ContentResult Dashboard(string? error = null) => WebDocument.Portal(HttpContext,
            new("dashboard")
            {
                Demo = true,
                User = DemoUser,
                Terminal = true,
                Preview = true,
                Command = "devtunnelsvc server add azure https://relay.example.invalid",
                Error = error
            });

        [HttpGet("/connect")]
        public IActionResult Connect(int port, string name, string? protocol)
        {
            if (SignedOut && Request.Query["desktop"] == "1")
            {
                Response.Cookies.Delete(SignedOutCookie);
                return RedirectToAction(nameof(Connect), new { port, name, protocol });
            }
            return Account(new("connect") { Name = name, Port = port, Protocol = protocol, Terminal = true, Preview = true });
        }

        [HttpPost("/connect")]
        public IActionResult Launch(int port, string name, string protocol, string? address, string? username, Guid key, bool native)
        {
            if (SignedOut) return Unauthorized();
            if (protocol == "ssh" && (string.IsNullOrWhiteSpace(username) || !keys.Contains(key)))
                ModelState.AddModelError("", "Enter a demo username and choose an available key.");
            if (protocol != "ssh" && Uri.CheckHostName(address) == UriHostNameType.Unknown)
                ModelState.AddModelError("", "Enter a hostname without a URL or port.");
            if (!ModelState.IsValid) return Connect(port, name, protocol);
            if (native) return WebDocument.Native(new(Guid.NewGuid(), "demo-only"));
            return new JsonResult(new { launch = Url.Action(nameof(Viewer), new { port, name, protocol, address }) });
        }

        [HttpPost("/connect/launch")]
        public IActionResult Open(string code) => LocalRedirect(code);

        [HttpGet("/Viewer")]
        public IActionResult Viewer(int port, string name, string protocol, string? address)
        {
            if (port is < 1 or > 65535 || protocol is not ("ssh" or "http" or "https")) return BadRequest("Invalid demo connection.");
            var target = protocol == "ssh" ? null : $"{protocol}://{address}:{port}/";
            return WebDocument.Viewer($"{name}:{port}", target, Url.Action(nameof(Connect), new { name, port, protocol })!, null);
        }

        [HttpGet("/keys")]
        public IActionResult Keys() => Account(new("keys"));

        private IActionResult Account(PortalPage page)
        {
            if (SignedOut) return Redirect("/");
            var document = keys.Read(page with { Demo = true, User = DemoUser, Error = Error });
            return WebDocument.Portal(HttpContext, document.Screen, document.KeyIds);
        }

        private string? Error => ModelState.IsValid ? null : "Check the demo values and try again.";

        [HttpPost("/keys")]
        public IActionResult ChangeKey(string handler, Guid id, string? label, string? import, string? name, int port)
        {
            if (SignedOut) return Unauthorized();
            var changed = handler switch
            {
                "Add" => keys.Add(label, import),
                "Revoke" => keys.Revoke(id),
                "Forget" => keys.Forget(name, port),
                _ => false
            };
            if (changed) return RedirectToAction(nameof(Keys));
            ModelState.AddModelError("", "Invalid demo key or host.");
            return Account(new("keys") { KeyLabel = label, SelectedImport = import });
        }
    }

    internal sealed class DemoKeys
    {
        private readonly Lock gate = new();
        private readonly Dictionary<Guid, PortalKey> keys = new() { [Guid.NewGuid()] = new("demo", $"{SampleKey()} demo") };
        private readonly Dictionary<string, string> imports = new() { ["lab-key"] = SampleKey() };
        private readonly List<PortalHost> hosts = [Host(22), Host(2222)];

        // Match the size of a public key for wrapping and copying, but never produce a usable credential.
        private static string SampleKey() => $"ssh-rsa DEMO-ONLY-{Convert.ToBase64String(RandomNumberGenerator.GetBytes(396))}";
        private static PortalHost Host(int port) => new("lab-tools", port,
            "SHA256:" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('='));

        internal PortalDocument Read(PortalPage page)
        {
            lock (gate)
            {
                var manage = page.Page == "keys";
                var list = keys.OrderBy(pair => pair.Value.Label, StringComparer.Ordinal).ToArray();
                return new(page with
                {
                    Keys = [.. list.Select(pair => manage ? pair.Value : new PortalKey(pair.Value.Label))],
                    Imports = manage ? [.. imports.Keys] : [],
                    Hosts = manage ? [.. hosts] : []
                }, [.. list.Select(pair => pair.Key)]);
            }
        }

        internal bool Contains(Guid id)
        {
            lock (gate) return keys.ContainsKey(id);
        }

        internal bool Add(string? label, string? import)
        {
            lock (gate)
            {
                if (label is null || PortalFields.NameError(label) is not null || keys.Count >= 16 ||
                    keys.Values.Any(key => key.Label == label)) return false;
                string? material;
                if (string.IsNullOrEmpty(import)) material = SampleKey();
                else if (!imports.Remove(import, out material)) return false;
                keys.Add(Guid.NewGuid(), new(label, $"{material} {label}"));
                return true;
            }
        }

        internal bool Revoke(Guid id)
        {
            lock (gate) return keys.Remove(id);
        }

        internal bool Forget(string? name, int port)
        {
            lock (gate) return hosts.RemoveAll(host => host.Name == name && host.Port == port) != 0;
        }
    }
}
