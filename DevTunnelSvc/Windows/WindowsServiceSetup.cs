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
        try { return Process.Start(info) ?? throw new InvalidOperationException("Could not start the administrator approval process."); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("Administrator approval was cancelled. The current mode was not changed.", ex);
        }
    }

    internal static ProcessStartInfo Registration(SecurityIdentifier owner, string client, bool enable)
    {
        var remove = enable ? "" : " -Remove";
        return Bootstrap(owner, $"-UserExecutable ([Uri]::UnescapeDataString('{Uri.EscapeDataString(client)}')){remove}");
    }

    internal static ProcessStartInfo AppBroker(SecurityIdentifier owner) => Bootstrap(owner, "-AppBroker");

    internal static async Task LaunchAppBrokerAsync(string pipeName, CancellationToken ct)
    {
        WindowsDesktopClient.RequireInteractiveSession();
        ct.ThrowIfCancellationRequested();
        using var gate = new EventWaitHandle(false, EventResetMode.ManualReset, pipeName + "-launch",
            new NamedWaitHandleOptions { CurrentSessionOnly = true, CurrentUserOnly = true }, out var created);
        if (!created) throw new InvalidOperationException("An app helper approval is already starting.");
        if (ApprovalPipes.Exists(pipeName)) return;
        using var process = Elevate(AppBroker(WindowsServiceRegistration.CurrentUser()));
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Could not start the verified helper. Approve using your signed-in administrator account and check GitHub Releases access.");
        await WaitForHelperAsync(pipeName, ct);
    }

    private static async Task WaitForHelperAsync(string pipeName, CancellationToken ct)
    {
        for (var i = 0; i < 150; i++)
        {
            if (ApprovalPipes.Exists(pipeName)) return;
            await Task.Delay(100, ct);
        }
        throw new TimeoutException("The verified release did not start an app helper. Check for an update with elevated app support.");
    }

    private static ProcessStartInfo Bootstrap(SecurityIdentifier owner, string options)
    {
        // Do not elevate the per-user image or stage a script in a user-writable directory.
        using var resource = typeof(WindowsServiceSetup).Assembly.GetManifestResourceStream("ServiceRegistration.ps1")
            ?? throw new InvalidOperationException("Missing the embedded Windows Service registration helper.");
        using var script = new StreamReader(resource);
        var command = $"& {{\n{script.ReadToEnd()}\n}} -OwnerSid '{owner.Value}' {options}";
        var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        return new(shell, (string[])["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", command])
        {
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = true,
            Verb = "runas"
        };
    }
}
