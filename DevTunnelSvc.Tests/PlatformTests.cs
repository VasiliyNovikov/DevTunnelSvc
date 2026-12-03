using System.Diagnostics;
using DevTunnelSvc.Platform;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed class PlatformTests
{
    [TestMethod]
    public async Task ClipboardFallsBackAndSendsOnlyTheUserCodeEvenToANoisyWriter()
    {
        var dir = Directory.CreateTempSubdirectory("devtunnel-clipboard-");
        try
        {
            var missing = new ProcessStartInfo(Path.Combine(dir.FullName, "missing"));
            var rejected = ExitWithSeven();
            var capture = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command",
                    "[Console]::Out.Write('o'*262144); [Console]::Error.Write('e'*262144); " +
                    "$f=[IO.File]::Create('input'); try { [Console]::OpenStandardInput().CopyTo($f) } finally { $f.Dispose() }"])
                : new ProcessStartInfo("/bin/sh", ["-c", "head -c 262144 /dev/zero; head -c 262144 /dev/zero >&2; cat > input"]);
            capture.WorkingDirectory = dir.FullName;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Assert.IsTrue(await LoginClipboard.TryCopyAsync("ABCD-1234", [missing, rejected, capture], TimeSpan.FromSeconds(8), limit.Token));
            CollectionAssert.AreEqual("ABCD-1234"u8.ToArray(), await File.ReadAllBytesAsync(Path.Combine(dir.FullName, "input"), limit.Token));
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public async Task StalledClipboardDoesNotHoldUpSignInAndCallerCancellationIsPreserved()
    {
        var slow = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 30"])
            : new ProcessStartInfo("/bin/sleep", ["30"]);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.IsFalse(await LoginClipboard.TryCopyAsync("ABCD-1234", [slow], TimeSpan.FromMilliseconds(150), limit.Token));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAsync<OperationCanceledException>(() => LoginClipboard.TryCopyAsync("ABCD-1234", [slow], TimeSpan.FromSeconds(5), cancel.Token));
    }

    [TestMethod]
    public async Task AutomaticWorkerEscapesTheServiceLifetimeAndReportsLaunchFailure()
    {
        var rejected = ExitWithSeven();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => AutoUpdateLauncher.LaunchAsync(rejected, limit.Token));
        Assert.Contains("exit 7", error.Message);
        await limit.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => AutoUpdateLauncher.LaunchAsync(rejected, limit.Token));
    }

    internal static ProcessStartInfo ExitWithSeven() => OperatingSystem.IsWindows()
        ? new("cmd.exe", ["/d", "/c", "exit", "/b", "7"]) : new("/bin/sh", ["-c", "exit 7"]);

    [TestMethod]
    public void RegistrationCannotAccidentallyTargetTheDotnetHost()
    {
        Assert.Contains("path", Assert.ThrowsExactly<InvalidOperationException>(() => ServiceLifetime.RequireExecutable(null)).Message);
        Assert.Contains("published", Assert.ThrowsExactly<InvalidOperationException>(() => ServiceLifetime.RequireExecutable("dotnet.exe")).Message);
        Assert.AreEqual("devtunnelsvc.exe", ServiceLifetime.RequireExecutable("devtunnelsvc.exe"));
    }
}
