namespace DevTunnelSvc.Platform;

internal static class ManagedTrayUpdate
{
    internal static Task<int> RunAsync(ManagedClientUpdate update, int pid, string? menuTag, string? tag, int? tray, CancellationToken ct) =>
        TrayApplication.RunAsync(async () =>
        {
            try
            {
                if (tag is null) return await update.LaunchTrayAsync(new(pid, tray), menuTag, ct);
                await FromCopyAsync(update, tag, pid, ct);
                return 0;
            }
            catch (Exception ex)
            {
                await TrayDialog.PromptAsync(new("DevTunnelSvc Update Error", AppLog.Detail(ex), Scrollable: true), null, ct);
                return tag is null ? 1 : 3;
            }
        });

    private static async Task FromCopyAsync(ManagedClientUpdate update, string tag, int pid, CancellationToken ct)
    {
        var result = await update.FromCopyAsync(tag, force: true, pid,
            question => TrayDialog.PromptAsync(new(TrayUpdate.Caption, question), "Install", ct), ct);
        if (result.Length != 0) await TrayDialog.PromptAsync(new(TrayUpdate.Caption, result), null, ct);
    }
}
