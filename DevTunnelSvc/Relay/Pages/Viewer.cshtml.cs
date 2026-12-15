using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;

namespace DevTunnelSvc.Relay.Pages;

// The dashboard issued the single-use code on an antiforgery-checked POST.
// A dedicated viewer hostname cannot receive the dashboard's antiforgery cookie.
[IgnoreAntiforgeryToken]
public sealed class ViewerModel : PageModel
{
    internal ViewerGrant Grant { get; private set; } = null!;
    internal string Reconnect { get; private set; } = "";
    internal bool Terminal => Grant.Target.Protocol == "ssh";
    internal string Target => Terminal ? $"{Grant.Target.Username}@{Grant.Route.Name}:{Grant.Route.Port}"
        : $"{Grant.Target.Protocol}://{Grant.Target.Address}:{Grant.Route.Port}/";

    public IActionResult OnGet() => NotFound();

    public IActionResult OnPost(Guid code)
    {
        var sites = HttpContext.RequestServices.GetRequiredService<BrowserSites>();
        Grant = HttpContext.RequestServices.GetRequiredService<BrowserAccess>().Redeem(HttpContext, code);
        sites.ApplyViewerPolicy(HttpContext, Grant);
        Reconnect = QueryHelpers.AddQueryString(BrowserSites.Origin(Request, sites.Dashboard!) + "/connect",
            new Dictionary<string, string?>
            {
                ["name"] = Grant.Route.Name,
                ["port"] = Grant.Route.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["protocol"] = Grant.Target.Protocol
            });
        return Page();
    }
}
