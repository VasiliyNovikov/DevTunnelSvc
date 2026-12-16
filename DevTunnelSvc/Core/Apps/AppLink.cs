using System.IO.Pipes;
using DevTunnelSvc.Service;

namespace DevTunnelSvc.Apps;

// The ordinary worker forwards opaque SSH bytes. Only the approved helper authenticates and starts apps.
internal sealed class AppLink(NamedPipeClientStream control, ControlPipe name, string fingerprint) : IAppEndpoint
{
    private readonly SemaphoreSlim writing = new(1, 1);
    public string Fingerprint => fingerprint;
    public Task Ended { get; } = ObserveAsync(control);

    private static async Task ObserveAsync(Stream control)
    {
        try { await control.ReadExactlyAsync(new byte[1]); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        { /* Any end of the control stream invalidates this attachment. */ }
    }

    public async Task ServeAsync(Stream client, CancellationToken ct)
    {
        var channel = Guid.NewGuid();
        await writing.WaitAsync(ct);
        try { await control.WriteAsync(channel.ToByteArray(), ct); }
        finally { writing.Release(); }
        using var ssh = await AppElevation.OpenAsync(name.Child("-" + channel.ToString("N")), ct);
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task[] copies = [client.CopyToAsync(ssh, ending.Token), ssh.CopyToAsync(client, ending.Token)];
        await Task.WhenAny(copies);
        await ending.CancelAsync();
        await Task.WhenAll(copies).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public async ValueTask DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            // Wait for the helper to stop this worker's terminals before a replacement tries to attach.
            if (!Ended.IsCompleted) await control.WriteAsync(Guid.Empty.ToByteArray(), deadline.Token);
            await Ended.WaitAsync(deadline.Token);
        }
        catch (IOException) { /* The helper has already disconnected. */ }
        finally { control.Dispose(); writing.Dispose(); }
    }
}
