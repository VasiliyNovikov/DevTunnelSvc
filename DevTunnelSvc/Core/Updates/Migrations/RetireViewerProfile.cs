using DevTunnelSvc.Service;

namespace DevTunnelSvc.Updates;

internal static class RetireViewerProfile
{
    internal static void Run(string directory, Action<string> report)
    {
        // The released desktop stored all relay sign-ins in this dedicated WebView2 data folder.
        // No new viewer reads it. A partially removed profile is safe to retry on the next start.
        var viewer = Path.Combine(directory, "viewer");
        var profile = Path.Combine(viewer, "EBWebView");
        try
        {
            StateFile.RejectLink(viewer);
            if (!Directory.Exists(profile)) return;
            StateFile.RejectLink(profile);
            Directory.Delete(profile, recursive: true);
            if (!Directory.EnumerateFileSystemEntries(viewer).Any()) Directory.Delete(viewer);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report($"Could not remove the old viewer sign-in ({AppLog.ErrorCode(ex)}). Close older clients and run 'devtunnelsvc install --refresh'.");
        }
    }
}
