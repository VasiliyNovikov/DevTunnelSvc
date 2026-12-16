using System.ServiceProcess;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Platform;

internal sealed class ManagedServiceHost(ManagedInstance instance, HttpClient http, CredentialProtection credentials,
    Func<HttpClient> createRelayTransport) : ServiceBase
{
    private readonly CancellationTokenSource lifetime = new();
    private Task? running;

    internal static int Dispatch(ManagedInstance instance, HttpClient http, CredentialProtection credentials, Func<HttpClient> createRelayTransport)
    {
        using var service = new ManagedServiceHost(instance, http, credentials, createRelayTransport) { ServiceName = instance.Name, AutoLog = false, CanShutdown = true };
        Run(service);
        return service.ExitCode;
    }

    protected override void OnStart(string[] args)
    {
        running = args.Length == 0 ? RunTunnelsAsync() : StartMaintenance(args);
        if (running.IsCompleted) running.GetAwaiter().GetResult();
        _ = EndWhenWorkerExitsAsync(running);
    }

    private Task StartMaintenance(string[] args)
    {
        if (args is not ["maintenance", var ticket] || !Guid.TryParseExact(ticket, "N", out var id))
            throw new ArgumentException("Unknown service startup arguments.");
        ManagedMaintenance.Launch(instance, id);
        return Task.CompletedTask;
    }

    private Task RunTunnelsAsync()
    {
        var background = new AutoUpdateActions(() => ManagedMaintenance.RequirePublished(instance),
            ct => new ReleaseUpdate(http).FindNewerAsync(CliApplication.Version, ct),
            (pid, ct) => ManagedMaintenance.LaunchAutomaticAsync(instance, pid, ct), TimeProvider.System)
        { PrepareMaintenance = id => ManagedMaintenance.Launch(instance, id) };
        return ServiceLifetime.RunAsync(Console.Error, instance.Pipe, instance.State, new(instance.State, ServiceOwned: true),
            background, credentials, createRelayTransport, lifetime.Token, serveDesktop: true);
    }

    private async Task EndWhenWorkerExitsAsync(Task task)
    {
        await Task.Yield();
        await ObserveAsync(task).ConfigureAwait(false);
        if (lifetime.IsCancellationRequested) return;
        using var controller = new ServiceController(instance.Name);
        try
        {
            // A maintenance-only activation can finish before SCM publishes RUNNING.
            if (await WindowsServiceRegistration.StableStateAsync(controller, lifetime.Token) == ServiceControllerStatus.Running) Stop();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    protected override void OnStop()
    {
        RequestAdditionalTime(35000);
        OnShutdown();
    }

    protected override void OnShutdown()
    {
        lifetime.Cancel();
        ObserveAsync(running ?? Task.CompletedTask).GetAwaiter().GetResult();
    }

    private async Task ObserveAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception) { ExitCode = 1067; } // ServiceLifetime records the error code in the private log.
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) lifetime.Dispose();
        base.Dispose(disposing);
    }
}
