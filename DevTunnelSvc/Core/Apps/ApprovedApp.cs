using System.IO.Pipes;
using DevTunnelSvc.Service;

namespace DevTunnelSvc.Apps;

// The approval and pinned image outlive the transport. An attachment and its SSH sessions do not.
internal sealed class ApprovedApp(AppGrant grant, IAppEndpoint endpoint, IDisposable image) : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private Task serving = Task.CompletedTask;
    private volatile bool workerAttached;
    internal AppGrant Grant => grant;
    internal bool Attached => workerAttached;

    internal void Attach(ControlPipe address, Action<NamedPipeServerStream> verify, Action<string> report)
    {
        if (Attached) throw new InvalidOperationException("The previous app attachment is still closing.");
        var ct = lifetime.Token;
        workerAttached = true;
        serving = AppEndpoint.RunSessionAsync(async () =>
        {
            NamedPipeServerStream? control = null;
            try
            {
                control = await ConnectAsync(address, verify, ct).ConfigureAwait(false);
                await ControlServer.WriteReplyAsync(control, new(Success: true, endpoint.Fingerprint), ct);
                await ServeAsync(control, address, verify, report, ct);
            }
            finally
            {
                // EOF acknowledges detach. A restart or upgrade can arrive before this task returns.
                workerAttached = false;
                control?.Dispose();
            }
        }, report);
    }

    internal static async Task<NamedPipeServerStream> ConnectAsync(ControlPipe pipe, Action<NamedPipeServerStream> verify, CancellationToken ct)
    {
        var client = pipe.Listen();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await client.WaitForConnectionAsync(deadline.Token);
            verify(client);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    private async Task ServeAsync(Stream control, ControlPipe address, Action<NamedPipeServerStream> verify, Action<string> report, CancellationToken ct)
    {
        using var attached = CancellationTokenSource.CreateLinkedTokenSource(ct);
        List<Task> channels = [];
        var bytes = new byte[16];
        try
        {
            while (await control.ReadAsync(bytes.AsMemory(0, 1), ct) != 0)
            {
                await control.ReadExactlyAsync(bytes.AsMemory(1), ct);
                var ticket = new Guid(bytes);
                if (ticket == Guid.Empty) return;
                channels.RemoveAll(channel => channel.IsCompleted);
                // The worker may free its slot before the terminal has finished closing. Let only
                // this ticket time out rather than ending the attachment and every other session.
                if (channels.Count >= AppTunnel.SessionLimit)
                {
                    report("Elevated SSH app session limit reached.");
                    continue;
                }
                var channel = address.Child("-" + ticket.ToString("N"));
                channels.Add(ServeClientAsync(channel, verify, report, attached.Token));
            }
        }
        finally
        {
            await attached.CancelAsync();
            await Task.WhenAll(channels);
        }
    }

    private Task ServeClientAsync(ControlPipe channel, Action<NamedPipeServerStream> verify, Action<string> report, CancellationToken ct) =>
        AppEndpoint.RunSessionAsync(async () =>
        {
            using var client = await ConnectAsync(channel, verify, ct);
            await endpoint.ServeAsync(client, ct);
        }, report);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await lifetime.CancelAsync();
            await serving;
        }
        finally
        {
            lifetime.Dispose();
            image.Dispose();
            await endpoint.DisposeAsync();
        }
    }
}
