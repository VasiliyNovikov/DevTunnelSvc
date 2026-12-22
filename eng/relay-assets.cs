#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

if (args.Any(arg => arg is not ("--terminal" or "--preview")))
{
    Console.Error.WriteLine("Usage: dotnet eng/relay-assets.cs [--terminal] [--preview]");
    return 2;
}

var output = Directory.CreateDirectory(Path.Combine(Repository.Source, "Relay", "wwwroot", "vendor")).FullName;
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
// The dashboard displays CLI commands even when neither viewer is enabled.
const string fonts = "https://raw.githubusercontent.com/JetBrains/JetBrainsMono/cd5227bd1f61dff3bbd6c814ceaf7ffd95e947d9/";
var font = await VerifiedAsync(fonts + "fonts/ttf/JetBrainsMonoNL-Regular.ttf",
    "FB3B2575D7B0657359707993288F12A7360344D39387BB26050E276D61F6BD2A");
var notice = await VerifiedAsync(fonts + "OFL.txt", "30F0C136E3C88E422D0791ACD97238870F9054A9729BC34CF2FF0D4ED8CAC4AD");
File.Copy(notice, Path.Combine(output, "JetBrainsMono-OFL.txt"), overwrite: true);
if (args.Contains("--terminal"))
{
    var ghostty = Directory.CreateDirectory(Path.Combine(output, "ghostty-0.4.0")).FullName;
    await AddFallbackFontsAsync(ghostty);
    var npm = Environment.GetEnvironmentVariable("NPM_CONFIG_REGISTRY") ?? "https://registry.npmjs.org";
    var archive = await VerifiedAsync(npm.TrimEnd('/') + "/ghostty-web/-/ghostty-web-0.4.0.tgz",
        "90BF473B6C7F43AB5E52EE98D8295E04FB1C6B07B928E9795489DF1E8CB8802E");
    Extract(archive, ghostty, "package/dist/ghostty-web.js", "package/dist/ghostty-vt.wasm",
        "package/dist/__vite-browser-external-2447137e.js", "package/LICENSE");
}
var exitCode = BuildWorkspace();
if (exitCode != 0) return exitCode;
Console.WriteLine($"Prepared browser assets in {output}.");
return 0;

async Task AddFallbackFontsAsync(string folder)
{
    const string cjk = "https://raw.githubusercontent.com/notofonts/noto-cjk/f8d157532fbfaeda587e826d4cd5b21a49186f7c/Sans/";
    const string emoji = "https://raw.githubusercontent.com/google/fonts/b979dba422e445492b0eb9951ac52ee0b4d648c3/ofl/notoemoji/";
    async Task Add(string url, string hash, string file) =>
        File.Copy(await VerifiedAsync(url, hash), Path.Combine(folder, file), overwrite: true);
    await Add(cjk + "OTF/SimplifiedChinese/NotoSansCJKsc-Regular.otf",
        "2C76254F6FC379FDDFCE0A7E84FB5385BB135D3E399294F6EEB6680D0365B74B", "cjk-f8d1575.otf");
    await Add(cjk + "LICENSE", "6A73F9541C2DE74158C0E7CF6B0A58EF774F5A780BF191F2D7EC9CC53EFE2BF2", "cjk-f8d1575.txt");
    await Add(emoji + "NotoEmoji%5Bwght%5D.ttf",
        "DE6C18832938AFC99CAF132B39D6A30A19BAC7F2E812E28DB2535B4608D27551", "emoji-b979dba.ttf");
    await Add(emoji + "OFL.txt", "500BB1CCF43DF7BBB522112F9133A52B16E1C35E809632F5D8609B179152DE5B", "emoji-b979dba.txt");
}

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

int BuildWorkspace()
{
    var staging = Directory.CreateDirectory(Path.Combine(cache, $"workspace-{Guid.NewGuid():N}"));
    try
    {
        var publish = Process.Run(new ProcessStartInfo("dotnet",
            ["publish", Repository.Project("BrowserSsh"), "-c", "Release", "-p:WasmBuildNative=true",
                $"-p:TerminalFont={font}", "-o", staging.FullName]));
        if (publish.ExitCode != 0) return publish.ExitCode;

        // Replace the whole bundle after publishing so stale framework files cannot ship.
        var assets = Path.Combine(staging.FullName, "wwwroot");
        var destination = Path.Combine(output, "ui");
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
