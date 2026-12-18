using System.Globalization;
using System.IO.Pipes;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Apps;

// Only an explicit CLI request can launch the helper. The worker never receives the command line or keys.
internal sealed class AppElevation(ControlPipe broker, Func<bool> running, Func<CancellationToken, Task> launch,
    Func<IReadOnlySet<AppPublicKey>> readKeys)
{
    internal async Task<string> PublishAsync(Mapping map, Func<Request, CancellationToken, Task<string>> send, CancellationToken ct)
    {
        var tunnel = Control.TunnelId(map.Tunnel);
        var prepare = map.IsSshServer ? "prepare-ssh-elevation" : "prepare-app-elevation";
        var worker = await send(new(prepare, tunnel, map.TunnelPort, map.LocalPort), ct);
        if (!int.TryParse(worker, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
            throw new InvalidDataException("The service returned an invalid process ID. Elevation was not requested.");
        var version = map.IsSshServer ? AppOffer.SshVersionFor(map.Ssh) : AppOffer.CurrentVersion;
        var offer = new AppOffer(tunnel, map.TunnelPort, map.LocalPort, map.App, [.. readKeys()], version) { Ssh = map.Ssh };
        offer.Validate();
        map.App?.RequireAvailable();
        if (!running()) await launch(ct);
        var invitation = await CommandAsync(new(map.IsSshServer ? "review-ssh" : "review"), ct);
        using var review = await OpenAsync(Channel(invitation), ct);
        await Control.WriteAsync(review, offer, AppOfferJson.Default.AppOffer, ct);
        var id = Guid.ParseExact(await Control.ReadReplyAsync(review, ct), "N");
        var publish = map.IsSshServer ? "host-elevated-ssh" : "host-elevated-app";
        var request = new Request(publish, tunnel, map.TunnelPort, map.LocalPort, ServicePid: pid) { ApprovalId = id };
        var result = await send(request, ct);
        await review.WriteAsync(new byte[] { 1 }, ct);
        if (await Control.ReadReplyAsync(review, ct) != "published") throw new IOException("Approval did not commit.");
        return result;
    }

    internal async Task<IAppEndpoint> AttachAsync(Mapping map, CancellationToken ct)
    {
        if (!running()) throw new ApprovalRequiredException();
        try { return await ConnectAttachmentAsync(map, ct); }
        catch (Exception ex) when (ex is IOException or TimeoutException && !running())
        {
            // The helper can exit between the presence check and the greeting. A dead grant
            // requires local approval, not the relay's network retry loop.
            throw new ApprovalRequiredException();
        }
    }

    private async Task<IAppEndpoint> ConnectAttachmentAsync(Mapping map, CancellationToken ct)
    {
        var result = await CommandAsync(ForMap("attach", map), ct);
        if (result == "expired") throw new ApprovalRequiredException();
        if (result == "updating") throw new IOException("The elevated helper is updating.");
        var name = Channel(result);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        var control = await OpenAsync(name, limit.Token);
        try { return new AppLink(control, name, await Control.ReadReplyAsync(control, limit.Token)); }
        catch { control.Dispose(); throw; }
    }

    private ControlPipe Channel(string ticket) => broker.Child("-" + Guid.ParseExact(ticket, "N").ToString("N"));

    private static Request ForMap(string operation, Mapping map) =>
        new(map.IsSshServer ? operation + "-ssh" : operation, Control.TunnelId(map.Tunnel), map.TunnelPort, map.LocalPort)
        { ApprovalId = map.ApprovalId };

    internal Task RevokeAsync(Mapping map, CancellationToken ct) =>
        running() ? CommandAsync(ForMap("revoke", map), ct) : Task.CompletedTask;

    internal Task LogoutAsync() => running() ? CommandAsync(new("logout"), CancellationToken.None) : Task.CompletedTask;

    internal async Task NotifyVersionAsync(string version, CancellationToken ct)
    {
        if (!running()) return;
        var status = await CommandAsync(new("version", Server: version), ct);
        if (status == "busy")
            throw new InvalidOperationException("The approval helper is busy. Stop the per-user service and retry 'install --refresh'.");
        if (status is not ("current" or "upgrade" or "updating"))
            throw new InvalidDataException("Unknown app helper update state.");
    }

    private async Task<string> CommandAsync(Request request, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        using var pipe = await ReadyAsync(limit.Token);
        await Control.WriteAsync(pipe, request with { ServicePid = Environment.ProcessId }, ControlJson.Default.Request, limit.Token);
        return await Control.ReadReplyAsync(pipe, limit.Token);
    }

    private async Task<NamedPipeClientStream> ReadyAsync(CancellationToken ct)
    {
        // Windows can still connect a client to the old listener after its accept was cancelled.
        // Retry only the greeting, never replay a request that might already have taken effect.
        while (true)
        {
            NamedPipeClientStream? pipe = null;
            try
            {
                pipe = await OpenAsync(broker, ct);
                if (await Control.ReadReplyAsync(pipe, ct) != "ready") throw new InvalidDataException("Incompatible app helper.");
                return pipe;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                pipe?.Dispose();
                if (!running()) throw;
                await Task.Delay(50, ct);
            }
            catch { pipe?.Dispose(); throw; }
        }
    }

    internal static async Task<NamedPipeClientStream> OpenAsync(ControlPipe endpoint, CancellationToken ct)
    {
        var client = endpoint.Open();
        try
        {
            await client.ConnectAsync(5000, ct);
            endpoint.VerifyServer(client);
            return client;
        }
        catch { client.Dispose(); throw; }
    }
}
