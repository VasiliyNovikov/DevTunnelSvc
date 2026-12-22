using DevTunnelSvc.Protocol;
using Microsoft.AspNetCore.Authentication;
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
    public bool Native { get; set; }

    internal ViewerTarget Validate()
    {
        if (!RelayApi.IsName(Name) || Port is < 1 or > 65535 || Protocol is null) throw RelayError.Missing();
        if (Protocol == "ssh")
        {
            if (PortalFields.UsernameError(Username) is { } error) throw new RelayError(400, error);
            return new(Protocol, "", Username, Key);
        }
        var host = Address ?? "";
        if (PortalFields.HostnameError(host) is { } invalid) throw new RelayError(400, invalid);
        return new(Protocol, host.ToLowerInvariant());
    }
}

public sealed class ConnectController : AccountController
{
    [HttpGet("/connect")]
    public IActionResult Connect(string name, int port, string? protocol)
    {
        if (Request.Query["desktop"] == "1")
        {
            if (!Sites.Enabled) return NotFound("Browser access is not enabled on this relay.");
            if (Account is null) return SignInViewer(name, port, protocol);
        }
        var user = RequireOwner();
        HttpContext.RequestServices.GetRequiredService<TunnelRegistry>().Capture(user, name, port);
        return Form(user, new() { Name = name, Port = port, Protocol = protocol });
    }

    private ContentResult Form(long user, ConnectionInput input, RelayError? error = null)
    {
        var keys = Profiles.Read(user).Keys;
        return Screen(new("connect")
        {
            Name = input.Name ?? "",
            Port = input.Port,
            Protocol = input.Protocol,
            Address = input.Address ?? "",
            Username = input.Username,
            SelectedKey = Math.Max(0, Array.FindIndex(keys, key => key.Id == input.Key)),
            Preview = Sites.Preview is not null,
            Terminal = Sites.Terminal is not null,
            Keys = [.. keys.Select(key => new PortalKey(key.Label))]
        }, error, keys.Select(key => key.Id));
    }

    private ChallengeResult SignInViewer(string name, int port, string? protocol)
    {
        Sites.RequireDashboard(Request);
        if (!RelayApi.IsName(name) || port is < 1 or > 65535) throw RelayError.Missing();
        var path = FormattableString.Invariant($"/connect?name={name}&port={port}");
        if (protocol is not null)
        {
            Sites.Site(protocol);
            path += "&protocol=" + protocol;
        }
        return Challenge(new AuthenticationProperties { RedirectUri = path }, BrowserLogin.Provider);
    }

    [HttpPost("/connect")]
    public IActionResult Launch([FromForm] ConnectionInput input)
    {
        var user = RequireOwner();
        try
        {
            var target = input.Validate();
            var access = HttpContext.RequestServices.GetRequiredService<BrowserAccess>();
            if (input.Native)
            {
                var ticket = access.IssueDesktop(User, input.Name, input.Port, target);
                Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
                return WebDocument.Native(ticket);
            }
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
