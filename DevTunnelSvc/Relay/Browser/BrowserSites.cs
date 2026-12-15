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
        var hosts = new[] { Dashboard, Preview, Terminal }.OfType<string>().ToArray();
        if (hosts.Distinct(StringComparer.OrdinalIgnoreCase).Count() != hosts.Length)
            throw new InvalidOperationException("Dashboard, terminal and web preview need distinct HTTPS hostnames.");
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

    internal void RequireDashboard(HttpRequest request)
    {
        if (!Enabled || !string.Equals(request.Host.Host, Dashboard, StringComparison.OrdinalIgnoreCase))
            throw RelayError.Missing();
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
        if (!Enabled || string.Equals(request.Host.Host, Dashboard, StringComparison.OrdinalIgnoreCase))
            return next(context);
        var host = request.Host.Host.ToLowerInvariant();
        if ((host != Terminal && host != Preview) || !ViewerPath(request.Path)) throw RelayError.Missing();
        var headers = context.Response.Headers;
        var source = Origin(request, host)["https:".Length..];
        var scripts = host == Preview ? "blob: " : "";
        var decoder = host == Preview ? "blob: data: " : "";
        headers.ContentSecurityPolicy = $"default-src 'none'; script-src 'self' {scripts}'wasm-unsafe-eval'; " +
            $"connect-src 'self' {decoder}wss:{source}; worker-src 'self' blob:; style-src 'self' 'unsafe-inline'; " +
            "img-src 'self' data:; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Cross-Origin-Embedder-Policy"] = "require-corp";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers["X-Content-Type-Options"] = "nosniff";
        return next(context);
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
