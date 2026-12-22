using System.Diagnostics;
using DevTunnelSvc.Auth;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Platform;

internal sealed class WindowsEntry(HttpClient http, Func<WindowsServiceRegistration?> registration)
{
#if !WINDOWS_FIXTURE
    private static async Task<int> Main(string[] args)
    {
        using var http = GitHubOAuth.CreateClient();
        return await new WindowsEntry(http, WindowsServiceRegistration.Find).RunAsync(args);
    }
#endif

    internal async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args is [WindowsAppBroker.Command, ..]) return await WindowsAppBroker.RunAsync(args, http);
            return await DispatchAsync(args);
        }
        catch (Exception ex) { Console.Error.WriteLine(AppLog.Detail(ex)); return 1; }
    }

    private async Task<int> DispatchAsync(string[] args)
    {
        var platform = new WindowsPlatform(registration, _ => WindowsPlatform.LaunchAsync(ServiceLifetime.ApplicationExecutable(), i => Process.Start(i)!.Dispose()))
        { ManagedUpdate = RunUpdateAsync, AppElevation = WindowsAppBroker.Client() };
        if (ManagedServiceCommands.Matches(args))
            return await ManagedServiceCommands.InvokeAsync(args, http, platform.Credentials);
        var app = new CliApplication(platform);
        if (ShouldCatchUp(args) && await CatchUpAndDispatchAsync(args) is { } code) return code;
        return await app.RunAsync(args, (name, log, queries, stopped) => new TrayIcon(name, log, queries, stopped, app.RequireSingleFileUpdate),
            [TrayUpdateUI.Command((pid, selected, tag, tray, ct) => TrayUpdateAsync(app, pid, selected, tag, tray, ct)),
                .. WindowsDesktopCommands.Create(platform, registration, (tag, ct) => Client(RequireManaged()).CatchUpAsync(tag, ct))]);
    }

    private async Task<int?> CatchUpAndDispatchAsync(string[] args)
    {
        if (registration() is not { Instance: { } managed } reg || !managed.ClientBehind(CliApplication.Version)) return null;
        WindowsServiceRegistration.RequireLimitedUser();
        reg.RequireWorker(ServiceLifetime.ApplicationExecutable());
        await Client(managed).CatchUpAsync(null, CancellationToken.None);
        // The new client may speak a newer control protocol. Never execute a service-owned image here.
        return Process.Run(new ProcessStartInfo(reg.Worker, args)).ExitCode;
    }

    private static bool ShouldCatchUp(string[] args) => args is ["start" or "status" or "login" or "logout" or "tray" or "host" or "connect" or
        "auto-update" or "disconnect" or "unhost" or "list" or "create" or "delete" or "server", ..] && !args.Contains("--help", StringComparer.Ordinal);

    private Task<string> RunUpdateAsync(UpdateOptions options, CancellationToken ct) =>
        Client(RequireManaged()).CliAsync(options, ct);

    private ManagedInstance RequireManaged() => registration()?.Instance ?? throw new InvalidOperationException("No managed Windows Service is registered.");

    private ManagedClientUpdate Client(ManagedInstance instance) => new(instance, http, () =>
    {
        var image = ServiceLifetime.ApplicationExecutable();
        WindowsServiceRegistration.RequireLimitedUser();
        (registration() ?? throw new InvalidOperationException("Missing managed service registration.")).RequireWorker(UpdateWorker.OriginalImage(image) ?? image);
        if (!WindowsBundle.IsPublished(image)) throw new InvalidOperationException("Only a published client can self-update.");
        return new(image, InstanceLease.DefaultDirectory, instance.Pipe, ServiceLifetime.ExitCodeAsync, UpdateWorker.ParentClosed);
    });

    private Task<int> TrayUpdateAsync(CliApplication app, int pid, string? selected, string? tag, int? tray, CancellationToken ct) =>
        registration()?.Instance is { } managed ? ManagedTrayUpdate.RunAsync(Client(managed), pid, selected, tag, tray, ct) :
            TrayUpdateUI.FromTrayAsync(app.GetUpdateInstallation, pid, selected, tag, tray, ct);

}

internal static class ManagedServiceCommands
{
    internal static bool Matches(string[] args) => args is ["__managed-scm" or ManagedMaintenance.Automatic or
        ManagedMaintenance.Listener or ManagedMaintenance.ControlCommand, _, ..];

    internal static async Task<int> InvokeAsync(string[] args, HttpClient http, CredentialProtection credentials)
    {
        var managed = ManagedInstance.ForService(args[1]);
        if (args is ["__managed-scm", _]) return ManagedServiceHost.Dispatch(managed, http, credentials, RelayTransport.CreateClient);
        if (args is [ManagedMaintenance.ControlCommand, _, var operation]) await ControlServiceAsync(managed, operation);
        else await RunMaintenanceAsync(new ManagedMaintenance(managed, http, ServiceLifetime.ApplicationExecutable()), args);
        return 0;
    }

    private static Task RunMaintenanceAsync(ManagedMaintenance worker, string[] args) => args switch
    {
        [ManagedMaintenance.Listener or ManagedMaintenance.Automatic, _, var argument] =>
            worker.RunAsync(args[0], argument, null, CancellationToken.None),
        [ManagedMaintenance.Listener or ManagedMaintenance.Automatic, _, var argument, UpdateWorker.TagOption, var tag] =>
            worker.RunAsync(args[0], argument, tag, CancellationToken.None),
        _ => throw new ArgumentException("Invalid service update arguments.")
    };

    private static async Task ControlServiceAsync(ManagedInstance managed, string operation)
    {
        if (operation == "migrate")
        {
            UpdateMigrations.Run(managed.State, Console.Error.WriteLine, MigrationTarget.ManagedService);
            return;
        }
        if (operation == "start") await WindowsServiceRegistration.ChangeAsyncCore(managed.Name, start: true, CancellationToken.None);
        else if (operation != "status") throw new ArgumentException("Invalid service lifecycle operation.");
        await ServiceLifetime.StartAsync(checkExisting: false, t => Control.SendAsync(new("status"), managed.Pipe, t), _ => Task.CompletedTask, CancellationToken.None);
    }
}
