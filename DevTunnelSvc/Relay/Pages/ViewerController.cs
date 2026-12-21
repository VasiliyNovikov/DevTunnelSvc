using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace DevTunnelSvc.Relay.Pages;

// Only the dashboard validates antiforgery and issues the code. A dedicated viewer
// host validates the initiating origin and redeems the one-use code instead.
public sealed class ViewerController : ControllerBase
{
    [HttpGet("/Viewer")]
    public IActionResult Get() => NotFound();

    [HttpPost("/Viewer")]
    public IActionResult Open([FromForm] Guid code)
    {
        var sites = HttpContext.RequestServices.GetRequiredService<BrowserSites>();
        var grant = HttpContext.RequestServices.GetRequiredService<BrowserAccess>().Redeem(HttpContext, code);
        sites.ApplyViewerPolicy(HttpContext, grant);
        var reconnect = QueryHelpers.AddQueryString(BrowserSites.Origin(Request, sites.Dashboard!) + "/connect",
            new Dictionary<string, string?>
            {
                ["name"] = grant.Route.Name,
                ["port"] = grant.Route.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["protocol"] = grant.Target.Protocol
            });
        var title = $"{grant.Route.Name}:{grant.Route.Port}";
        if (grant.Target.Protocol == "ssh") return WebDocument.Viewer($"{grant.Target.Username}@{title}", null, reconnect, grant.Id);
        return WebDocument.Viewer(title, $"{grant.Target.Protocol}://{grant.Target.Address}:{grant.Route.Port}/", reconnect, grant.Id);
    }
}
