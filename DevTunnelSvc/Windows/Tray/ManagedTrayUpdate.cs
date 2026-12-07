namespace DevTunnelSvc.Platform;

internal static class ManagedTrayUpdate
{
    internal static Task<int> RunAsync(ManagedClientUpdate update, int pid, string? menuTag, string? tag, int? tray, CancellationToken ct) =>
        TrayApplication.RunAsync(async () =>
        {
            try
            {
                if (tag is null) return await update.LaunchTrayAsync(new(pid, tray), menuTag, ct);
                var result = await update.FromCopyAsync(tag, true, pid,
                    question => TrayDialog.PromptAsync(new(TrayUpdate.Caption, question), "Install", ct), ct);
                if (result.Length != 0) await TrayDialog.PromptAsync(new(TrayUpdate.Caption, result), null, ct);
                return 0;
            }
            catch (Exception ex)
            {
                await TrayDialog.PromptAsync(new("DevTunnelSvc Update Error", AppLog.Detail(ex), true), null, ct);
                return tag is null ? 1 : 3;
            }
        });
}
