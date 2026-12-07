using System.Security.Cryptography;
using System.Text.Json;

internal static class FixtureFiles
{
    internal static string InstalledCli(string home) => OperatingSystem.IsWindows()
        ? Path.Combine(home, "Programs", "DevTunnelSvc", "devtunnelsvc.exe")
        : Path.Combine(home, ".local", "bin", "devtunnelsvc");

    internal static string HashFile(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }

    internal static void WriteUpdateRelease(string directory, string archive, string rid, bool bad)
    {
        var digest = "sha256:" + (bad ? new string('0', 64) : HashFile(archive));
        var asset = new { name = $"devtunnelsvc-{rid}.zip", size = new FileInfo(archive).Length, digest };
        File.WriteAllBytes(Path.Combine(directory, "release.json"), JsonSerializer.SerializeToUtf8Bytes(new { tag_name = "v2.0.0", assets = new[] { asset } }));
    }
}
