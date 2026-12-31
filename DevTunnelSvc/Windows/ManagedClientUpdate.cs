using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Platform;

// Each identity installs only its own image. In particular, a version advertised by
// the service is never an executable or a download URL that the desktop will trust.
internal sealed class ManagedClientUpdate(ManagedInstance service, HttpClient http, Func<UpdateInstallation> installation)
{
    internal const string Sync = "__sync-client";
    private readonly ReleaseUpdate releases = new(http);

    internal Task<string> CliAsync(UpdateOptions options, CancellationToken ct) =>
        options.WorkerTag is { } tag ? FromCopyAsync(tag, options.Force, null, null, ct) : FromCliAsync(options, ct);

    private async Task<string> FromCliAsync(UpdateOptions options, CancellationToken ct)
    {
        var release = await AvailableAsync(ct);
        if (release is null) return ReleaseUpdate.UpToDate(CliApplication.Version);
        var client = CliApplication.Version;
        var worker = service.Version;
        if (options.CheckOnly) return release.Describe($"Available: {release.TagName} (client: {client}, service: {worker}).", client, worker);
        var target = installation();
        target.Announce(client, release.TagName, BreakingChanges.Since(release, client, worker));
        return await UpdateWorker.RunAsync(target.Image, options.Force ? ["update", "--force"] : ["update"], release.TagName, target.Log, ct);
    }

    private async Task<ReleaseInfo?> AvailableAsync(CancellationToken ct)
    {
        var latest = await releases.LatestAsync(ct);
        return NeedsClient(latest) || NeedsService(latest) ? latest : null;
    }

    private static bool NeedsClient(ReleaseInfo r) => ReleaseUpdate.IsNewer(CliApplication.Version, r.TagName);
    private bool NeedsService(ReleaseInfo r) => ReleaseUpdate.IsNewer(service.Version, r.TagName);

    internal async Task<int> LaunchTrayAsync(TrayUpdateTarget selected, string? menuTag, CancellationToken ct)
    {
        var release = await AvailableAsync(ct);
        if (release is null) { TrayUpdateToast.Request(selected.NotificationPid); return 0; }
        if (menuTag is not null) UpdateWorker.RequireTag(menuTag, release.TagName);
        var target = installation();
        return (await UpdateWorker.RunAsync(target.Image, selected.Arguments(), release.TagName, target.Log, 3, ct)).ExitCode;
    }

    internal async Task<string> FromCopyAsync(string tag, bool force, int? selected, Func<string, Task<bool>>? confirm, CancellationToken ct)
    {
        var target = installation();
        using var claim = target.ClaimForWorker();
        return await UpdateWorker.UntilParentClosesAsync(target.ParentClosed(), async token =>
        {
            var release = await AvailableAsync(token);
            if (release is null) return ReleaseUpdate.UpToDate(CliApplication.Version);
            UpdateWorker.RequireTag(tag, release.TagName);
            if (confirm is not null && !await confirm(UpdateHandoff.Question(service.Version, release, CliApplication.Version))) return "";
            return await ApplySelectedAsync(release, claim, force, selected, token);
        }, ct);
    }

    private async Task<string> ApplySelectedAsync(ReleaseInfo release, WorkerClaim claim, bool force, int? selected, CancellationToken ct)
    {
        var result = NeedsService(release) ? await ManagedMaintenance.RequestAsync(service, release.TagName, force, selected, ct) : "Windows Service is current.";
        if (!NeedsClient(release)) return $"{result}\nClient: {CliApplication.Version}.";
        await releases.ApplyAsync(release, claim.Installed, ct);
        return $"{result}\nUpdated the client to {release.TagName}.";
    }

    internal bool CatchUpNeeded() => service.ClientBehind(CliApplication.Version);

    internal async Task<string> CatchUpAsync(string? expected, CancellationToken ct)
    {
        if (expected is null)
        {
            var tag = "v" + service.Version;
            if (!CatchUpNeeded()) return "Client is current.";
            var target = installation();
            return await UpdateWorker.RunAsync(target.Image, [Sync], tag, target.Log, ct);
        }
        var local = installation();
        using var claim = local.ClaimForWorker(unattendedFrom: CliApplication.Version);
        return await UpdateWorker.UntilParentClosesAsync(local.ParentClosed(), async token =>
        {
            UpdateWorker.RequireTag(expected, "v" + service.Version);
            var release = await releases.TaggedAsync(expected, token);
            if (NeedsClient(release)) await releases.ApplyAsync(release, claim.Installed, token);
            return $"Client: {expected}.";
        }, ct);
    }
}
