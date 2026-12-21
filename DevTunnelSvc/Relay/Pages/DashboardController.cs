using DevTunnelSvc.Protocol;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;

namespace DevTunnelSvc.Relay.Pages;

[AutoValidateAntiforgeryToken]
public abstract class AccountController : ControllerBase
{
    internal long? Account => BrowserLogin.AccountId(User);
    internal BrowserSites Sites => HttpContext.RequestServices.GetRequiredService<BrowserSites>();
    internal BrowserProfiles Profiles => HttpContext.RequestServices.GetRequiredService<BrowserProfiles>();

    internal long RequireOwner()
    {
        Sites.RequireDashboard(Request);
        return Account ?? throw new RelayError(401, "Sign in first.");
    }

    internal ContentResult Screen(PortalPage page, RelayError? error = null, IEnumerable<Guid>? keys = null)
    {
        var result = WebDocument.Portal(HttpContext, page with { User = User.Identity?.Name, Error = error?.Message }, keys);
        result.StatusCode = error?.Status;
        return result;
    }
}

public sealed class DashboardController(TunnelRegistry registry) : AccountController
{
    [HttpGet("/")]
    public IActionResult Index(string? handler)
    {
        if (handler == "Catalog") return Account is long user
            ? new JsonResult(registry.List(user), RelayJson.Default.Options) : Unauthorized();
        return Account is null ? Screen(new("welcome")) : Dashboard();
    }

    private ContentResult Dashboard(RelayError? error = null) => Screen(new("dashboard")
    {
        Terminal = Sites.Terminal is not null,
        Preview = Sites.Preview is not null,
        Command = $"devtunnelsvc server add azure https://{Request.Host}"
    }, error);

    [HttpPost("/")]
    public IActionResult Change([FromQuery] string handler, [FromForm] string? name)
    {
        if (Account is not long user) return Unauthorized();
        try
        {
            switch (handler)
            {
                case "Create": registry.Allocate(user, name, ensure: false); break;
                case "Delete" when name is not null: registry.Delete(user, name); break;
                case "Logout": return SignOut(new AuthenticationProperties { RedirectUri = "/" }, CookieAuthenticationDefaults.AuthenticationScheme);
                default: return BadRequest();
            }
            return Redirect("/");
        }
        catch (RelayError error) { return Dashboard(error); }
    }
}
