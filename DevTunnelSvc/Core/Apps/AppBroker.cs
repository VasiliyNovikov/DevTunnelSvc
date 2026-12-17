using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Apps;

internal delegate Task TransferApprovals(AppGrant[] grants, CancellationToken ct);

internal sealed class AppBroker(ControlPipe address, Action<NamedPipeServerStream, int> verify,
    Func<AppOffer, CancellationToken, Task<ApprovedApp>> approve, Action<string> report)
{
    internal const int Capacity = 32;
    private readonly ConcurrentDictionary<Guid, ApprovedApp> apps = new();
    private Task review = Task.CompletedTask;
    private Task<TransferApprovals>? preparing;

    internal void Add(ApprovedApp app)
    {
        if (app.Grant.Id == Guid.Empty || !apps.TryAdd(app.Grant.Id, app))
            throw new InvalidDataException("Invalid or duplicate app approval.");
    }

    internal async Task RunAsync(NamedPipeServerStream listener, string version,
        Func<CancellationToken, Task<TransferApprovals>> prepare, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await AcceptAsync(listener, ct))
                {
                    if (await TryUpgradeAsync(ct)) return;
                    continue;
                }
                string? action;
                try { action = await DispatchAsync(listener, version, lifetime.Token); }
                catch (IOException ex) { report($"Approval request closed: {AppLog.ErrorCode(ex)}"); continue; }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { report("Approval request timed out."); continue; }
                finally { listener.Disconnect(); }
                if (action == "logout") return;
                if (action == "upgrade")
                {
                    report("Verifying app helper update.");
                    preparing = prepare(lifetime.Token);
                }
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            if (preparing is not null) await ((Task)preparing).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await review;
            await CloseAppsAsync();
        }
    }

    internal Task CloseAppsAsync() => Task.WhenAll(apps.Keys.Select(RemoveAsync));

    private async Task<bool> AcceptAsync(NamedPipeServerStream listener, CancellationToken ct)
    {
        // Continue to honor revocation and logout while the replacement is being downloaded.
        if (preparing is null) { await address.AcceptAsync(listener, ct); return true; }
        if (preparing.IsCompleted) return false;
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var connected = address.AcceptAsync(listener, waiting.Token);
        if (await Task.WhenAny(connected, preparing) == preparing) await waiting.CancelAsync();
        try { await connected; return true; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    private async Task<string?> DispatchAsync(NamedPipeServerStream client, string version, CancellationToken ct)
    {
        // Once ready, this request finishes before we can snapshot approvals for a successor.
        await ControlServer.WriteReplyAsync(client, new(Success: true, "ready"), ct);
        Reply reply;
        try
        {
            var request = await ControlServer.ReadRequestAsync(client, ct);
            request.RequireCompatible();
            var caller = request.ServicePid ?? throw new InvalidDataException("Missing caller.");
            verify(client, caller);
            reply = new(Success: true, await ExecuteAsync(request, version, pipe => verify(pipe, caller), ct));
        }
        catch (Exception ex) when (AppEndpoint.IsSessionError(ex) || ex is OperationCanceledException or JsonException)
        {
            report($"Approval request failed: {AppLog.ErrorCode(ex)}");
            reply = new(Success: false, "Session helper refused the request. Check the mapping or retry after the pending operation.");
        }
        await ControlServer.WriteReplyAsync(client, reply, ct);
        return reply.Success ? reply.Message : null;
    }

    private async Task<string> ExecuteAsync(Request request, string version, Action<NamedPipeServerStream> check, CancellationToken ct)
    {
        var ticket = Guid.NewGuid().ToString("N");
        var channel = address.Child("-" + ticket);
        switch (request.Command)
        {
            case "logout": return "logout";
            case "version": return CheckVersion(request.Server, version);
            case "review" or "review-ssh":
                RequireReviewAvailable();
                review = ReviewAsync(channel, check, request.Command == "review-ssh", ct);
                return ticket;
            case "attach" or "attach-ssh":
                if (Find(request) is not { } app) return "expired";
                if (preparing is not null) return "updating";
                app.Attach(channel, check, report);
                return ticket;
            case "revoke" or "revoke-ssh":
                if (Find(request) is { } item) await RemoveAsync(item.Grant.Id);
                return "revoked";
            default: throw new InvalidDataException("Unknown approval request.");
        }
    }

    private string CheckVersion(string? client, string version)
    {
        if (!Version.TryParse(client, out _) || !ReleaseUpdate.IsNewer(version, "v" + client)) return "current";
        if (preparing is not null) return "updating";
        if (!review.IsCompleted || apps.Values.Any(app => app.Attached)) return "busy";
        return "upgrade";
    }

    private void RequireReviewAvailable()
    {
        if (!review.IsCompleted || apps.Count >= Capacity || preparing is not null)
            throw new InvalidOperationException("App review unavailable.");
    }

    private ApprovedApp? Find(Request request)
    {
        if (!apps.TryGetValue(request.ApprovalId ?? Guid.Empty, out var result)) return null;
        var offer = result.Grant.Offer;
        var server = request.Command is "attach-ssh" or "revoke-ssh";
        return offer.IsSshServer == server && offer.Tunnel == request.Tunnel &&
            offer.TunnelPort == request.TunnelPort && offer.LocalPort == request.LocalPort
            ? result : throw new InvalidDataException("Approval is for a different mapping.");
    }

    private async Task RemoveAsync(Guid id)
    {
        if (apps.TryRemove(id, out var app)) await app.DisposeAsync();
    }

    private async Task ReviewAsync(ControlPipe invitation, Action<NamedPipeServerStream> check, bool server, CancellationToken ct)
    {
        try
        {
            using var pipe = await ApprovedApp.ConnectAsync(invitation, check, ct);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            var offer = await Control.ReadAsync(pipe, AppOfferJson.Default.AppOffer, deadline.Token);
            ApprovedApp approved;
            try
            {
                offer.Validate();
                if (offer.IsSshServer != server) throw new InvalidDataException("Wrong SSH approval type.");
                approved = await approve(offer, deadline.Token);
            }
            catch (Exception ex) when (AppEndpoint.IsSessionError(ex) || ex is OperationCanceledException)
            {
                await ControlServer.WriteReplyAsync(pipe, new(Success: false, ex.Message), ct);
                return;
            }
            await PublishAsync(pipe, approved, ct);
        }
        catch (OperationCanceledException) { report("App review cancelled."); }
        catch (Exception ex) when (AppEndpoint.IsSessionError(ex) || ex is JsonException)
        { report($"App review failed: {AppLog.ErrorCode(ex)}"); }
    }

    private async Task PublishAsync(Stream pipe, ApprovedApp approved, CancellationToken ct)
    {
        try { Add(approved); }
        catch { await approved.DisposeAsync(); throw; }
        var id = approved.Grant.Id;
        var committed = false;
        try
        {
            await ControlServer.WriteReplyAsync(pipe, new(Success: true, id.ToString("N")), ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(80));
            var receipt = new byte[1];
            await pipe.ReadExactlyAsync(receipt, limit.Token);
            committed = receipt[0] == 1;
            if (committed) await ControlServer.WriteReplyAsync(pipe, new(Success: true, "published"), ct);
        }
        finally
        {
            if (!committed) await RemoveAsync(id);
        }
    }

    private async Task<bool> TryUpgradeAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var upgrade = await preparing!;
            await upgrade([.. apps.Values.Select(app => app.Grant)], deadline.Token);
            return true;
        }
        catch (Exception ex) when (AppEndpoint.IsSessionError(ex) || ex is HttpRequestException or OperationCanceledException or JsonException or BadImageFormatException)
        {
            report($"Helper update failed; keeping current approvals: {AppLog.ErrorCode(ex)}");
            return false;
        }
        finally { preparing = null; }
    }
}
