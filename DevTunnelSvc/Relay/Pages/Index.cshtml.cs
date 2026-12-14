using System.Globalization;
using System.Security.Claims;
using DevTunnelSvc.Protocol;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace DevTunnelSvc.Relay.Pages;

public sealed class IndexModel(TunnelRegistry registry) : PageModel
{
    private long? Account => long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), NumberStyles.None,
        CultureInfo.InvariantCulture, out var id) ? id : null;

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
            Response.StatusCode = error.Status;
            ModelState.AddModelError(string.Empty, error.Message);
            return Page();
        }
    }
}
