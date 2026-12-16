using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Platform;

internal sealed class AppBrokerUpdate(string root, ReleaseUpdate releases, int session)
{
    internal async Task<TransferApprovals> PrepareAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        // The client only signals an update. Never take an image path, URL, digest or release tag from it.
        var current = CliApplication.Version;
        var release = await releases.FindNewerAsync(current, limit.Token)
            ?? throw new InvalidDataException("A newer stable helper release is not available.");
        var path = await StageAsync(release, limit.Token);
        return (grants, token) => LaunchAsync(path, release.TagName[1..], grants, token);
    }

    private async Task<string> StageAsync(ReleaseInfo release, CancellationToken ct)
    {
        var directory = Path.Combine(root, release.TagName);
        var image = Path.Combine(directory, "devtunnelsvc.exe");
        var stage = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        var payload = Path.Combine(stage, "devtunnelsvc.exe");
        try
        {
            await releases.DownloadImageAsync(release, payload, createNew: true, ct);
            if (File.Exists(image)) await CheckCachedImageAsync(image, payload, ct);
            else Directory.Move(stage, directory);
            return image;
        }
        finally
        {
            if (Directory.Exists(stage)) { File.Delete(payload); Directory.Delete(stage); }
        }
    }

    private static async Task CheckCachedImageAsync(string path, string payload, CancellationToken ct)
    {
        using var cached = ApprovedImage.Pin(path);
        using var verified = File.OpenRead(payload);
        var expected = Convert.ToHexString(await SHA256.HashDataAsync(verified, ct));
        if (await cached.DigestAsync(ct) != expected) throw new InvalidDataException("Cached helper does not match the release.");
    }

    private async Task LaunchAsync(string path, string version, AppGrant[] grants, CancellationToken ct)
    {
        using var image = ApprovedImage.Pin(path);
        if (ManagedInstance.ImageVersion(path) != version || !WindowsBundle.IsPublished(path))
            throw new InvalidDataException("The staged helper did not match the verified release.");
        var ticket = Guid.NewGuid();
        using var pipe = ApprovalPipes.ForTransfer(ticket, session).Listen();
        var info = new ProcessStartInfo(path, (string[])[WindowsAppBroker.Command, Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            ticket.ToString("N")])
        { CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(path)! };
        using var child = Process.Start(info) ?? throw new IOException("Cannot start the replacement app helper.");
        await pipe.WaitForConnectionAsync(ct);
        ApprovalPipes.VerifyClient(pipe, child.Id, session);
        await AppHandoff.SendAsync(pipe, version, grants, ct);
    }

    internal async Task AcceptAsync(string[] args, AppBroker broker, WindowsAppReview review)
    {
        if (args is not [WindowsAppBroker.Command, var parent, var id] || !Guid.TryParseExact(id, "N", out var ticket))
            throw new ArgumentException("Invalid app helper handoff.");
        var pid = int.Parse(parent, NumberStyles.None, CultureInfo.InvariantCulture);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var pipe = await AppElevation.OpenAsync(ApprovalPipes.ForTransfer(ticket, session), limit.Token);
        ApprovalPipes.VerifyPredecessor(pipe, pid);
        await AppHandoff.ReceiveAsync(pipe, CliApplication.Version, broker, review.AdoptAsync, limit.Token);
    }
}
