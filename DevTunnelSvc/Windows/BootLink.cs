namespace DevTunnelSvc.Platform;

// The launcher can only request shutdown. Closing its handle (including a crash)
// also cancels the worker. Credentials, mapping requests and replies never use this pipe.
internal static class BootLink
{
    private const byte Ready = 1, Stop = 2, Finished = 3;

    internal static Task ExpectReadyAsync(Stream pipe, CancellationToken ct) => ExpectAsync(pipe, Ready, ct);

    private static async Task ExpectAsync(Stream pipe, byte expected, CancellationToken ct)
    {
        var signal = new byte[1];
        await pipe.ReadExactlyAsync(signal, ct);
        if (signal[0] != expected) throw new InvalidDataException("Invalid Windows Service lifecycle signal.");
    }

    internal static async Task SuperviseAsync(Stream pipe, CancellationToken stopping)
    {
        var finished = ExpectAsync(pipe, Finished, CancellationToken.None);
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = stopping.Register(() => stop.TrySetResult());
        if (await Task.WhenAny(finished, stop.Task) != finished)
        {
            await pipe.WriteAsync(new byte[] { Stop }, CancellationToken.None);
            await finished.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        }
        else await finished;
    }

    internal static async Task RunAsync(Stream pipe, Func<CancellationToken, Task> run, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var service = run(lifetime.Token);
        try
        {
            if (service.IsCompleted)
            {
                await service;
                throw new InvalidOperationException("The tunnel worker ended before it was ready.");
            }
            await pipe.WriteAsync(new byte[] { Ready }, ct);
            var stop = ExpectAsync(pipe, Stop, lifetime.Token);
            if (await Task.WhenAny(service, stop) == stop) await stop;
            await lifetime.CancelAsync();
            try { await stop; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
        finally { await lifetime.CancelAsync(); await service; }
        await pipe.WriteAsync(new byte[] { Finished }, ct);
    }
}
