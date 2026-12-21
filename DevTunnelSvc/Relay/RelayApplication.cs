using System.Diagnostics.Metrics;
using DevTunnelSvc.Protocol;
using Microsoft.AspNetCore.RateLimiting;

namespace DevTunnelSvc.Relay;

internal static class RelayApplication
{
    public static async Task Main(string[] args)
    {
        using var github = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            MaxResponseContentBufferSize = 128 * 1024,
            Timeout = TimeSpan.FromSeconds(10)
        };
        var app = Build(WebApplication.CreateBuilder(args), github, TimeProvider.System);
        await app.RunAsync();
    }

    internal static WebApplication Build(WebApplicationBuilder builder, HttpClient github, TimeProvider clock)
    {
        var secret = builder.Configuration["GitHub:ClientSecret"];
        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("Configure GitHub:ClientSecret for the relay OAuth App before starting the server.");
        github.DefaultRequestHeaders.UserAgent.ParseAdd("DevTunnelSvc-Relay");
        var allowed = new GitHubAllowlist(builder.Configuration["RELAY_ALLOWED_GITHUB_USER_IDS"]);
        var identity = new GitHubIdentity(github, secret, allowed);
        new BrowserLogin(identity, allowed).Configure(builder.Services, github, secret);
        builder.Services.AddSingleton(allowed);
        builder.Services.AddSingleton(identity);
        builder.Services.AddSingleton(clock);
        BrowserSites.Configure(builder);
        RelayMetrics.Configure(builder);
        builder.Services.AddSingleton<RelaySessions>();
        ConfigureCatalog(builder, clock);
        builder.Services.AddSingleton<RelaySockets>();
        builder.Services.AddHostedService<ExpiryWorker>();
        builder.Services.AddControllersWithViews();
        builder.Services.AddOpenApi(RelayApi.Version, RelayDocument.Configure);
        RelayPolicy.ConfigureLimits(builder);
        var app = builder.Build();
        if (allowed.DeniesEveryone) RelayPolicy.NoAllowedUsers(app.Logger);
        RelayRoutes.Configure(app);
        return app;
    }

    private static void ConfigureCatalog(WebApplicationBuilder builder, TimeProvider clock)
    {
        if (builder.Configuration["Tunnels:DataDirectory"] is { } path)
        {
            var root = RelayFiles.PrivateDirectory(path, builder.Environment);
            builder.Services.AddSingleton<ITunnelStore>(services => new TunnelStore(root, services.GetRequiredService<ILogger<TunnelStore>>()));
        }
        builder.Services.AddSingleton(services => new TunnelRegistry(clock,
            services.GetRequiredService<IMeterFactory>().Create(RelayMetrics.MeterName), services.GetService<ITunnelStore>()));
        builder.Services.AddHostedService<TunnelCheckpoints>();
    }
}

internal sealed class TunnelCheckpoints(TunnelRegistry tunnels, TimeProvider clock) : BackgroundService
{
    private readonly PeriodicTimer timer = new(TimeSpan.FromSeconds(1), clock);
    private readonly DateTimeOffset handoffDeadline = clock.GetUtcNow().AddMinutes(2);
    private DateTimeOffset nextTraffic = clock.GetUtcNow().AddMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var now = clock.GetUtcNow();
                if (!tunnels.TryRestore())
                {
                    if (now >= handoffDeadline) throw new InvalidOperationException("Another relay still owns the tunnel directory.");
                    continue;
                }
                var due = now >= nextTraffic;
                if (due) nextTraffic = now.AddMinutes(1);
                tunnels.Checkpoint(includeTraffic: due);
            }
        }
        finally
        {
            if (tunnels.Ready) tunnels.Checkpoint(includeTraffic: true);
        }
    }

    public override void Dispose()
    {
        timer.Dispose();
        base.Dispose();
    }
}

internal static class RelayRoutes
{
    internal static void Configure(WebApplication app)
    {
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = RelayApi.Heartbeat, KeepAliveTimeout = RelayApi.Heartbeat });
        app.Use(RelayPolicy.HandleAsync);
        RequireCatalog(app);
        app.Use(app.Services.GetRequiredService<BrowserSites>().PolicyAsync);
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        BrowserSites.AddStaticFiles(app);
        app.MapControllers().ExcludeFromDescription();
        app.MapGet("/login", BrowserLogin.Login).ExcludeFromDescription();
        app.MapGet("/healthz", () => Results.Ok()).ExcludeFromDescription();
        app.MapOpenApi();
        app.MapRelay();
        // Browsers can negotiate an HTTP/2 extended CONNECT instead of an HTTP/1.1 upgrade.
        app.MapMethods("/view-socket/{id:guid}", [HttpMethods.Get, HttpMethods.Connect], BrowserSockets.OpenAsync).ExcludeFromDescription();
    }

    private static void RequireCatalog(WebApplication app)
    {
        var tunnels = app.Services.GetRequiredService<TunnelRegistry>();
        if (tunnels.Ready) return;
        // App Service waits for warmup before draining the previous process and its final checkpoint.
        RelayPolicy.WaitingForHandoff(app.Logger);
        app.Use((context, next) => tunnels.Ready || context.Request.Path == "/healthz"
            ? next(context) : Results.StatusCode(StatusCodes.Status503ServiceUnavailable).ExecuteAsync(context));
    }
}

internal static partial class RelayPolicy
{
    internal static void ConfigureLimits(WebApplicationBuilder builder)
    {
        // Default request diagnostics include OAuth callback query strings and tunnel names.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = 16 * 1024;
            options.Limits.MaxConcurrentUpgradedConnections = 4096;
        });
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddFixedWindowLimiter("exchange", rule =>
            {
                rule.PermitLimit = 300;
                rule.Window = TimeSpan.FromMinutes(1);
            });
        });
    }

    internal static async Task HandleAsync(HttpContext context, RequestDelegate next)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
        if (!context.Request.IsHttps && context.Request.Path != "/healthz")
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var upgrade = context.WebSockets.IsWebSocketRequest;
        try { await next(context); }
        catch (RelayError error) when (!context.Response.HasStarted) { context.Response.StatusCode = error.Status; }
        catch (Exception ex) when (upgrade && (RelayWire.IsStreamEnd(ex) || ex is TimeoutException or RelayError))
        {
            StreamEnded(context.RequestServices.GetRequiredService<ILogger<RelaySockets>>(), ex.GetType().Name);
            context.Abort();
        }
    }

    [LoggerMessage(LogLevel.Debug, "WebSocket ended ({Reason}).")]
    private static partial void StreamEnded(ILogger logger, string reason);

    [LoggerMessage(LogLevel.Warning, "RELAY_ALLOWED_GITHUB_USER_IDS is missing or invalid. All GitHub accounts are denied.")]
    internal static partial void NoAllowedUsers(ILogger logger);

    [LoggerMessage(LogLevel.Information, "Waiting for the previous relay to release the tunnel directory.")]
    internal static partial void WaitingForHandoff(ILogger logger);
}

internal sealed class ExpiryWorker(RelaySessions sessions, TimeProvider clock, BrowserAccess access) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            sessions.Expire();
            access.Expire();
        }
    }
}
