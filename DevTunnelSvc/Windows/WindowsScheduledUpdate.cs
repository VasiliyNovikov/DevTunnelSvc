using System.IO.Pipes;
using System.Security.Principal;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Platform;

// Use a separate scheduler job, not a child of the task that the update stops.
// The one-shot handoff pins the opted-in instance without persisting an update request.
internal static class WindowsScheduledUpdate
{
    internal static async Task LaunchAsync(string name, int pid, Func<CancellationToken, Task> launch, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        using var server = new NamedPipeServerStream(name + "-update", PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            Control.Options | PipeOptions.FirstPipeInstance);
        await launch(limit.Token);
        await server.WaitForConnectionAsync(limit.Token);
        await Control.WriteAsync(server, new Request(AutoUpdates.Worker, ServicePid: pid), ControlJson.Default.Request, limit.Token);
        var ack = await Control.ReadAsync(server, ControlJson.Default.Reply, limit.Token);
        if (ack != new Reply(true, "received")) throw new InvalidDataException("Invalid update task acknowledgement.");
    }

    internal static async Task ReceiveAsync(string name, Func<int, CancellationToken, Task<string>> update, CancellationToken ct)
    {
        int pid;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        using (var client = new NamedPipeClientStream(".", name + "-update", PipeDirection.InOut, Control.Options, TokenImpersonationLevel.Identification))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            await client.ConnectAsync(10000, limit.Token);
            var request = await Control.ReadAsync(client, ControlJson.Default.Request, limit.Token);
            request.RequireCompatible();
            pid = request is { Command: AutoUpdates.Worker, ServicePid: > 0 } ? request.ServicePid.Value :
                throw new InvalidDataException("Invalid automatic update handoff.");
            await Control.WriteAsync(client, new Reply(true, "received"), ControlJson.Default.Reply, limit.Token);
        }
        await update(pid, ct);
    }
}
