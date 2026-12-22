using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using DevTunnelSvc.Protocol;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace DevTunnelSvc.Relay;

internal sealed record ViewerTarget(string Protocol, string Address, string? Username = null, Guid KeyId = default);

internal sealed class ViewerGrant(BrowserRoute route, ViewerTarget target, BrowserLoginTicket login, DateTimeOffset deadline) : IDisposable
{
    private readonly RelayLifetime lifetime = new();
    internal BrowserRoute Route { get; } = route;
    internal ViewerTarget Target { get; } = target;
    internal BrowserLoginTicket Login { get; } = login;
    internal DateTimeOffset Deadline { get; set; } = deadline;
    internal Guid Id { get; } = Guid.NewGuid();
    internal string Cookie => "__Host-view-" + Id.ToString("N");
    internal string? Proof { get; set; }
    internal bool Desktop { get; init; }
    internal CancellationToken Ended => lifetime.Ended;
    internal string? HostFingerprint { get; set; }
    public void Dispose() => lifetime.Dispose();
}

internal sealed class BrowserAccess(BrowserSites sites, BrowserProfiles profiles, GitHubAllowlist allowed, TunnelRegistry registry, TimeProvider clock)
    : IDisposable
{
    private const string LoginClaim = "relay-session";
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, ViewerGrant> viewers = [];

    internal void SignIn(CookieSigningInContext context)
    {
        if (!sites.Enabled) return;
        var user = BrowserLogin.AccountId(context.Principal) ?? throw RelayError.Missing();
        var login = new BrowserLoginTicket(Guid.NewGuid(), context.Properties.ExpiresUtc ?? throw RelayError.Missing());
        profiles.Update(user, profile =>
        {
            var valid = profile.Logins.Where(l => l.Expires > clock.GetUtcNow()).ToArray();
            if (valid.Length >= 32) throw RelayError.Full();
            return profile with { Logins = [.. valid, login] };
        });
        ((ClaimsIdentity)context.Principal!.Identity!).AddClaim(new(LoginClaim, login.Id.ToString("N")));
    }

    private static Guid LoginId(ClaimsPrincipal? principal) =>
        Guid.TryParseExact(principal?.FindFirstValue(LoginClaim), "N", out var id) ? id : Guid.Empty;

    internal bool IsCurrent(long user, ClaimsPrincipal? principal) => !sites.Enabled ||
        profiles.Read(user).Logins.Any(l => l.Id == LoginId(principal) && l.Expires > clock.GetUtcNow());

    internal void SignOut(ClaimsPrincipal? principal)
    {
        var id = LoginId(principal);
        if (!sites.Enabled || id == Guid.Empty || BrowserLogin.AccountId(principal) is not long user) return;
        profiles.Update(user, profile => profile with { Logins = [.. profile.Logins.Where(l => l.Id != id)] });
        Remove(v => v.Login.Id == id);
    }

    internal Guid Issue(ClaimsPrincipal principal, string tunnel, int port, ViewerTarget target) =>
        Issue(principal, tunnel, port, target, desktop: false).Id;

    internal string LaunchSite(ClaimsPrincipal principal, Guid code)
    {
        lock (gate)
        {
            if (!viewers.TryGetValue(code, out var grant) || grant.Proof is not null || Expired(grant) ||
                grant.Login.Id != LoginId(principal)) throw RelayError.Missing();
            return sites.Site(grant.Target.Protocol);
        }
    }

    internal DesktopTicket IssueDesktop(ClaimsPrincipal principal, string tunnel, int port, ViewerTarget target)
    {
        var grant = Issue(principal, tunnel, port, target, desktop: true);
        return new(grant.Id, grant.Proof!);
    }

    private ViewerGrant Issue(ClaimsPrincipal principal, string tunnel, int port, ViewerTarget target, bool desktop)
    {
        var user = BrowserLogin.AccountId(principal) ?? throw RelayError.Missing();
        allowed.Require(user);
        sites.Site(target.Protocol);
        Expire();
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var profile = profiles.Read(user);
            var login = Array.Find(profile.Logins, l => l.Id == LoginId(principal) && l.Expires > now)
                ?? throw new RelayError(401, "Sign in again.");
            if (target.Protocol == "ssh") profile.Key(target.KeyId);
            if (viewers.Count >= 512 || viewers.Values.Count(v => v.Route.User == user) >= 16) throw RelayError.Full();
            var grant = new ViewerGrant(registry.Capture(user, tunnel, port), target, login, now.AddMinutes(1))
            {
                HostFingerprint = profile.Fingerprint(tunnel, port),
                Desktop = desktop,
                Proof = desktop ? RandomNumberGenerator.GetHexString(64) : null
            };
            viewers.Add(grant.Id, grant);
            return grant;
        }
    }

    // The POST transfers a one-use launch code to the viewer. The
    // subsequent socket URL contains only an ID, never its required HttpOnly proof.
    internal ViewerGrant Redeem(HttpContext context, Guid id)
    {
        lock (gate)
        {
            var grant = Require(id, context, sites.Dashboard);
            if (grant.Proof is not null) throw RelayError.Missing();
            grant.Proof = RandomNumberGenerator.GetHexString(64);
            context.Response.Cookies.Append(grant.Cookie, grant.Proof, new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Strict,
                Path = "/",
                MaxAge = TimeSpan.FromMinutes(1)
            });
            return grant;
        }
    }

    internal ViewerGrant Activate(HttpContext context, Guid id)
    {
        lock (gate)
        {
            var request = context.Request;
            var grant = request.Headers.Authorization.Count == 0 ? Require(id, context, request.Host.Host) : RequireDesktop(id, context);
            if (grant.Proof is not { Length: 64 } proof || (!grant.Desktop && request.Cookies[grant.Cookie] != proof))
                throw RelayError.Missing();
            grant.Proof = "";
            grant.Deadline = grant.Login.Expires;
            return grant;
        }
    }

    // The signed-in dashboard already approved this viewer. Only the native
    // client can present its single-use proof; the dashboard cookie stays in WebView2.
    private ViewerGrant RequireDesktop(Guid id, HttpContext context)
    {
        sites.RequireDashboard(context.Request);
        if (context.Request.Headers.ContainsKey("Origin") || !viewers.TryGetValue(id, out var grant) ||
            !grant.Desktop || Expired(grant) || grant.Proof is not { Length: 64 } proof) throw RelayError.Missing();
        var header = context.Request.Headers.Authorization.ToString();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(header), Encoding.UTF8.GetBytes("Viewer " + proof)))
            throw RelayError.Missing();
        return grant;
    }

    private ViewerGrant Require(Guid id, HttpContext context, string? origin)
    {
        var request = context.Request;
        if (origin is null || request.Headers.Origin.ToString() != BrowserSites.Origin(request, origin))
            throw new RelayError(403, "Unexpected viewer origin.");
        if (!viewers.TryGetValue(id, out var grant) || grant.Desktop || Expired(grant) ||
            !sites.Site(grant.Target.Protocol).Equals(request.Host.Host, StringComparison.OrdinalIgnoreCase))
            throw RelayError.Missing();
        // When the login cookie is present by design, require the very same
        // login that launched this tab, not merely the same GitHub account.
        if (sites.IsDashboard(request) && LoginId(context.User) != grant.Login.Id) throw RelayError.Missing();
        return grant;
    }

    private bool Expired(ViewerGrant grant) => grant.Deadline <= clock.GetUtcNow() || grant.Login.Expires <= clock.GetUtcNow() ||
        grant.Route.Withdrawn.IsCancellationRequested || !allowed.Allows(grant.Route.User);

    internal void End(Guid id) => Remove(v => v.Id == id);
    internal void Revoke(long user, Guid key) => Remove(v => v.Route.User == user && v.Target.KeyId == key);
    internal void Forget(long user, string name, int port) =>
        Remove(v => v.Route.User == user && v.Route.Name == name && v.Route.Port == port && v.Target.Protocol == "ssh");
    internal void Expire() => Remove(Expired);
    public void Dispose() => Remove(_ => true);

    private void Remove(Predicate<ViewerGrant> match)
    {
        List<ViewerGrant>? removed = null;
        lock (gate)
        {
            foreach (var viewer in viewers.Values)
            {
                if (!match(viewer)) continue;
                viewers.Remove(viewer.Id);
                (removed ??= []).Add(viewer);
            }
        }
        if (removed is not null) foreach (var viewer in removed) viewer.Dispose();
    }
}
