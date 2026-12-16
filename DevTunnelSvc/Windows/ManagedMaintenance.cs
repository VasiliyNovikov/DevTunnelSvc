using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.ServiceProcess;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Platform;

internal sealed class ManagedMaintenance(ManagedInstance instance, HttpClient http, string image)
{
    internal const string Listener = "__managed-maintenance", Automatic = "__managed-auto", ControlCommand = "__managed-control";
    private readonly AppLog log = new(instance.State, "update", Console.Error.WriteLine);

    internal static void RequirePublished(ManagedInstance instance)
    {
        if (!WindowsBundle.IsPublished(instance.Image)) throw new InvalidOperationException("The Windows Service needs a published single-file image.");
    }

    internal static void Launch(ManagedInstance instance, Guid ticket) => Start(instance, Listener, ticket.ToString("N"));

    internal static Task LaunchAutomaticAsync(ManagedInstance instance, int pid, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Start(instance, Automatic, pid.ToString(CultureInfo.InvariantCulture));
        return Task.CompletedTask;
    }

    private static void Start(ManagedInstance instance, string command, string argument) =>
        Process.StartAndForget(new ProcessStartInfo(instance.Image, (string[])[command, instance.Owner, argument]) { StartDetached = true });

    internal async Task RunAsync(string command, string argument, string? privateTag, CancellationToken ct)
    {
        if (privateTag is null)
        {
            // The private listener must outlive both the original SCM process and replacement of its bundle.
            await UpdateWorker.RunAsync(instance.Image, [command, instance.Owner, argument], "managed", log, ct);
            return;
        }
        var installed = UpdateWorker.InstalledPath(image);
        if (command == Listener) await ListenAsync(Guid.ParseExact(argument, "N"), installed, ct);
        else
        {
            var pid = int.Parse(argument, NumberStyles.None, CultureInfo.InvariantCulture);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
            await ApplyAsync(installed, new("automatic", ServicePid: pid), ct);
        }
    }

    private async Task ListenAsync(Guid ticket, string installed, CancellationToken ct)
    {
        using var pipe = TicketPipe(instance, ticket).Listen();
        using var limit = HandoffDeadline(ct);
        await pipe.WaitForConnectionAsync(limit.Token);
        var request = await Control.ReadAsync(pipe, ControlJson.Default.Request, limit.Token);
        Reply reply;
        try
        {
            ValidateRequest(request);
            limit.CancelAfter(TimeSpan.FromMinutes(6));
            reply = new(Success: true, await ApplyAsync(installed, request, limit.Token));
        }
        catch (Exception ex) { log.Write($"Maintenance failed: {AppLog.ErrorCode(ex)}"); reply = new(Success: false, AppLog.Detail(ex)); }
        await ControlServer.WriteReplyAsync(pipe, reply, ct);
    }

    private static void ValidateRequest(Request request)
    {
        request.RequireCompatible();
        if (request.Command is not ("apply" or "force") || request.Tunnel is null || request.ServicePid is not >= 0)
            throw new InvalidDataException("Invalid maintenance request.");
    }

    private async Task<string> ApplyAsync(string installed, Request request, CancellationToken ct)
    {
        using var updating = UpdateWorker.LockUpdates(instance.State, log);
        using var previous = PinWorker(request);
        var target = new ReleaseTarget(installed, () =>
        {
            if (previous is { HasExited: false }) throw new IOException("Waiting for the previous worker to exit.");
            return UpdateWorker.AcquireLease(image, installed, instance.State);
        }, () => MigrateAsync(installed));
        var automatic = request.Command == "automatic";
        var flow = request.Command == "apply" ? null : new UpdateHandoff((r, t) => Control.SendAsync(r, instance.Pipe, t),
            () => UpdateHandoff.StartInstalledAsync(installed, ServiceLifetime.ExitCodeAsync, log.Write, ControlCommand, instance.Owner),
            log.Write, automatic ? request.ServicePid : null)
        { SelectedPid = request.ServicePid };
        return await new ReleaseUpdate(http, flow).RunAsync(CliApplication.Version, target, checkOnly: false, ct, request.Tunnel);
    }

    private async Task MigrateAsync(string installed)
    {
        var code = await UpdateHandoff.RefreshInstalledAsync(installed, [ControlCommand, instance.Owner, "migrate"], ServiceLifetime.ExitCodeAsync);
        if (code != 0) throw new InvalidOperationException($"The installed service migration exited with code {code}.");
    }

    private static Process? PinWorker(Request request)
    {
        if (request.Command == "apply" || request.ServicePid is not > 0) return null;
        var process = Process.GetProcessById(request.ServicePid.Value);
        try { _ = process.SafeHandle; return process; }
        catch { process.Dispose(); throw; }
    }

    internal static async Task<string> RequestAsync(ManagedInstance instance, string tag, bool force, int? selected, CancellationToken ct)
    {
        var ticket = Guid.NewGuid();
        using var limit = HandoffDeadline(ct);
        var pid = await PrepareAsync(instance, ticket, selected, limit.Token);
        ct.ThrowIfCancellationRequested();
        // Once handed off, wait for the bounded result: the service updater may owe a restart.
        return await Control.ExchangeAsync(new(force ? "force" : "apply", tag, ServicePid: pid), TicketPipe(instance, ticket),
            30000, TimeSpan.FromMinutes(8), CancellationToken.None);
    }

    private static ControlPipe TicketPipe(ManagedInstance instance, Guid ticket) => instance.Pipe.Child("-update-" + ticket.ToString("N"));

    private static CancellationTokenSource HandoffDeadline(CancellationToken ct)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        return limit;
    }

    private static async Task<int> PrepareAsync(ManagedInstance instance, Guid ticket, int? selected, CancellationToken ct)
    {
        using var controller = new ServiceController(instance.Name);
        var id = ticket.ToString("N");
        if (await WindowsServiceRegistration.StableStateAsync(controller, ct) == ServiceControllerStatus.Stopped)
            return await WakeStoppedAsync(controller, id, selected, ct);
        var result = await Control.SendAsync(new("prepare-maintenance", id, ServicePid: selected), instance.Pipe, ct);
        return int.TryParse(result, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0
            ? pid : throw new InvalidDataException("Invalid service instance in update handoff.");
    }

    private static async Task<int> WakeStoppedAsync(ServiceController controller, string id, int? selected, CancellationToken ct)
    {
        if (selected.HasValue) throw new InvalidOperationException("The selected service is no longer running.");
        controller.Start(["maintenance", id]);
        do { await Task.Delay(150, ct); controller.Refresh(); } while (controller.Status != ServiceControllerStatus.Stopped);
        return 0;
    }
}
