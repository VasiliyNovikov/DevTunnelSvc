using DevTunnelSvc.Apps;
using DevTunnelSvc.Service;

namespace DevTunnelSvc.Updates;

internal static class UpdateMigrations
{
    private sealed record Script(Action<string, Action<string>> Apply, Predicate<AppGrant>? RetiresApproval = null);

    // Run in upgrade order. Each script checks its own input version and commits atomically.
    private static readonly Script[] Scripts =
    [
        new(UpgradeMappingsV1.Run, grant => UpgradeMappingsV1.IsRetired(grant.Offer.Tunnel))
    ];

    // Administrator approvals exist only in the helper's memory. Never bring them into a state migration.
    internal static bool RetiresApproval(AppGrant grant) =>
        Array.Exists(Scripts, script => script.RetiresApproval?.Invoke(grant) == true);

    internal static void Run(string directory, Action<string> report)
    {
        // The update worker already owns service.lock while the installed image runs install --refresh.
        // Serialize that callback with manual refreshes and first startup without retaking its lease.
        StateFile.EnsureDirectory(directory);
        var path = Path.Combine(directory, "migrations.lock");
        StateFile.RejectLink(path);
        using var lease = StateFile.OpenOrCreate(path, FileShare.None);
        foreach (var script in Scripts) script.Apply(directory, report);
    }
}
