using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Service;

namespace DevTunnelSvc.RelayClient;

internal sealed class RelayLogin(RelayServer server, SessionCredential credential, HttpClient http, TimeProvider clock, Action<string> writeEvent) : IDisposable
{
    private readonly SemaphoreSlim changes = new(1, 1);
    private string? token;
    private volatile string? account;
    private DateTimeOffset renewAt, expires;

    internal bool SignedIn => credential.IsSignedIn;
    internal string? Account => account;
    internal Guid? SignInId
    {
        get
        {
            // The original grant for an existing registration has no separate generation yet.
            var id = credential.SignInId;
            return id == Guid.Empty ? server.Registration : id;
        }
    }

    internal async Task ReplaceAsync(GitHubCredential? signIn, CancellationToken ct)
    {
        await changes.WaitAsync(ct);
        try
        {
            signIn?.Validate();
            var access = signIn is null ? null : await ExchangeAsync(signIn.AccessToken, null, ct);
            await credential.ReplaceAsync(signIn, ct);
            token = null;
            account = null;
            if (access is not null) Remember(access);
        }
        finally { changes.Release(); }
    }

    internal async Task<string> TokenAsync(CancellationToken ct, string? rejected = null)
    {
        await changes.WaitAsync(ct);
        try
        {
            if (token is not null && rejected != token && clock.GetUtcNow() < renewAt) return token;
            if (!SignedIn) throw LoginRequired();
            return await RenewAsync(rejected is not null, ct);
        }
        finally { changes.Release(); }
    }

    private async Task<string> RenewAsync(bool rejected, CancellationToken ct)
    {
        try
        {
            var github = await credential.RequireTokenAsync(ct);
            ct.ThrowIfCancellationRequested();
            // A rotation invalidates the old bearer for every lease on this registration.
            // Finish the bounded exchange before letting an individual tab or mapping stop waiting.
            var renewed = Remember(await ExchangeAsync(github, token, token is null ? ct : CancellationToken.None));
            ct.ThrowIfCancellationRequested();
            return renewed;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is TaskCanceledException or
            HttpRequestException { StatusCode: null or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError })
        {
            // A temporary outage must not cut active streams early or start a retry on every TCP connection.
            var now = clock.GetUtcNow();
            if (token is null || rejected || now >= expires) throw;
            writeEvent($"Relay renewal deferred: {AppLog.ErrorCode(ex)}");
            renewAt = now.AddSeconds(30) < expires ? now.AddSeconds(30) : expires;
            return token;
        }
    }

    internal async Task RenewWhileConnectedAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock);
        while (await timer.WaitForNextTickAsync(ct)) await TokenAsync(ct);
    }

    private string Remember(RelayAccess access)
    {
        expires = clock.GetUtcNow().AddSeconds(access.ExpiresIn);
        renewAt = expires.AddSeconds(-access.ExpiresIn / 5);
        account = access.Login;
        return token = access.Token;
    }

    private async Task<RelayAccess> ExchangeAsync(string github, string? previous, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(server.Origin, RelayApi.Exchange));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", github);
        request.Content = JsonContent.Create(new RelayRenewal(previous), RelayJson.Default.RelayRenewal);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw LoginRequired();
        if (!response.IsSuccessStatusCode) throw new RelayRequestException(response.StatusCode);
        var access = await response.Content.ReadFromJsonAsync(RelayJson.Default.RelayAccess, ct);
        if (access is not { Token.Length: 64, ExpiresIn: > 0 and <= RelayApi.TokenLifetimeSeconds } || !access.Token.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid relay authentication response.");
        if (access.Login is { } login && (login.Length is 0 or > 100 || login.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))))
            throw new InvalidDataException("Invalid relay account name.");
        return access;
    }

    private InvalidOperationException LoginRequired() =>
        new($"Relay sign-in required. Run 'login --server {server.Name}'.");

    public void Dispose()
    {
        credential.Dispose();
        changes.Dispose();
    }
}
