using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.RelayClient;

internal sealed class RelayRequestException(HttpStatusCode status) : HttpRequestException(status switch
{
    HttpStatusCode.Conflict => "Tunnel already exists or has an active host.",
    HttpStatusCode.NotFound => "Tunnel or hosted port not found.",
    HttpStatusCode.TooManyRequests => "Relay capacity reached. Try again later.",
    _ => $"Relay request failed ({(int)status})."
}, null, status);

internal sealed class RelayTransport(RelayServer server, RelayLogin login, HttpClient http, Action<string> writeEvent)
{
    internal RelayServer Server => server;
    internal RelayLogin Login => login;

    internal static HttpClient CreateClient() => CreateClient(new HttpClientHandler());

    internal static HttpClient CreateClient(HttpClientHandler handler)
    {
        // One transport can serve multiple registrations, but it must never carry credentials between them.
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        return new(handler) { MaxResponseContentBufferSize = 256 * 1024, Timeout = TimeSpan.FromSeconds(20) };
    }

    internal async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, CancellationToken ct, TunnelAllocation? allocation = null)
    {
        string? rejected = null;
        while (true)
        {
            var token = await login.TokenAsync(ct, rejected);
            using var request = new HttpRequestMessage(method, new Uri(server.Origin, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (allocation is not null) request.Content = JsonContent.Create(allocation, RelayJson.Default.TunnelAllocation);
            var response = await http.SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return response;
            var status = response.StatusCode;
            response.Dispose();
            rejected = RetryAfterRestart(status, token, rejected);
        }
    }

    internal async Task ChangeAsync(HttpMethod method, string path, CancellationToken ct)
    {
        using var response = await SendAsync(method, path, ct);
    }

    internal async Task<WebSocket> OpenAsync(string path, CancellationToken ct)
    {
        var endpoint = new UriBuilder(new Uri(server.Origin, path)) { Scheme = "wss" }.Uri;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RelayApi.HandshakeTimeout);
        string? rejected = null;
        while (true)
        {
            var token = await login.TokenAsync(timeout.Token, rejected);
            var socket = new ClientWebSocket();
            try
            {
                socket.Options.CollectHttpResponseDetails = true;
                socket.Options.KeepAliveInterval = socket.Options.KeepAliveTimeout = RelayApi.Heartbeat;
                socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
                await socket.ConnectAsync(endpoint, http, timeout.Token);
                return socket;
            }
            catch (WebSocketException) when (socket.HttpStatusCode != 0)
            {
                var status = socket.HttpStatusCode;
                socket.Dispose();
                rejected = RetryAfterRestart(status, token, rejected);
            }
            catch { socket.Dispose(); throw; }
        }
    }

    // A server restart forgets all tokens. Retry only a rejected (never executed) operation, once.
    private static string RetryAfterRestart(HttpStatusCode status, string token, string? rejected) =>
        status == HttpStatusCode.Unauthorized && rejected is null ? token : throw new RelayRequestException(status);

    internal async Task MonitorAsync(CancellationTokenSource lifetime, params Task[] operations)
    {
        Task[] work = [.. operations, login.RenewWhileConnectedAsync(lifetime.Token)];
        await Task.WhenAny(work);
        await lifetime.CancelAsync();
        try { await Task.WhenAll(work); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsConnectionError(ex)) { Report(ex); }
    }

    internal static bool IsConnectionError(Exception ex) =>
        RelayWire.IsStreamEnd(ex) || ex is HttpRequestException or InvalidOperationException or JsonException or UnauthorizedAccessException;

    internal void Report(Exception ex) => writeEvent($"WebSocket relay connection ended: {AppLog.ErrorCode(ex)}");
}
