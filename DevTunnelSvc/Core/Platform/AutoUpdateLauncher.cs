using System.Diagnostics;
using System.Globalization;

namespace DevTunnelSvc.Platform;

internal static class AutoUpdateLauncher
{
    internal static Task LaunchAsync(IHostPlatform platform, string executable, int pid, CancellationToken ct) =>
        LaunchAsync(platform.AutoUpdateProcess(executable, pid.ToString(CultureInfo.InvariantCulture)), ct);

    internal static async Task LaunchAsync(ProcessStartInfo info, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (info.StartDetached) { _ = Process.StartAndForget(info); return; }
        var result = await Process.RunAsync(info, ct);
        if (result.Canceled) ct.ThrowIfCancellationRequested();
        if (result.ExitCode != 0) throw new InvalidOperationException($"Could not start the auto-update user unit (exit {result.ExitCode}).");
    }
}
