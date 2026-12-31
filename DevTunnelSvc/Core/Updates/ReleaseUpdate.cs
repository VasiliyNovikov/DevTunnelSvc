using System.IO.Compression;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace DevTunnelSvc.Updates;

internal sealed record ReleaseInfo(string TagName, ReleaseAsset[] Assets, bool Draft = false, bool Prerelease = false, string? Body = null)
{
    internal string Describe(string message, string current, string? otherVersion = null) =>
        BreakingChanges.Since(this, current, otherVersion) is { } notice ? $"{message}\n\n{notice}" : message;
}

internal sealed record ReleaseAsset(string Name, long Size, string? Digest);
internal sealed record ReleaseTarget(string Executable, Func<IDisposable> AcquireLease, Func<ReleaseInfo, Task> AfterReplacement);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(ReleaseInfo))]
internal sealed partial class ReleaseJson : JsonSerializerContext;

internal sealed class ReleaseUpdate(HttpClient http, UpdateHandoff? force = null)
{
    private const string Repo = "VasiliyNovikov/DevTunnelSvc";
    private const int MaxBytes = 256 * 1024 * 1024;
    private static readonly Uri Latest = new($"https://api.github.com/repos/{Repo}/releases/latest");

    internal static string UpToDate(string current) => $"Already up to date ({current}).";

    public async Task<string> CheckAsync(string current, bool checkOnly, Func<ReleaseInfo, CancellationToken, Task<string>> apply, CancellationToken ct)
    {
        var release = await FindNewerAsync(current, ct);
        if (release is null)
            return UpToDate(current);
        if (checkOnly)
            return release.Describe($"Available: {release.TagName} (installed: {current}).", current);
        return await apply(release, ct);
    }

    internal Task<string> RunAsync(string current, ReleaseTarget target, bool checkOnly, CancellationToken ct,
        string? expectedTag = null) => CheckAsync(current, checkOnly, (release, t) =>
    {
        if (expectedTag is not null) UpdateWorker.RequireTag(expectedTag, release.TagName);
        return InstallReleaseAsync(release, target, t);
    }, ct);

    private async Task<string> InstallReleaseAsync(ReleaseInfo release, ReleaseTarget target, CancellationToken ct)
    {
        if (force is not null)
            return await force.ApplyAsync(release.TagName, async token =>
            {
                using var lease = await UpdateHandoff.WaitForLeaseAsync(target.AcquireLease, Task.Delay);
                token.ThrowIfCancellationRequested();
                await DownloadAndInstallAsync(release, target, token);
            }, ct);
        await ApplyAsync(release, target, ct);
        return $"Installed {release.TagName}. Run 'devtunnelsvc start' to restart the service.";
    }

    internal async Task<ReleaseInfo?> FindNewerAsync(string current, CancellationToken ct)
    {
        var release = await LatestAsync(ct);
        return IsNewer(current, release.TagName) ? release : null;
    }

    internal Task<ReleaseInfo> LatestAsync(CancellationToken ct) => FetchAsync(Latest, ct);

    internal async Task<ReleaseInfo> TaggedAsync(string tag, CancellationToken ct)
    {
        _ = IsNewer("0.0.0", tag);
        var release = await FetchAsync(new Uri(Latest, "tags/" + tag), ct);
        UpdateWorker.RequireTag(tag, release.TagName);
        return release;
    }

    private async Task<ReleaseInfo> FetchAsync(Uri uri, CancellationToken ct)
    {
        var release = await http.GetFromJsonAsync(uri, ReleaseJson.Default.ReleaseInfo, ct) ?? throw new InvalidDataException("GitHub returned no release.");
        return release is { Draft: false, Prerelease: false } ? release : throw new InvalidDataException("GitHub did not return a stable release.");
    }

    internal async Task ApplyAsync(ReleaseInfo release, ReleaseTarget target, CancellationToken ct)
    {
        using var lease = target.AcquireLease();
        await DownloadAndInstallAsync(release, target, ct);
    }

    private async Task DownloadAndInstallAsync(ReleaseInfo release, ReleaseTarget target, CancellationToken ct)
    {
        await DownloadImageAsync(release, target.Executable, createNew: false, ct);
        // After replacement, even a cancelled caller owes the new binary its startup refresh.
        await target.AfterReplacement(release);
    }

    internal async Task DownloadImageAsync(ReleaseInfo release, string executable, bool createNew, CancellationToken ct)
    {
        var name = AssetName(OperatingSystem.IsWindows(), RuntimeInformation.ProcessArchitecture);
        var asset = release.Assets.SingleOrDefault(a => a.Name == name)
            ?? throw new InvalidDataException($"Release {release.TagName} has no {name} asset.");
        using var response = await http.GetAsync(new Uri($"https://github.com/{Repo}/releases/download/{release.TagName}/{name}"),
            HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        await InstallAsync(executable, asset, stream, createNew, ct);
    }

    internal static string AssetName(bool windows, Architecture architecture)
    {
        var arch = architecture switch { Architecture.Arm64 => "arm64", Architecture.X64 => "x64", _ => throw new PlatformNotSupportedException() };
        return windows ? $"devtunnelsvc-win-{arch}.zip" : $"devtunnelsvc-linux-{arch}";
    }

    internal static Version? StableVersion(string? tag) =>
        tag is not null && tag.StartsWith('v') && Version.TryParse(tag[1..], out var version) &&
        version.Build >= 0 && version.Revision < 0 && version.ToString() == tag[1..] ? version : null;

    internal static bool IsNewer(string current, string? tag) => IsNewer(current, StableVersion(tag) ??
        throw new InvalidDataException("GitHub did not return a stable vMAJOR.MINOR.PATCH release."));

    internal static bool IsNewer(string current, Version latest)
    {
        var parts = current.Split('-', 2);
        var installed = Version.Parse(parts[0]);
        return latest > installed || (latest == installed && parts.Length > 1);
    }

    private static async Task InstallAsync(string executable, ReleaseAsset asset, Stream input, bool createNew, CancellationToken ct)
    {
        var download = $"{executable}.{Guid.NewGuid():N}.download";
        var extracted = download + ".exe";
        try
        {
            using (var file = new FileStream(download, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                await CopySizedAsync(input, file, asset.Size, ct);
                file.Position = 0;
                var digest = $"sha256:{Convert.ToHexString(await SHA256.HashDataAsync(file, ct))}";
                if (!string.Equals(asset.Digest, digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Release asset SHA-256 digest is missing or incorrect.");
                if (OperatingSystem.IsWindows())
                {
                    file.Position = 0;
                    using var target = new FileStream(extracted, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await UnpackAsync(file, target, ct);
                }
            }
            ct.ThrowIfCancellationRequested();
            var image = OperatingSystem.IsWindows() ? extracted : download;
            if (createNew) File.Move(image, executable);
            else Replace(executable, image);
        }
        finally { File.Delete(extracted); File.Delete(download); }
    }

    internal static async Task UnpackAsync(Stream payload, Stream destination, CancellationToken ct)
    {
        using var archive = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries is not [var exe] || exe.FullName != "devtunnelsvc.exe")
            throw new InvalidDataException("Expected a single devtunnelsvc.exe in the release ZIP.");
        using var entry = exe.Open();
        await CopySizedAsync(entry, destination, exe.Length, ct);
    }

    internal static async Task CopySizedAsync(Stream stream, Stream destination, long length, CancellationToken ct)
    {
        if (length is < 1 or > MaxBytes)
            throw new InvalidDataException("Invalid release asset size.");
        var buffer = new byte[81920];
        for (long left = length; left > 0;)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, buffer.Length)), ct);
            if (read == 0) throw new EndOfStreamException("Truncated release asset.");
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            left -= read;
        }
        if (await stream.ReadAsync(buffer.AsMemory(0, 1), ct) != 0)
            throw new InvalidDataException("Release asset exceeds its declared size.");
    }

    private static void Replace(string path, string staged)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(staged, File.GetUnixFileMode(path) & (UnixFileMode)0x1ff);
            File.Move(staged, path, overwrite: true);
            return;
        }
        ReplaceWindowsImage(path, staged);
    }

    internal static void ReplaceWindowsImage(string path, string staged)
    {
        var old = path + ".previous";
        File.Move(path, old, overwrite: true);
        try { File.Move(staged, path); }
        catch { File.Move(old, path); throw; }
    }
}
