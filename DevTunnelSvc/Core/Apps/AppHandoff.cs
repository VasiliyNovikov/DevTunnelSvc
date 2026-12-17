using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Apps;

// This protocol runs only between the two verified administrator processes, never on the user's control pipe.
internal static class AppHandoff
{
    internal static async Task SendAsync(Stream pipe, string target, AppGrant[] grants, CancellationToken ct)
    {
        var header = new ApprovalTransfer(AppOffer.CurrentVersion, target, grants.Length);
        await Control.WriteAsync(pipe, header, AppOfferJson.Default.ApprovalTransfer, ct);
        foreach (var grant in grants)
            await Control.WriteAsync(pipe, grant, AppOfferJson.Default.AppGrant, ct);
        if (await Control.ReadReplyAsync(pipe, ct) != "ready")
            throw new InvalidDataException("The replacement helper was not ready.");
        await pipe.WriteAsync(new byte[] { 1 }, ct);
    }

    internal static async Task ReceiveAsync(Stream pipe, string version, AppBroker broker,
        Func<AppGrant, CancellationToken, Task<ApprovedApp>> adopt, CancellationToken ct)
    {
        var header = await Control.ReadAsync(pipe, AppOfferJson.Default.ApprovalTransfer, ct);
        if (header.Protocol != AppOffer.CurrentVersion || header.Target != version || header.Count is < 0 or > AppBroker.Capacity)
            throw new InvalidDataException("Invalid approval handoff.");
        try
        {
            for (var i = 0; i < header.Count; i++)
            {
                var grant = await Control.ReadAsync(pipe, AppOfferJson.Default.AppGrant, ct);
                if (UpdateMigrations.RetiresTunnel(grant.Offer.Tunnel)) continue;
                var app = await adopt(grant, ct);
                try { broker.Add(app); }
                catch { await app.DisposeAsync(); throw; }
            }
            await ControlServer.WriteReplyAsync(pipe, new(Success: true, "ready"), ct);
            var start = new byte[1];
            await pipe.ReadExactlyAsync(start, ct);
            if (start[0] != 1) throw new InvalidDataException("The helper update was not committed.");
        }
        catch { await broker.CloseAppsAsync(); throw; }
    }
}
