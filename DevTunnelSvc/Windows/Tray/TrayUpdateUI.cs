using System.CommandLine;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Updates;
using Microsoft.Win32.SafeHandles;
using ControlPipe = DevTunnelSvc.Service.Control;

namespace DevTunnelSvc.Platform;

internal sealed class TrayUpdateUI(HttpClient http, Func<UpdateInstallation> installation, Func<TrayDialogContent, string?, Task<bool>> prompt)
{
    private const int ErrorDisplayedExitCode = 3;

    internal static Command Command(Func<UpdateInstallation> installation) =>
        Command((pid, selected, worker, trayPid, ct) => FromTrayAsync(installation, pid, selected, worker, trayPid, ct));

    internal static Command Command(Func<int, string?, string?, int?, CancellationToken, Task<int>> run)
    {
        var pid = new Argument<int>("service-pid");
        var selected = new Argument<string?>("selected-version") { Arity = ArgumentArity.ZeroOrOne };
        var command = new Command(TrayMenu.UpdateWorker) { Hidden = true };
        var tag = Commands.WorkerTagOption();
        var tray = new Option<int?>("--tray-pid") { Hidden = true };
        command.Arguments.Add(pid);
        command.Arguments.Add(selected);
        command.Options.Add(tag);
        command.Options.Add(tray);
        command.SetAction((r, ct) => run(r.GetRequiredValue(pid), r.GetValue(selected), r.GetValue(tag), r.GetValue(tray), ct));
        return command;
    }

    internal static async Task<int> FromTrayAsync(Func<UpdateInstallation> installation, int servicePid, string? selectedTag, string? workerTag, int? trayPid, CancellationToken ct)
    {
        using var client = GitHubOAuth.CreateClient();
        return await TrayApplication.RunAsync(() => new TrayUpdateUI(client, installation,
            (content, action) => TrayDialog.PromptAsync(content, action, ct)).RunAsync(servicePid, selectedTag, workerTag, ct, trayPid));
    }

    internal async Task<int> RunAsync(int servicePid, string? selectedTag, string? workerTag, CancellationToken ct, int? trayPid = null)
    {
        try
        {
            var target = new TrayUpdateTarget(servicePid, trayPid);
            return workerTag is null ? await RunFromMenuAsync(target, selectedTag, ct) : await RunFromCopyAsync(servicePid, workerTag, target.NotificationPid, ct);
        }
        catch (Exception ex) { await ReportError(AppLog.Detail(ex)); return workerTag is null ? 1 : ErrorDisplayedExitCode; }
    }

    private Task Inform(string text) => prompt(new(TrayUpdate.Caption, text), null);
    private Task<bool> ReportError(string text) => prompt(new("DevTunnelSvc Update Error", text, Scrollable: true), null);

    private async Task<string?> SelectedTagAsync(string? selected, CancellationToken ct) =>
        selected ?? (await new ReleaseUpdate(http).FindNewerAsync(CliApplication.Version, ct))?.TagName;

    private async Task<int> RunFromMenuAsync(TrayUpdateTarget selected, string? selectedTag, CancellationToken ct)
    {
        using var service = SafeProcessHandle.Open(selected.ServicePid); // Pin this instance through confirmation and installation.
        // A current tray already checked before launching us; the private copy rechecks this exact tag before asking.
        var tag = await SelectedTagAsync(selectedTag, ct);
        if (tag is null || !ReleaseUpdate.IsNewer(CliApplication.Version, tag))
        {
            TrayUpdateToast.Request(selected.NotificationPid);
            return 0;
        }
        var target = installation();
        target.Announce(CliApplication.Version, tag);
        // Only the private copy displays confirmation and final feedback across replacement.
        var result = await UpdateWorker.RunAsync(target.Image, selected.Arguments(),
            tag, target.Log, ErrorDisplayedExitCode, ct);
        return result.ExitCode == 0 ? 0 : 1;
    }

    private async Task<int> RunFromCopyAsync(int servicePid, string expected, int trayPid, CancellationToken ct)
    {
        var target = installation();
        using var claim = target.ClaimForWorker();
        var log = target.Log;
        using var service = SafeProcessHandle.Open(servicePid);
        var updater = new ReleaseUpdate(http);
        var flow = new TrayUpdate(async t =>
        {
            var release = await updater.FindNewerAsync(CliApplication.Version, t);
            if (release is null) TrayUpdateToast.Request(trayPid);
            else UpdateWorker.RequireTag(expected, release.TagName);
            return release;
        }, text => prompt(new(TrayUpdate.Caption, text), "Install"), t =>
        {
            log.Write($"Stopping service PID {servicePid}.");
            return UpdateHandoff.StopAsync(servicePid, (r, token) => ControlPipe.SendAsync(r, target.Pipe, token), t);
        }, async (release, t) =>
        {
            await TrayUpdate.WaitForExitAsync(service.WaitForExitAsync);
            await updater.ApplyAsync(release, claim.Installed, t);
        }, () => target.RestartAsync(claim.Installed.Executable), log.Write);
        var code = await TrayUpdate.WithFeedbackAsync(
            () => log.TraceAsync("Worker", () => UpdateWorker.UntilParentClosesAsync(target.ParentClosed(), t => flow.RunAsync(CliApplication.Version, t), ct)),
            Inform, text => ReportError($"{text}\nApplication log: {log.FilePath}"));
        return code == 0 ? 0 : ErrorDisplayedExitCode;
    }
}
