using DevTunnelSvc.Protocol;
using Microsoft.AspNetCore.Mvc;

namespace DevTunnelSvc.Relay.Pages;

public sealed class ConnectionInput
{
    public string Name { get; set; } = "";
    public int Port { get; set; }
    public string? Protocol { get; set; }
    public string? Address { get; set; } = "localhost";
    public string? Username { get; set; }
    public Guid Key { get; set; }

    internal ViewerTarget Validate()
    {
        if (!RelayApi.IsName(Name) || Port is < 1 or > 65535 || Protocol is null) throw RelayError.Missing();
        if (Protocol == "ssh")
        {
            if (PortalFields.UsernameError(Username) is { } error) throw new RelayError(400, error);
            return new(Protocol, "", Username, Key);
        }
        if (PortalFields.PreviewHost(Address) is not { } host)
            throw new RelayError(400, PortalFields.HostnameError(Address) ?? PortalFields.InvalidEncodedHostname);
        return new(Protocol, host);
    }

    internal PortalDocument Document(BrowserSites sites, BrowserProfile profile)
    {
        var keys = profile.Keys;
        return new(new("connect")
        {
            Name = Name ?? "",
            Port = Port,
            Protocol = Protocol,
            Address = Address ?? "",
            Username = Username,
            SelectedKey = Math.Max(0, Array.FindIndex(keys, key => key.Id == Key)),
            Preview = sites.Preview is not null,
            Terminal = sites.Terminal is not null,
            Keys = [.. keys.Select(key => new PortalKey(key.Label))]
        }, [.. keys.Select(key => key.Id)]);
    }
}

public sealed class ConnectController : AccountController
{
    [HttpGet("/connect")]
    public IActionResult Connect(string name, int port, string? protocol)
    {
        var user = RequireOwner();
        HttpContext.RequestServices.GetRequiredService<TunnelRegistry>().Capture(user, name, port);
        return Form(user, new() { Name = name, Port = port, Protocol = protocol });
    }

    private ContentResult Form(long user, ConnectionInput input, RelayError? error = null)
    {
        var document = input.Document(Sites, Profiles.Read(user));
        return Screen(document.Screen, error, document.KeyIds);
    }

    [HttpPost("/connect")]
    public IActionResult Launch([FromForm] ConnectionInput input)
    {
        var user = RequireOwner();
        try
        {
            var target = input.Validate();
            var access = HttpContext.RequestServices.GetRequiredService<BrowserAccess>();
            var code = access.Issue(User, input.Name, input.Port, target);
            return WebDocument.WantsJson(HttpContext)
                ? new JsonResult(new PortalLaunch(code), PortalJson.Default.Options)
                : Transfer(Sites.Site(target.Protocol), code);
        }
        catch (RelayError error) { return Form(user, input, error); }
    }

    // The dashboard can submit only to itself. Only this short-lived document
    // can transfer the already-issued code to the selected viewer origin.
    [HttpPost("/connect/launch")]
    public IActionResult Open([FromForm] Guid code)
    {
        RequireOwner();
        var access = HttpContext.RequestServices.GetRequiredService<BrowserAccess>();
        return Transfer(access.LaunchSite(User, code), code);
    }

    private ContentResult Transfer(string site, Guid code)
    {
        var origin = BrowserSites.Origin(Request, site);
        Response.Headers.ContentSecurityPolicy = $"default-src 'none'; script-src 'self'; style-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action {origin}";
        Response.Headers["Referrer-Policy"] = "origin";
        return WebDocument.Launch(origin + "/Viewer", code);
    }
}
