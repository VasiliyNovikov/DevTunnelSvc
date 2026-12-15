using DevTunnelSvc.Protocol;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DevTunnelSvc.Relay;

internal sealed class BrowserSites
{
    internal string? Dashboard { get; }
    internal string? Terminal { get; }
    internal string? Preview { get; }
    internal string? Directory { get; }
    internal ImportedKey[] Imports { get; } = [];
    internal bool Enabled => Terminal is not null || Preview is not null;

    internal BrowserSites(IConfiguration settings)
    {
        Terminal = Host(settings["TerminalHost"]);
        Preview = Host(settings["PreviewHost"]);
        if (!Enabled) return;
        Dashboard = Host(settings["DashboardHost"]) ?? throw new InvalidOperationException("Set Browser:DashboardHost.");
        if (Terminal is not null && Terminal == Preview && Terminal != Dashboard)
            throw new InvalidOperationException("Use the dashboard hostname or distinct HTTPS hostnames for the viewers.");
        if (settings["DataDirectory"] is not { } path || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("Set Browser:DataDirectory to a persistent private directory.");
        Directory = Path.GetFullPath(path);
        Imports = [.. settings.GetSection("Imports").GetChildren().Select(ImportedKey.Read)];
        if (Imports.DistinctBy(i => i.Name).Count() != Imports.Length)
            throw new InvalidOperationException("Each imported SSH key must have exactly one owner.");
    }

    private static string? Host(string? value) => string.IsNullOrEmpty(value) ? null :
        Uri.CheckHostName(value) is UriHostNameType.Dns or UriHostNameType.IPv4 && !value.EndsWith('.')
            ? value.ToLowerInvariant() : throw new InvalidOperationException("Browser hosts must be plain DNS names or IPv4 addresses.");

    internal static void Configure(WebApplicationBuilder builder)
    {
        var settings = builder.Configuration.GetSection("Browser");
        var sites = new BrowserSites(settings);
        if (sites.Terminal is not null)
        {
            builder.Services.TryAddSingleton<ISshVault>(_ => AzureSshVault.Connect(settings["VaultUri"]));
            builder.Services.AddSingleton<SshKeys>();
        }
        builder.Services.AddSingleton(sites);
        builder.Services.AddSingleton<BrowserProfiles>();
        builder.Services.AddSingleton<BrowserAccess>();
    }

    internal string Site(string protocol) => (protocol switch
    {
        "ssh" => Terminal,
        "http" or "https" => Preview,
        _ => null
    }) ?? throw new RelayError(400, "This connection type is not enabled.");

    internal static string Origin(HttpRequest request, string host) => "https://" +
        (request.Host.Port is int port and not 443 ? new HostString(host, port).Value : host);

    internal bool IsDashboard(HttpRequest request) =>
        string.Equals(request.Host.Host, Dashboard, StringComparison.OrdinalIgnoreCase);

    internal void RequireDashboard(HttpRequest request)
    {
        if (!Enabled || !IsDashboard(request)) throw RelayError.Missing();
    }

    internal static void AddStaticFiles(WebApplication app)
    {
        if (app.Services.GetRequiredService<BrowserSites>().Terminal is not null)
            _ = app.Services.GetRequiredService<ISshVault>();
        var types = new FileExtensionContentTypeProvider();
        types.Mappings[".zst"] = "application/octet-stream";
        app.UseStaticFiles(new StaticFileOptions
        {
            ContentTypeProvider = types,
            OnPrepareResponse = ctx =>
            {
                var path = ctx.Context.Request.Path;
                if (path.StartsWithSegments("/vendor/gecko-0.0.1") || path.StartsWithSegments("/vendor/ghostty-0.4.0"))
                    ctx.Context.Response.Headers.CacheControl = "public,max-age=31536000,immutable";
            }
        });
    }

    internal Task PolicyAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (!Enabled || IsDashboard(request)) return next(context);
        var host = request.Host.Host.ToLowerInvariant();
        if ((host != Terminal && host != Preview) || !ViewerPath(request.Path)) throw RelayError.Missing();
        return next(context);
    }

    // Apply WASM permissions to the authorized viewer document only, never the
    // dashboard. In particular, 'self' would also permit fetches to /keys.
    internal void ApplyViewerPolicy(HttpContext context, ViewerGrant grant)
    {
        var origin = Origin(context.Request, Site(grant.Target.Protocol));
        var socket = $"wss:{origin["https:".Length..]}/view-socket/{grant.Id}";
        var terminal = grant.Target.Protocol == "ssh";
        var assets = terminal ? $"{origin}/vendor/ghostty-0.4.0/ {origin}/vendor/ssh/" : $"{origin}/vendor/gecko-0.0.1/";
        var glue = terminal ? "" : "blob: ";
        var decoder = terminal ? "" : "blob: data: ";
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = $"default-src 'none'; script-src 'wasm-unsafe-eval' {glue}{origin}/viewer/ {assets}; " +
            $"connect-src {decoder}{socket} {assets}; worker-src blob:; style-src {origin}/relay.css 'unsafe-inline'; " +
            "img-src data:; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Cross-Origin-Embedder-Policy"] = "require-corp";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers["X-Content-Type-Options"] = "nosniff";
    }

    private static bool ViewerPath(PathString path) => path.StartsWithSegments("/view-socket") ||
        path.StartsWithSegments("/vendor") || path.StartsWithSegments("/viewer") ||
        path == "/relay.css" || path == "/devtunnelsvc.png";
}

internal sealed record ImportedKey(long Owner, string Name, string Version)
{
    internal static ImportedKey Read(IConfigurationSection section)
    {
        var name = section["Name"];
        if (!long.TryParse(section["Owner"], out var user) || user <= 0 || !RelayApi.IsName(name) ||
            !Guid.TryParseExact(section["Version"], "N", out var version))
            throw new InvalidOperationException("An imported SSH key requires its vault name, numeric owner and exact version.");
        return new(user, name!, version.ToString("N"));
    }
}
