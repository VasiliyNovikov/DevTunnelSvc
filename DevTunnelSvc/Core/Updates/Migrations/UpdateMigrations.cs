using DevTunnelSvc.Service;

namespace DevTunnelSvc.Updates;

internal enum MigrationTarget { User, ManagedService, ManagedDesktop }

internal static class UpdateMigrations
{
    private sealed record Script(Action<string, Action<string>> Apply, Predicate<string>? RetiresTunnel = null);

    // Run in upgrade order. Each script checks its own input version and commits atomically.
    private static readonly Script[] ServiceScripts =
    [
        new(UpgradeMappingsV1.Run, UpgradeMappingsV1.IsRetired)
    ];
    private static readonly Script[] DesktopScripts = [new(RetireViewerProfile.Run)];
    private static readonly Script[] UserScripts = OperatingSystem.IsWindows() ? [.. ServiceScripts, .. DesktopScripts] : ServiceScripts;

    // Administrator approvals exist only in the helper's memory. Never bring them into a state migration.
    internal static bool RetiresTunnel(string tunnel) =>
        Array.Exists(ServiceScripts, script => script.RetiresTunnel?.Invoke(tunnel) == true);

    internal static void Run(string directory, Action<string> report, MigrationTarget target = MigrationTarget.User)
    {
        // The update worker already owns service.lock while the installed image runs install --refresh.
        // Serialize that callback with manual refreshes and first startup without retaking its lease.
        StateFile.EnsureDirectory(directory);
        var path = Path.Combine(directory, "migrations.lock");
        StateFile.RejectLink(path);
        using var lease = Acquire(path, target, report);
        if (lease is null) return;
        var scripts = target switch
        {
            MigrationTarget.User => UserScripts,
            MigrationTarget.ManagedService => ServiceScripts,
            MigrationTarget.ManagedDesktop => DesktopScripts,
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        foreach (var script in scripts) script.Apply(directory, report);
    }

    private static FileStream? Acquire(string path, MigrationTarget target, Action<string> report)
    {
        try { return StateFile.OpenOrCreate(path, FileShare.None); }
        catch (IOException ex) when (target == MigrationTarget.ManagedDesktop)
        {
            // The installed image may still be refreshing startup. Only this tray's obsolete profile can wait.
            report($"Viewer profile cleanup deferred until the next desktop start: {AppLog.ErrorCode(ex)}");
            return null;
        }
    }
}
