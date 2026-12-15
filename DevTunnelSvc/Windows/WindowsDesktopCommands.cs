using System.CommandLine;

namespace DevTunnelSvc.Platform;

internal static class WindowsDesktopCommands
{
    internal static Command[] Create(WindowsPlatform platform, Func<WindowsServiceRegistration?> registration,
        CliApplication app, Func<string?, CancellationToken, Task<string>> catchUp)
    {
        var mode = new WindowsServiceMode(new WindowsModeHost(platform, registration, app.LoginAsync));
        var tray = new Command("tray", "Open the desktop client for a managed Windows Service.");
        tray.SetAction((_, ct) => WindowsDesktopClient.LaunchAsync(WindowsServiceRegistration.Require(), InstanceLease.DefaultDirectory, ct));
        var desktop = new Command("__desktop-client") { Hidden = true };
        desktop.SetAction((_, ct) => WindowsDesktopClient.RunAsync(WindowsServiceRegistration.Require(), InstanceLease.DefaultDirectory, ct));
        var sync = new Command(ManagedClientUpdate.Sync) { Hidden = true };
        var tag = Commands.WorkerTagOption();
        sync.Options.Add(tag);
        sync.SetAction(async (r, ct) => { await catchUp(r.GetValue(tag), ct); });
        var pid = new Argument<int>("old-desktop-pid");
        var reopen = new Command("__reopen-tray") { Hidden = true, Arguments = { pid } };
        reopen.SetAction((r, ct) => WindowsDesktopClient.ReopenAsync(r.GetRequiredValue(pid), WindowsServiceRegistration.Require(), InstanceLease.DefaultDirectory, ct));
        return [PowerShellCompletion.Command(), mode.Command(), tray, desktop, sync, reopen];
    }
}
