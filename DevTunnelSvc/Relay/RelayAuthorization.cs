using System.Net.Http.Headers;
using System.Text.Json;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Relay;

internal static class RelayAuthorization
{
    internal static async Task<IResult> ExchangeAsync(HttpContext context, RelayRenewal? renewal,
        GitHubIdentity identity, RelaySessions sessions, CancellationToken ct)
    {
        if (Bearer(context) is not { } token) return Results.Unauthorized();
        try
        {
            var user = await identity.VerifyAsync(token, ct);
            if (user is null) return Results.Unauthorized();
            var access = sessions.Issue(user.Id, renewal?.PreviousToken);
            return access is null ? Results.StatusCode(StatusCodes.Status429TooManyRequests) :
                Results.Json(access with { Login = user.Login }, RelayJson.Default.RelayAccess);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            return Results.StatusCode(StatusCodes.Status502BadGateway);
        }
    }

    private static string? Bearer(HttpContext context) =>
        AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header) &&
        header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && header.Parameter is { Length: > 0 and <= 4096 }
            ? header.Parameter : null;

    internal static ValueTask<object?> AuthorizeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        var sessions = context.RequestServices.GetRequiredService<RelaySessions>();
        var session = sessions.Find(Bearer(context));
        if (session is null) return ValueTask.FromResult<object?>(Results.Unauthorized());
        context.RequestServices.GetRequiredService<GitHubAllowlist>().Require(session.User);
        context.Features.Set(session);
        return next(invocation);
    }

    internal static RelaySession Session(this HttpContext context) => context.Features.Get<RelaySession>() ??
        throw new InvalidOperationException("A relay session is required.");
}
