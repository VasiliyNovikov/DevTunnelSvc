using DevTunnelSvc.Protocol;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;

namespace DevTunnelSvc.Relay.Pages;

public sealed class ConnectModel : DashboardModel
{
    [BindProperty(SupportsGet = true)] public string Name { get; set; } = "";
    [BindProperty(SupportsGet = true)] public int Port { get; set; }
    [BindProperty(SupportsGet = true)] public string? Protocol { get; set; }
    [BindProperty] public string Address { get; set; } = "localhost";
    [BindProperty] public string? Username { get; set; }
    [BindProperty] public Guid Key { get; set; }
    internal bool PreviewEnabled { get; private set; }
    internal bool TerminalEnabled { get; private set; }
    internal IReadOnlyList<(Guid Id, string Label)> Keys { get; private set; } = [];
    internal string? Destination { get; private set; }
    internal Guid Code { get; private set; }

    public IActionResult OnGet()
    {
        if (Request.Query["desktop"] == "1")
        {
            if (!Sites.Enabled) return NotFound("Browser access is not enabled on this relay.");
            if (Account is null) return SignInViewer();
        }
        var user = RequireOwner();
        HttpContext.RequestServices.GetRequiredService<TunnelRegistry>().Capture(user, Name, Port);
        LoadChoices(user);
        return Page();
    }

    private void LoadChoices(long user) => SetChoices(preview: Sites.Preview is not null, terminal: Sites.Terminal is not null,
        keys: [.. Profiles.Read(user).Keys.Select(key => (key.Id, key.Label))]);

    public void SetChoices(bool preview, bool terminal, IReadOnlyList<(Guid Id, string Label)> keys)
    {
        PreviewEnabled = preview;
        TerminalEnabled = terminal;
        Keys = keys;
        Protocol ??= (preview, terminal) switch
        {
            (false, _) => "ssh",
            (_, true) when Port % 100 == 22 => "ssh",
            _ when Port % 1000 == 443 => "https",
            _ => "http"
        };
    }

    private ChallengeResult SignInViewer()
    {
        Sites.RequireDashboard(Request);
        if (!RelayApi.IsName(Name) || Port is < 1 or > 65535) throw RelayError.Missing();
        var path = FormattableString.Invariant($"/connect?name={Name}&port={Port}");
        return Challenge(new AuthenticationProperties { RedirectUri = path }, BrowserLogin.Provider);
    }

    public IActionResult OnPost()
    {
        var user = RequireOwner();
        try
        {
            var target = Validate();
            var origin = BrowserSites.Origin(Request, Sites.Site(target.Protocol));
            Code = HttpContext.RequestServices.GetRequiredService<BrowserAccess>().Issue(User, Name, Port, target);
            Destination = origin + "/Viewer";
            Response.Headers.ContentSecurityPolicy = $"default-src 'none'; script-src 'self'; style-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action {origin}";
            Response.Headers["Referrer-Policy"] = "origin";
        }
        catch (RelayError error)
        {
            Display(error);
            LoadChoices(user);
        }
        return Page();
    }

    private ViewerTarget Validate()
    {
        if (!RelayApi.IsName(Name) || Port is < 1 or > 65535 || Protocol is null) throw RelayError.Missing();
        if (Protocol == "ssh")
        {
            if (string.IsNullOrWhiteSpace(Username) || Username.Length > 128 || Username.Any(char.IsControl))
                throw new RelayError(400, "Enter an SSH username.");
            return new(Protocol, "", Username, Key);
        }
        if (Address is not { Length: > 0 and <= 253 } || Uri.CheckHostName(Address) is not (UriHostNameType.Dns or UriHostNameType.IPv4))
            throw new RelayError(400, "Enter the web application's hostname without a URL, port or path.");
        return new(Protocol, Address.ToLowerInvariant());
    }
}
