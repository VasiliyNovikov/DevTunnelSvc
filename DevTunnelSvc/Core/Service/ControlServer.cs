using System.IO.Pipes;
using System.Text.Json;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Service;

internal static class ControlServer
{
    public static async Task RunAsync(ControlPipe endpoint, Func<Request, CancellationToken, Task<string>> execute, TextWriter log, Action<string> writeEvent, CancellationToken ct)
    {
        await using var connections = new Connections(endpoint, execute, writeEvent, ct);
        writeEvent("Control pipe ready.");
        var stopping = false;
        while (!stopping && !ct.IsCancellationRequested)
        {
            var pipe = connections.Listener;
            var accepted = false;
            try
            {
                await endpoint.AcceptAsync(pipe, ct);
                accepted = true;
                var request = await ReadRequestAsync(pipe, ct);
                if (request.Command == ViewerCommand.Name)
                {
                    await connections.StartViewerAsync(request);
                    continue;
                }
                var reply = await ExecuteAsync(request, execute, ct);
                // Shutdown has already closed the mappings. A lost reply must not reopen the control loop.
                stopping = reply.Success && request.Command is "shutdown" or "shutdown-for-update" or AutoUpdates.Shutdown;
                await WriteReplyAsync(pipe, reply, ct, Control.ReplyLimit(request));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or JsonException)
            {
                // A client may have connected and left before accept. Disconnect rejects this state.
                if (!accepted) connections.TakeListener().Dispose();
                var message = $"Control connection failed: {AppLog.ErrorCode(ex)}";
                writeEvent(message);
                log.WriteLine(message);
            }
            finally { if (accepted && pipe == connections.Listener) pipe.Disconnect(); }
        }
    }

    private sealed class Connections(ControlPipe endpoint, Func<Request, CancellationToken, Task<string>> execute,
        Action<string> report, CancellationToken ct) : IAsyncDisposable
    {
        private const int MaxSetups = 16;
        private const int Capacity = MaxSetups + 2; // Listener plus a spare to replace an abandoned instance.
        private readonly CancellationTokenSource stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        private readonly List<Task> setups = [];
        internal NamedPipeServerStream Listener { get; private set; } = endpoint.Listen(Capacity);

        internal NamedPipeServerStream TakeListener()
        {
            // Create the successor while we still own the pipe name.
            var previous = Listener;
            Listener = endpoint.Listen(Capacity, successor: true);
            return previous;
        }

        internal Task StartViewerAsync(Request request)
        {
            setups.RemoveAll(task => task.IsCompletedSuccessfully);
            if (setups.Count >= MaxSetups)
                return WriteReplyAsync(Listener, new(Success: false, "Too many pending viewer requests."), stopping.Token);

            setups.Add(ReplyToViewerAsync(TakeListener(), request));
            return Task.CompletedTask;
        }

        private async Task ReplyToViewerAsync(NamedPipeServerStream client, Request request)
        {
            using (client)
            using (var tab = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token))
            {
                var disconnected = ObserveCloseAsync(client, tab);
                try
                {
                    // Begin under the serialized dispatcher, but don't wait there for the relay.
                    var reply = await ExecuteAsync(request, execute, tab.Token);
                    await WriteReplyAsync(client, reply, tab.Token, Control.ReplyLimit(request));
                }
                catch (OperationCanceledException) when (tab.IsCancellationRequested) { /* Tab or service closed. */ }
                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                {
                    report($"Viewer connection closed: {AppLog.ErrorCode(ex)}");
                }
                finally
                {
                    await tab.CancelAsync();
                    await disconnected;
                }
            }
        }

        private static async Task ObserveCloseAsync(Stream client, CancellationTokenSource tab)
        {
            // The request is complete. EOF, a pipe error or unexpected extra input abandons this one operation.
            try { await client.ReadExactlyAsync(new byte[1], tab.Token); }
            catch (OperationCanceledException) when (tab.IsCancellationRequested) { return; }
            catch (IOException) { /* Peer disconnected. */ }
            await tab.CancelAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Listener.Dispose();
            await stopping.CancelAsync();
            try { await Task.WhenAll(setups); }
            finally { stopping.Dispose(); }
        }
    }

    internal static async Task<Request> ReadRequestAsync(Stream pipe, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        return await Control.ReadAsync(pipe, ControlJson.Default.Request, deadline.Token);
    }

    private static async Task<Reply> ExecuteAsync(Request request, Func<Request, CancellationToken, Task<string>> execute, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        try { return new(Success: true, await execute(request, deadline.Token)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(Success: false, "Tunnel operation timed out."); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Return actionable errors at the IPC boundary, never serialize exceptions or request credentials.
            return new(Success: false, ErrorMessage(ex));
        }
    }

    internal static async Task WriteReplyAsync(Stream pipe, Reply reply, CancellationToken ct, int maxFrame = Control.MaxFrame)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await Control.WriteReplyAsync(pipe, reply, timeout.Token, maxFrame);
    }

    internal static string ErrorMessage(Exception error) => error is HttpRequestException http and not RelayRequestException
        ? $"HTTP request failed ({http.StatusCode})." : error.Message;
}
