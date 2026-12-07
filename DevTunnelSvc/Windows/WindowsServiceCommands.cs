using System.CommandLine;
using System.Diagnostics;

namespace DevTunnelSvc.Platform;

internal static class WindowsServiceCommands
{
    internal static Command[] Create(Func<CancellationToken, Task> run, Func<CancellationToken, Task> launchDesktop,
        Func<CancellationToken, Task> showDesktop, Func<CancellationToken, Task> scheduledUpdate)
    {
        var sid = new Argument<string>("user-sid");
        var boot = new Command("__scm") { Hidden = true, Arguments = { sid } };
        boot.SetAction(r => WindowsBootService.Dispatch(r.GetRequiredValue(sid)));
        var worker = new Command("__tunnel-worker") { Hidden = true };
        worker.SetAction((_, ct) => WindowsBootService.RunWorkerAsync(run, ct));
        var update = new Command("__scheduled-update") { Hidden = true };
        update.SetAction((_, ct) => scheduledUpdate(ct));
        var desktop = new Command("__desktop") { Hidden = true };
        desktop.SetAction((_, ct) => launchDesktop(ct));
        var client = new Command("__desktop-client") { Hidden = true };
        client.SetAction((_, ct) => showDesktop(ct));
        var tray = new Command("tray", "Open the desktop client for an installed Windows Service.");
        tray.SetAction(_ =>
        {
            WindowsDesktopClient.RequireInteractiveSession();
            WindowsServiceRegistration.Require();
            // This stable image is not replaced when the user's tunnel worker self-updates.
            Process.StartAndForget(new ProcessStartInfo(WindowsServiceRegistration.BootExecutable, (string[])["__desktop"]) { StartDetached = true });
        });
        return [boot, worker, update, desktop, client, tray];
    }
}
