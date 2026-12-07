using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;

namespace DevTunnelSvc.Platform;

// SCM owns this small LocalService process. Task Scheduler creates the user's normal,
// non-elevated token even when that user is an administrator. Neither process needs a desktop.
internal sealed class WindowsBootService : ServiceBase
{
    private readonly SecurityIdentifier user;
    private readonly CancellationTokenSource stopping = new();
    private Task? worker;
    private static readonly SecurityIdentifier LocalService = new(WellKnownSidType.LocalServiceSid, null);

    private WindowsBootService(SecurityIdentifier user)
    {
        this.user = user;
        ServiceName = WindowsServiceRegistration.NameFor(user);
        CanShutdown = true;
        AutoLog = false;
    }

    internal static int Dispatch(string sid)
    {
        if (WindowsServiceRegistration.CurrentUser() != LocalService)
            throw new InvalidOperationException("Only the LocalService boot launcher may run this command.");
        using var service = new WindowsBootService(new(sid));
        Run(service);
        return service.ExitCode;
    }

    protected override void OnStart(string[] args)
    {
        RequestAdditionalTime(45000);
        var pipe = OpenLifecyclePipe();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            StartWorkerAsync(pipe, timeout.Token).GetAwaiter().GetResult();
            worker = ObserveAsync(pipe);
            _ = StopAfterWorkerAsync(worker);
        }
        catch { pipe.Dispose(); throw; }
    }

    private NamedPipeServerStream OpenLifecyclePipe()
    {
        var acl = new PipeSecurity();
        acl.SetOwner(LocalService);
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new(LocalService, PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(ServiceName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, acl);
    }

    private async Task StartWorkerAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await StartTaskAsync(ServiceName, ct);
        await pipe.WaitForConnectionAsync(ct);
        await BootLink.ExpectReadyAsync(pipe, ct);
    }

    internal static async Task StartTaskAsync(string task, CancellationToken ct)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), (string[])["/Run", "/TN", task])
        { CreateNoWindow = true };
        var result = await ServiceLifetime.ExitCodeAsync(info, ct);
        if (result != 0) throw new InvalidOperationException($"Task Scheduler could not launch the worker (exit {result}).");
    }

    private async Task ObserveAsync(NamedPipeServerStream pipe)
    {
        try { await BootLink.SuperviseAsync(pipe, stopping.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or System.TimeoutException or InvalidDataException) { ExitCode = 1067; }
        finally { pipe.Dispose(); }
    }

    private async Task StopAfterWorkerAsync(Task finished)
    {
        await Task.Yield();
        await finished.ConfigureAwait(false);
        if (!stopping.IsCancellationRequested) Stop();
    }

    protected override void OnStop()
    {
        RequestAdditionalTime(35000);
        OnShutdown();
    }

    protected override void OnShutdown()
    {
        stopping.Cancel();
        worker?.GetAwaiter().GetResult();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) stopping.Dispose();
        base.Dispose(disposing);
    }

    internal static async Task RunWorkerAsync(Func<CancellationToken, Task> run, CancellationToken ct)
    {
        WindowsServiceRegistration.RequireLimitedUser();
        var name = WindowsServiceRegistration.NameFor(WindowsServiceRegistration.CurrentUser());
        using var pipe = new NamedPipeClientStream(".", name, PipeAccessRights.ReadWrite, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        await pipe.ConnectAsync(10000, ct);
        if (!LocalService.Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier))))
            throw new UnauthorizedAccessException("Unexpected boot launcher identity.");
        await BootLink.RunAsync(pipe, run, ct);
    }
}
