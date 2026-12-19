#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:package Microsoft.Playwright
#:include Repository.cs
#:include BrowserFixture.cs
using System.Diagnostics;
using Microsoft.Playwright;

var windows = args is ["--windows", ..];
var options = windows ? args[1..] : args;
if (options is not ([] or ["--capture", _]) || (windows && !OperatingSystem.IsWindows()))
{
    Console.Error.WriteLine("Usage: dotnet eng/demo-browser.cs [--windows] [--capture DIRECTORY]");
    return 2;
}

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
await using var app = BrowserFixture.Loopback(builder);
app.Use(async (context, next) =>
{
    if (context.Request.Host.Host != "127.0.0.1")
    {
        context.Response.StatusCode = 400;
        return;
    }
    var headers = context.Response.Headers;
    headers["Cross-Origin-Opener-Policy"] = "same-origin";
    headers["Cross-Origin-Embedder-Policy"] = "require-corp";
    headers.ContentSecurityPolicy = "default-src 'none'; script-src 'wasm-unsafe-eval' 'self' blob:; connect-src 'self' blob: data:; " +
        "img-src 'self' data:; style-src 'self' 'unsafe-inline'; worker-src blob:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    await next();
});
app.UseStaticFiles();
app.MapGet("/vendor/gecko-0.0.1/gecko.wasm.zst", () => Results.File(gecko, "application/octet-stream"));
IResult Asset(string file, string type) => Results.File(Path.Combine(Repository.Root, "eng", file), type);
app.MapGet("/", () => Asset("demo-browser.html", "text/html"));
app.MapGet("/connect", () => Asset("demo-browser.html", "text/html"));
app.MapGet("/demo.js", () => Asset("demo-browser.js", "text/javascript"));
await app.StartAsync();
var origin = app.Urls.Single();
Console.WriteLine($"DevTunnelSvc Demo: {origin}/ (loopback, synthetic data and simulated shell only)");
var output = options is ["--capture", var path] ? Path.GetFullPath(path, Repository.Root) : null;
if (output is not null) await CaptureAsync(origin, output);
if (windows)
{
    var demo = Path.Combine(Repository.Root, "eng", "demo.cs");
    string[] capture = output is null ? [] : ["--capture", Path.Combine(output, "windows.png")];
    var result = await Process.RunAsync("dotnet", [demo, "--viewers", origin, .. capture]);
    if (result.ExitCode != 0) return result.ExitCode;
}
else if (output is null) await app.WaitForShutdownAsync();
await app.StopAsync();
return 0;

static async Task CaptureAsync(string origin, string path)
{
    using var playwright = await Playwright.CreateAsync();
    await using var browser = await BrowserFixture.LaunchAsync(playwright);
    var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = 1120, Height = 740 } });
    page.PageError += (_, message) => Console.Error.WriteLine(message);
    var directory = Directory.CreateDirectory(path);
    foreach (var (view, url) in new[] { ("browser", "/"), ("terminal", "/connect?port=22"), ("gecko", "/connect?port=8080") })
    {
        await page.GotoAsync(origin + url);
        await page.Locator("body[data-ready]").WaitForAsync(new() { Timeout = 60000 });
        var output = Path.Combine(directory.FullName, view + ".png");
        await page.ScreenshotAsync(new() { Path = output });
        Console.WriteLine($"Captured {output}");
    }
}
