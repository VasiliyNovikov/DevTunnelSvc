using DevTunnelSvc.Protocol;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace DevTunnelSvc.Relay.Pages;

public abstract class DashboardModel : PageModel
{
    internal long? Account => BrowserLogin.AccountId(User);
    internal BrowserSites Sites => HttpContext.RequestServices.GetRequiredService<BrowserSites>();
    internal BrowserProfiles Profiles => HttpContext.RequestServices.GetRequiredService<BrowserProfiles>();

    internal long RequireOwner()
    {
        Sites.RequireDashboard(Request);
        return Account ?? throw new RelayError(401, "Sign in first.");
    }

    internal void Display(RelayError error)
    {
        Response.StatusCode = error.Status;
        ModelState.AddModelError(string.Empty, error.Message);
    }
}

public sealed class IndexModel(TunnelRegistry registry) : DashboardModel
{
    public IActionResult OnGetCatalog() => Account is long user
        ? new JsonResult(registry.List(user), RelayJson.Default.Options) : Unauthorized();

    public IActionResult OnPostCreate(string? name) => Change(user => registry.Allocate(user, name, ensure: false));
    public IActionResult OnPostDelete(string name) => Change(user => registry.Delete(user, name));

    public IActionResult OnPostLogout() =>
        SignOut(new AuthenticationProperties { RedirectUri = "/" }, CookieAuthenticationDefaults.AuthenticationScheme);

    private IActionResult Change(Action<long> change)
    {
        if (Account is not long user) return Unauthorized();
        try
        {
            change(user);
            return RedirectToPage();
        }
        catch (RelayError error)
        {
            Display(error);
            return Page();
        }
    }
}
