using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Service;

namespace DevTunnelSvc.RelayClient;

// Control starts requests in order. Only their network waits and completions overlap.
internal sealed class RelayViewers(RelayTransport relay)
{
    private readonly List<Task> pending = [];
    private CancellationTokenSource? changing;
    private readonly List<Task> active = [];
    private TaskCompletionSource? closing;

    internal async Task<string> ExecuteAsync(Request request, CancellationToken ct)
    {
        if (request.Viewer is not { Action: { } action } viewer || request.RelayOrigin != relay.Server.Origin.AbsoluteUri)
            throw new InvalidOperationException("The relay registration changed. Refresh the tunnel list and reopen the viewer.");
        var reply = await RequestAsync(action, ct, viewer.SignInId);
        return JsonSerializer.Serialize(reply, DesktopJson.Default.DesktopReply);
    }

    internal Task<DesktopReply> RequestAsync(DesktopRequest action, CancellationToken ct, Guid? expectedSignIn = null)
    {
        var id = relay.Login.SignInId ?? throw new InvalidOperationException("Sign in to the relay under Servers first.");
        if (expectedSignIn.HasValue && expectedSignIn != id)
            throw new InvalidOperationException("The relay sign-in changed. Refresh the tunnel list and reopen the viewer.");
        changing ??= new();
        pending.RemoveAll(task => task.IsCompleted);
        var setup = PrepareAsync(action, id, changing.Token, ct);
        pending.Add(setup);
        return setup;
    }

    private async Task<DesktopReply> PrepareAsync(DesktopRequest action, Guid id, CancellationToken changed, CancellationToken ct)
    {
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(changed, ct);
        try { return await ExchangeAsync(action, id, setup.Token); }
        catch (OperationCanceledException) when (changed.IsCancellationRequested)
        {
            throw new InvalidOperationException("Viewer setup cancelled because the service or sign-in is changing.");
        }
    }

    private async Task<WebSocket> OpenAsync(CancellationToken ct)
    {
        try { return await relay.OpenAsync(RelayApi.Root + DesktopWire.Path, ct); }
        catch (RelayRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException("Native viewers are unavailable. Update the relay and enable viewer access.", ex);
        }
    }

    private async Task<DesktopReply> ExchangeAsync(DesktopRequest action, Guid id, CancellationToken ct)
    {
        WebSocket? socket = await OpenAsync(ct);
        try
        {
            await DesktopWire.SendAsync(socket, action, DesktopJson.Default.DesktopRequest, ct);
            var reply = await DesktopWire.ReadAsync(socket, DesktopWire.MaxReply, DesktopJson.Default.DesktopReply, ct);
            ct.ThrowIfCancellationRequested();
            if (relay.Login.SignInId != id) throw new InvalidOperationException("The relay sign-in expired. Sign in again.");
            if (reply.Error is { } error) throw new InvalidOperationException(error);
            if (action.Action != DesktopAction.Connect) return Form(reply, action);
            if (reply.Document is not null || reply.Ticket is null) throw new InvalidDataException("Missing viewer ticket.");
            DesktopSocket.Validate(relay.Server.Origin, reply.Ticket);
            lock (active)
            {
                ct.ThrowIfCancellationRequested();
                closing ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                active.RemoveAll(task => task.IsCompletedSuccessfully);
                active.Add(WatchAsync(socket, closing.Task));
            }
            socket = null;
            return reply;
        }
        finally { socket?.Dispose(); }
    }

    private DesktopReply Form(DesktopReply reply, DesktopRequest action)
    {
        if (reply.Ticket is not null || reply.Document is not { Screen: { } screen } form ||
            !ValidChoices(form) || !ExpectedPage(screen, action))
            throw new InvalidDataException("Unexpected viewer form.");
        return new(Document: form with { Screen = screen with { User = relay.Login.Account } });
    }

    private static bool ValidChoices(PortalDocument form)
    {
        var page = form.Screen;
        // Null entries are not covered by JSON nullable annotations. A missing import must never mean "generate".
        return form.KeyIds.Length == page.Keys.Length && !page.Keys.Contains(null) && !page.Hosts.Contains(null) &&
            !page.Imports.Any(string.IsNullOrEmpty);
    }

    private static bool ExpectedPage(PortalPage page, DesktopRequest action) => action.Action == DesktopAction.Open
        ? page.Page == "connect" && page.Name == action.Name && page.Port == action.Port && page.Protocol == action.Protocol
        : page.Page == "keys";

    private async Task WatchAsync(WebSocket socket, Task stop)
    {
        using (socket)
        using (var lifetime = new CancellationTokenSource())
        {
            var watch = relay.MonitorAsync(lifetime, RelayWire.WatchAsync(socket, lifetime.Token));
            if (await Task.WhenAny(watch, stop) == stop)
            {
                // Wait for revocation before returning from logout, but never depend on a reachable relay to forget a grant.
                lifetime.CancelAfter(TimeSpan.FromSeconds(5));
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, lifetime.Token); }
                catch (Exception ex) when (RelayTransport.IsConnectionError(ex))
                {
                    await lifetime.CancelAsync();
                    relay.Report(ex);
                }
            }
            await watch;
        }
    }

    internal async Task CancelSetupAsync()
    {
        // Admission and replacement both start on the control loop. No new setup can join during this drain.
        if (changing is null) return;
        using var cancellation = changing;
        changing = null;
        await cancellation.CancelAsync();
        // Each control reply observes its own failure. Drain before replacing the grant or releasing the provider.
        await Task.WhenAll(pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        pending.Clear();
    }

    internal async Task CloseAsync()
    {
        await CancelSetupAsync();
        if (closing is null) return;
        closing.SetResult();
        closing = null;
        await Task.WhenAll(active);
        active.Clear();
    }
}
