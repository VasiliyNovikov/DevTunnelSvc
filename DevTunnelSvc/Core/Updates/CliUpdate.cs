using System.Diagnostics;
using System.Globalization;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Service;

namespace DevTunnelSvc.Updates;

internal sealed record UpdateInstallation(string Image, string Directory, ControlPipe Pipe,
    Func<ProcessStartInfo, CancellationToken, Task<int>> RunInstalled, Func<Task> ParentClosed)
{
    internal AppLog Log { get; } = new(Directory, "update", Console.Error.WriteLine);
    internal void Announce(string current, string tag) => Log.Write($"Updating {current} to {tag}.");
    internal WorkerClaim ClaimForWorker()
    {
        var installed = UpdateWorker.InstalledPath(Image);
        return new(UpdateWorker.LockUpdates(Directory, Log), new(installed, () => UpdateWorker.AcquireLease(Image, installed, Directory),
            () => RefreshStartupAsync(installed)));
    }
    internal Task RestartAsync(string installed) => UpdateHandoff.StartInstalledAsync(installed, RunInstalled, Log.Write);

    private async Task RefreshStartupAsync(string installed)
    {
        var code = await UpdateHandoff.RefreshInstalledAsync(installed, ["install", "--refresh"], RunInstalled);
        Log.Write($"Startup registration refresh exit code: {code}.");
        if (code != 0)
            throw new InvalidOperationException($"The new release is installed, but startup registration refresh exited with code {code}. Retry 'devtunnelsvc install --refresh'.");
    }

    internal static async Task<string> FinishInstallAsync(string executable, string directory,
        Func<string, bool, CancellationToken, Task> register, bool refreshOnly, CancellationToken ct)
    {
        if (refreshOnly) UpdateMigrations.Run(directory, Console.Error.WriteLine);
        await register(executable, refreshOnly, ct);
        return refreshOnly ? "Startup registration checked." : "Installed for the current user. Run 'devtunnelsvc start'.";
    }
}

// A private worker copy holds the per-user update lock for its whole run and may replace only the image it was copied from.
internal sealed class WorkerClaim(IDisposable updating, ReleaseTarget installed) : IDisposable
{
    internal ReleaseTarget Installed => installed;
    public void Dispose() => updating.Dispose();
}

internal sealed class CliUpdate(HttpClient http, string version, Func<UpdateInstallation> installation)
{
    internal Task<string> RunAsync(UpdateOptions options, CancellationToken ct)
    {
        if (options.AutoServicePid is { } pid) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        if (!options.CheckOnly && options.WorkerTag is { } tag) return ApplyFromCopyAsync(tag, options, ct);
        return new ReleaseUpdate(http).CheckAsync(version, options.CheckOnly, (release, token) =>
        {
            var target = installation();
            target.Announce(version, release.TagName);
            string[] arguments = options.AutoServicePid is { } servicePid ? [AutoUpdates.Worker, servicePid.ToString(CultureInfo.InvariantCulture)]
                : options.Force ? ["update", "--force"] : ["update"];
            return UpdateWorker.RunAsync(target.Image, arguments, release.TagName, target.Log, token);
        }, ct);
    }

    private async Task<string> ApplyFromCopyAsync(string expectedTag, UpdateOptions options, CancellationToken ct)
    {
        var target = installation();
        using var claim = target.ClaimForWorker();
        var handoff = options.Force ? new UpdateHandoff((r, t) => Control.SendAsync(r, target.Pipe, t),
            () => target.RestartAsync(claim.Installed.Executable), target.Log.Write, options.AutoServicePid) : null;
        target.Log.Write("Verifying the selected release before installation.");
        return await target.Log.TraceAsync("Worker", () => UpdateWorker.UntilParentClosesAsync(target.ParentClosed(), t => new ReleaseUpdate(http, handoff)
            .RunAsync(version, claim.Installed, checkOnly: false, t, expectedTag), ct));
    }
}
