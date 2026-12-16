#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

var goTerminal = args.Contains("--terminal");
var dotnetTerminal = args.Contains("--terminal-dotnet");
if (args.Length == 0 || (goTerminal && dotnetTerminal) || args.Any(arg => arg is not ("--terminal" or "--terminal-dotnet" or "--preview")))
{
    Console.Error.WriteLine("Usage: dotnet eng/relay-assets.cs [--terminal | --terminal-dotnet] [--preview]");
    return 2;
}

var root = Path.Combine(Repository.Source, "Relay");
var output = Path.Combine(root, "wwwroot", "vendor");
var cache = Directory.CreateDirectory(Path.Combine(Repository.Root, "artifacts", "relay-assets")).FullName;
using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5), MaxResponseContentBufferSize = 48 * 1024 * 1024 };
http.DefaultRequestHeaders.UserAgent.ParseAdd("DevTunnelSvc-AssetBuild");
if (args.Contains("--preview"))
{
    var gecko = Directory.CreateDirectory(Path.Combine(output, "gecko-0.0.1")).FullName;
    var archive = await VerifiedAsync("https://github.com/HeyPuter/firefox-wasm/releases/download/v0.0.1/gecko.js-v0.0.1.tar.gz",
        "BAC28056A00EF6E5FB4345117E73D3629E75ACA00DAC71389FABBCE39C018A73");
    Extract(archive, gecko, "gecko.js/dist/gecko.js", "gecko.js/dist/gecko.wasm.zst");
    var license = await VerifiedAsync("https://raw.githubusercontent.com/HeyPuter/firefox-wasm/ac40f56c85060bd49dfc36ca60490f97dd270c50/LICENSE",
        "3F3D9E0024B1921B067D6F7F88DEB4A60CBE7A78E76C64E3F1D7FC3B779B9D04");
    File.Copy(license, Path.Combine(gecko, "LICENSE.txt"), true);
}
if (goTerminal || dotnetTerminal)
{
    var ghostty = Directory.CreateDirectory(Path.Combine(output, "ghostty-0.4.0")).FullName;
    var npm = Environment.GetEnvironmentVariable("NPM_CONFIG_REGISTRY") ?? "https://registry.npmjs.org";
    var archive = await VerifiedAsync(npm.TrimEnd('/') + "/ghostty-web/-/ghostty-web-0.4.0.tgz",
        "90BF473B6C7F43AB5E52EE98D8295E04FB1C6B07B928E9795489DF1E8CB8802E");
    Extract(archive, ghostty, "package/dist/ghostty-web.js", "package/dist/ghostty-vt.wasm",
        "package/dist/__vite-browser-external-2447137e.js", "package/LICENSE");
    var exitCode = await BuildTerminalAsync();
    if (exitCode != 0) return exitCode;
}
Console.WriteLine($"Prepared browser assets in {output}.");
return 0;

async Task<string> VerifiedAsync(string url, string expected)
{
    var path = Path.Combine(cache, expected);
    if (!File.Exists(path)) await File.WriteAllBytesAsync(path, await http.GetByteArrayAsync(new Uri(url)));
    using var file = File.OpenRead(path);
    if (Convert.ToHexString(await SHA256.HashDataAsync(file)) != expected)
        throw new InvalidDataException($"Asset SHA-256 verification failed; remove {path} and retry.");
    return path;
}

static void Extract(string path, string directory, params string[] required)
{
    using var file = File.OpenRead(path);
    using var gzip = new GZipStream(file, CompressionMode.Decompress);
    using var tar = new TarReader(gzip);
    var names = required.ToHashSet(StringComparer.Ordinal);
    while (tar.GetNextEntry() is { } entry)
    {
        if (!names.Remove(entry.Name)) continue;
        var name = Path.GetFileName(entry.Name);
        entry.ExtractToFile(Path.Combine(directory, name == "LICENSE" ? "LICENSE.txt" : name), overwrite: true);
    }
    if (names.Count > 0) throw new InvalidDataException($"Missing browser assets: {string.Join(", ", names)}");
}

async Task<int> BuildTerminalAsync()
{
    var staging = Directory.CreateDirectory(Path.Combine(cache, $"terminal-{Guid.NewGuid():N}"));
    try
    {
        var assets = staging.CreateSubdirectory("wwwroot").FullName;
        if (dotnetTerminal)
        {
            var publish = Process.Run(new ProcessStartInfo("dotnet",
                ["publish", Repository.Project("BrowserSsh"), "-c", "Release", "-o", staging.FullName]));
            if (publish.ExitCode != 0) return publish.ExitCode;
        }
        else
        {
            var license = await VerifiedAsync("https://raw.githubusercontent.com/golang/go/go1.26.8/LICENSE",
                "911F8F5782931320F5B8D1160A76365B83AEA6447EE6C04FA6D5591467DB9DAD");
            File.Copy(license, Path.Combine(assets, "go.txt"));
            BuildGoSsh(Path.Combine(root, "BrowserSsh"), assets);
        }

        // Switch bundles only after a successful build. Never mix clients or ship stale framework files.
        var destination = Path.Combine(output, "ssh");
        var previous = Path.Combine(staging.FullName, "previous");
        if (Directory.Exists(destination)) Directory.Move(destination, previous);
        try { Directory.Move(assets, destination); }
        finally
        {
            if (!Directory.Exists(destination) && Directory.Exists(previous)) Directory.Move(previous, destination);
        }
        return 0;
    }
    finally { staging.Delete(recursive: true); }
}

static void BuildGoSsh(string source, string destination)
{
    string Go(params string[] arguments)
    {
        var info = new ProcessStartInfo("go", arguments) { WorkingDirectory = source, RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment["GOOS"] = "js";
        info.Environment["GOARCH"] = "wasm";
        info.Environment["GOWORK"] = "off";
        var result = Process.RunAndCaptureText(info);
        if (result.ExitStatus.ExitCode != 0) throw new InvalidOperationException(result.StandardError);
        return result.StandardOutput.Trim();
    }

    Go("mod", "download");
    Go("mod", "verify");
    Go("build", "-mod=readonly", "-buildvcs=false", "-trimpath", "-ldflags=-s -w", "-o", Path.Combine(destination, "ssh.wasm"), ".");
    var sdk = Go("env", "GOROOT");
    File.Copy(Path.Combine(source, "client.js"), Path.Combine(destination, "client.js"));
    File.Copy(Path.Combine(sdk, "lib", "wasm", "wasm_exec.js"), Path.Combine(destination, "wasm_exec.js"), true);
    foreach (var module in new[] { "github.com/coder/websocket", "golang.org/x/crypto", "golang.org/x/sys" })
    {
        var dir = Go("list", "-m", "-f", "{{.Dir}}", module);
        var name = Path.GetFileName(module);
        var license = File.ReadAllBytes(Path.Combine(dir, name == "websocket" ? "LICENSE.txt" : "LICENSE"));
        File.WriteAllBytes(Path.Combine(destination, name + ".txt"), license);
    }
}
