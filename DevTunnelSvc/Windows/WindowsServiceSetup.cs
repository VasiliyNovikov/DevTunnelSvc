using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;

namespace DevTunnelSvc.Platform;

internal static class WindowsServiceSetup
{
    internal static async Task RunAsync(SecurityIdentifier owner, string client, bool enable, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Elevate(Registration(owner, client, enable));
        await process.WaitForExitAsync(CancellationToken.None);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Windows Service configuration failed (PowerShell exit code {process.ExitCode}). Run 'devtunnelsvc service status'.");
    }

    private static Process Elevate(ProcessStartInfo info)
    {
        try { return Process.Start(info) ?? throw new InvalidOperationException("Could not start the Windows Service configuration process."); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("Administrator approval was cancelled. The current mode was not changed.", ex);
        }
    }

    internal static ProcessStartInfo Registration(SecurityIdentifier owner, string client, bool enable)
    {
        // Do not elevate the per-user image or stage a script in a user-writable directory.
        using var resource = typeof(WindowsServiceSetup).Assembly.GetManifestResourceStream("ServiceRegistration.ps1")
            ?? throw new InvalidOperationException("Missing the embedded Windows Service registration helper.");
        using var script = new StreamReader(resource);
        var remove = enable ? "" : " -Remove";
        var command = $"& {{\n{script.ReadToEnd()}\n}} -OwnerSid '{owner.Value}' " +
            $"-UserExecutable ([Uri]::UnescapeDataString('{Uri.EscapeDataString(client)}')){remove}";
        var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        return new(shell, (string[])["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", command])
        {
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = true,
            Verb = "runas"
        };
    }
}
