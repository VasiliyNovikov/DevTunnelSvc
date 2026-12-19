using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DevTunnelSvc.Protocol;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;

namespace DevTunnelSvc.Relay;

internal sealed record GitHubUser(long Id, string Login);
internal sealed record GitHubApplication([property: JsonPropertyName("client_id")] string ClientId);
internal sealed record GitHubGrant(GitHubApplication? App, GitHubUser? User);
internal sealed record CheckRequest([property: JsonPropertyName("access_token")] string AccessToken)
{
    public override string ToString() => "[GitHub token check]";
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(GitHubGrant))]
[JsonSerializable(typeof(CheckRequest))]
internal sealed partial class IdentityJson : JsonSerializerContext;

internal sealed class GitHubAllowlist
{
    private readonly HashSet<long> users = [];
    private readonly bool unrestricted;

    internal GitHubAllowlist(string? value)
    {
        unrestricted = value?.Trim() == "*";
        if (unrestricted || value is null) return;
        foreach (var entry in value.Split(',', StringSplitOptions.TrimEntries))
        {
            if (!long.TryParse(entry, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            {
                // Never authorize a valid prefix of a malformed list.
                users.Clear();
                return;
            }
            users.Add(id);
        }
    }

    internal bool DeniesEveryone => !unrestricted && users.Count == 0;

    internal bool Allows(long user) => user > 0 && (unrestricted || users.Contains(user));

    internal void Require(long user)
    {
        if (!Allows(user))
            throw new RelayError(StatusCodes.Status403Forbidden, "This GitHub account is not allowed to use this relay.");
    }
}

internal sealed class BrowserLogin(GitHubIdentity identity, GitHubAllowlist allowed)
{
    internal const string Provider = "GitHub";

    internal void Configure(IServiceCollection services, HttpClient github, string secret)
    {
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "__Host-relay";
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.Cookie.HttpOnly = true;
                options.ExpireTimeSpan = TimeSpan.FromDays(7);
                // Background catalog polling must not keep an unattended browser signed in indefinitely.
                options.SlidingExpiration = false;
                options.Events.OnValidatePrincipal = ValidateCookieAsync;
                options.Events.OnSigningIn = context =>
                {
                    context.HttpContext.RequestServices.GetRequiredService<BrowserAccess>().SignIn(context);
                    return Task.CompletedTask;
                };
                options.Events.OnSigningOut = context =>
                {
                    context.HttpContext.RequestServices.GetRequiredService<BrowserAccess>().SignOut(context.HttpContext.User);
                    return Task.CompletedTask;
                };
                options.LoginPath = "/login";
            })
            .AddOAuth(Provider, options =>
            {
                options.ClientId = RelayApi.ClientId;
                options.ClientSecret = secret;
                options.AuthorizationEndpoint = "https://github.com/login/oauth/authorize";
                options.TokenEndpoint = "https://github.com/login/oauth/access_token";
                options.CallbackPath = "/auth/github/callback";
                options.UsePkce = true;
                options.Backchannel = github;
                options.Events.OnCreatingTicket = CreateTicketAsync;
                options.Events.OnRemoteFailure = FailedLoginAsync;
            });
    }

    internal static IResult Login() => Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, [Provider]);

    internal static long? AccountId(ClaimsPrincipal? principal) => long.TryParse(principal?.FindFirstValue(ClaimTypes.NameIdentifier),
        NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private async Task ValidateCookieAsync(CookieValidatePrincipalContext context)
    {
        if (AccountId(context.Principal) is long user && allowed.Allows(user) &&
            context.HttpContext.RequestServices.GetRequiredService<BrowserAccess>().IsCurrent(user, context.Principal)) return;
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(context.Scheme.Name);
    }

    private static Task FailedLoginAsync(RemoteFailureContext context)
    {
        context.HandleResponse();
        if (context.Failure is RelayError { Status: StatusCodes.Status403Forbidden } denied)
        {
            context.Response.StatusCode = denied.Status;
            return context.Response.WriteAsync(denied.Message);
        }
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return context.Response.WriteAsync("GitHub sign-in failed. Return to the relay and sign in again.");
    }

    private async Task CreateTicketAsync(OAuthCreatingTicketContext context)
    {
        var user = await identity.VerifyAsync(context.AccessToken!, context.HttpContext.RequestAborted)
            ?? throw new AuthenticationFailureException("GitHub authorization was rejected.");
        context.Properties.IsPersistent = true;
        context.Identity!.AddClaim(new(ClaimTypes.NameIdentifier, user.Id.ToString(CultureInfo.InvariantCulture)));
        context.Identity.AddClaim(new(ClaimTypes.Name, user.Login));
    }
}

internal sealed class GitHubIdentity(HttpClient github, string secret, GitHubAllowlist allowed)
{
    private static readonly Uri CheckToken = new($"https://api.github.com/applications/{RelayApi.ClientId}/token");

    internal async Task<GitHubUser?> VerifyAsync(string token, CancellationToken ct)
    {
        // /user alone also accepts tokens issued to other applications.
        using var request = new HttpRequestMessage(HttpMethod.Post, CheckToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{RelayApi.ClientId}:{secret}")));
        request.Content = JsonContent.Create(new CheckRequest(token), IdentityJson.Default.CheckRequest);
        using var response = await github.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var grant = await response.Content.ReadFromJsonAsync(IdentityJson.Default.GitHubGrant, ct);
        if (grant is not { App.ClientId: RelayApi.ClientId, User: { Id: > 0, Login.Length: > 0 } }) return null;
        allowed.Require(grant.User.Id);
        return grant.User;
    }
}
