using System.Diagnostics;

namespace DevTunnelSvc.Platform;

internal sealed record LoginDesktop(Func<Uri, ProcessStartInfo?> Browser, Func<IEnumerable<ProcessStartInfo>> ClipboardWriters)
{
    internal Task<bool> CopyUserCodeAsync(string userCode, CancellationToken ct) =>
        LoginClipboard.TryCopyAsync(userCode, ClipboardWriters(), TimeSpan.FromSeconds(2), ct);

    internal async Task OpenAsync(Uri page, CancellationToken ct)
    {
        var launcher = Browser(page);
        if (launcher is null) return;
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(launcher);
        // Windows can dispatch the URL to an existing browser without returning a process.
        if (process is null) return;
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
            throw new IOException($"The browser launcher exited with code {process.ExitCode}.");
    }
}
