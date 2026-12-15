using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;

namespace DevTunnelSvc.Platform;

internal sealed record WindowsServiceRegistration(string Worker, Func<bool, CancellationToken, Task> ChangeAsync)
{
    internal ManagedInstance? Instance { get; init; }
    internal static string NameFor(SecurityIdentifier user) => $"DevTunnelSvc-{user.Value}";
    internal static string KeyFor(SecurityIdentifier user) => $@"SYSTEM\CurrentControlSet\Services\{NameFor(user)}";

    internal static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new InvalidOperationException("The Windows account has no user SID.");
    }

    internal static WindowsServiceRegistration? Find()
    {
        var owner = CurrentUser();
        using var key = Registry.LocalMachine.OpenSubKey(KeyFor(owner));
        if (key is null) return null;
        if (key.GetValue("DevTunnelSvcWorker") is not string path || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("The Windows Service registration is incomplete. Have an administrator inspect it before changing modes.");
        var instance = ManagedInstance.Read(owner, key);
        return new(path, (start, ct) => ChangeAsyncCore(instance.Name, start, ct)) { Instance = instance };
    }

    internal static WindowsServiceRegistration Require() => Find()
        ?? throw new InvalidOperationException("No Windows Service is registered for this account. The default installation already includes its own tray.");

    internal static void RequireLimitedUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Use a non-elevated Windows user token for the tunnel worker and desktop client.");
    }

    internal void RequireWorker(string executable)
    {
        if (!string.Equals(Worker, executable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Use the Windows Service installation at '{Worker}'.");
    }

    internal static async Task ChangeAsyncCore(string name, bool start, CancellationToken ct)
    {
        using var controller = new ServiceController(name);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var state = await StableStateAsync(controller, timeout.Token);
        var (wanted, change) = start ? (ServiceControllerStatus.Running, (Action)controller.Start) :
            (ServiceControllerStatus.Stopped, () => controller.Stop(stopDependentServices: false));
        if (state == wanted) return;
        change();
        if (await StableStateAsync(controller, timeout.Token) != wanted)
            throw new InvalidOperationException($"The Windows Service did not reach {wanted}. Check app.log and the Windows System event log.");
    }

    internal static async Task<ServiceControllerStatus> StableStateAsync(ServiceController controller, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            controller.Refresh();
            var status = controller.Status;
            if (status is not (ServiceControllerStatus.StartPending or ServiceControllerStatus.StopPending)) return status;
            await Task.Delay(200, ct);
        }
    }
}
