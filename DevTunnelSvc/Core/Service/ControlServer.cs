using System.IO.Pipes;
using System.Text.Json;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Service;

internal static class ControlServer
{
    public static async Task RunAsync(ControlPipe endpoint, Func<Request, CancellationToken, Task<string>> execute, TextWriter log, Action<string> writeEvent, CancellationToken ct)
    {
        using var pipe = endpoint.Listen();
        writeEvent("Control pipe ready.");
        var stopping = false;
        while (!stopping && !ct.IsCancellationRequested)
        {
            var accepted = false;
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                accepted = true;
                var request = await ReadRequestAsync(pipe, ct);
                var reply = await ExecuteAsync(request, execute, ct);
                // Shutdown has already closed the mappings. A lost reply must not reopen the control loop.
                stopping = reply.Success && request.Command is "shutdown" or "shutdown-for-update" or AutoUpdates.Shutdown;
                await WriteReplyAsync(pipe, reply, ct, Control.ReplyLimit(request));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or JsonException)
            {
                var message = $"Control connection failed: {AppLog.ErrorCode(ex)}";
                writeEvent(message);
                log.WriteLine(message);
            }
            finally { if (accepted) pipe.Disconnect(); }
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
