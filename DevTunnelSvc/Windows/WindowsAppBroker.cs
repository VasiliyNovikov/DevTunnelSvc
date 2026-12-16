using System.Security.Principal;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Platform;

internal static class WindowsAppBroker
{
    internal const string Command = "__app-broker";

    internal static AppElevation Client()
    {
        var pipe = ApprovalPipes.ForOwner(WindowsServiceRegistration.CurrentUser());
        return new(pipe, () => ApprovalPipes.Exists(pipe.Name), ct => WindowsServiceSetup.LaunchAppBrokerAsync(pipe.Name, ct),
            () => AppAccess.ReadKeys(ServiceLifetime.UserHome));
    }

    internal static Task<int> RunAsync(string[] args, HttpClient http)
    {
        using var self = WindowsIdentity.GetCurrent();
        if (!Environment.UserInteractive || !new WindowsPrincipal(self).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("The app approval helper requires interactive administrator consent.");
        var owner = WindowsServiceRegistration.CurrentUser();
        var pipe = ApprovalPipes.ForOwner(owner);
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DevTunnelSvc", "app-host-" + owner.Value);
        RequirePrivateImage(root);
        return ServeAsync(args, http, pipe, root, self.Name);
    }

    private static void RequirePrivateImage(string root)
    {
        var expected = Path.Combine(root, "v" + CliApplication.Version, "devtunnelsvc.exe");
        if (!string.Equals(expected, ServiceLifetime.ApplicationExecutable(), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.Combine(root, "bundles"), Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR"), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The approval helper requires its own protected image and extraction directory.");
        using var image = ApprovedImage.Pin(expected);
        if (!WindowsBundle.IsPublished(expected)) throw new InvalidOperationException("The approval helper needs a published bundle.");
    }

    private static Task<int> ServeAsync(string[] args, HttpClient http, ManagedPipe pipe, string root, string account) =>
        TrayApplication.RunAsync(async () =>
        {
            var session = pipe.Session!.Value;
            var log = new AppLog(root, "app-helper", Console.Error.WriteLine);
            var review = new WindowsAppReview(root, WindowsPlatform.UserProtection, account, (text, ct) =>
                TrayDialog.PromptAsync(new("Review elevated SSH access", text, Scrollable: true), "Approve access", ct));
            var broker = new AppBroker(pipe, (stream, pid) => ApprovalPipes.VerifyClient(stream, pid, session), review.ReviewAsync, log.Write);
            var update = new AppBrokerUpdate(root, new ReleaseUpdate(http), session);
            using var listener = pipe.Listen(successor: args.Length > 1);
            if (args.Length > 1) await update.AcceptAsync(args, broker, review);
            await broker.RunAsync(listener, CliApplication.Version, update.PrepareAsync, CancellationToken.None);
            return 0;
        });
}
