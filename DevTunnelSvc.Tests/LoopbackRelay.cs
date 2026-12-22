using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Relay;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace DevTunnelSvc.Tests;

internal sealed class LoopbackRelay : IAsyncDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("dts-web-");
    private readonly X509Certificate2 certificate = IssueCertificate();
    private readonly List<RelayServers> machines = [];
    private readonly CancellationTokenSource limit;
    private readonly ISshVault? testVault;
    private readonly string? webRoot;
    private WebApplication app = null!;
    internal readonly FakeTimeProvider Clock = new(DateTimeOffset.UtcNow);
    internal HttpClient GitHub { get; }
    internal HttpClient Http { get; }
    internal HttpClient Transport { get; }
    internal int? PublicationError { get; set; }
    internal bool MalformedLease { get; set; }
    internal Func<Task>? BeforeExchangeReply { get; set; }
    internal Func<WebSocket, CancellationToken, Task>? ViewerHandler { get; set; }
    internal Uri Origin { get; private set; } = null!;
    internal Uri InsecureOrigin { get; private set; } = null!;
    internal TestPorts Ports { get; } = new();
    internal CancellationToken Token => limit.Token;
    internal RelaySessions Sessions => app.Services.GetRequiredService<RelaySessions>();
    internal TunnelRegistry Registry => app.Services.GetRequiredService<TunnelRegistry>();
    internal string TunnelDirectory { get; }
    internal string? AllowedUsers { get; set; }
    internal bool RejectGitHub { get; set; }
    internal bool SharedHost { get; private init; }
    internal BrowserProfiles Profiles => app.Services.GetRequiredService<BrowserProfiles>();

    internal static X509Certificate2 IssueCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        names.AddDnsName("terminal.localhost");
        names.AddDnsName("preview.localhost");
        request.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        using var temporary = request.CreateSelfSigned(now.AddMinutes(-1), now.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(temporary.Export(X509ContentType.Pkcs12), null);
    }

    private LoopbackRelay(string? allowedUsers, ISshVault? vault, string? webRoot, string? tunnelDirectory)
    {
        AllowedUsers = allowedUsers;
        TunnelDirectory = tunnelDirectory ?? Path.Combine(root.FullName, "tunnels");
        testVault = vault;
        this.webRoot = webRoot;
        limit = new(TimeSpan.FromSeconds(webRoot is not null ? 120 : 30));
        GitHub = new(new HttpStub(GitHubResponseAsync));
        var browser = PinnedHandler();
        browser.AllowAutoRedirect = false;
        Http = new(browser);
        Transport = RelayTransport.CreateClient(PinnedHandler());
    }

    private HttpClientHandler PinnedHandler() => new()
    {
        ServerCertificateCustomValidationCallback = (_, peer, _, _) => certificate.Equals(peer)
    };

    private async Task<HttpResponseMessage> GitHubResponseAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.AreEqual(HttpMethod.Post, request.Method);
        if (request.RequestUri!.Host == "github.com")
        {
            var form = await HttpStub.GitHubFormAsync(request, ct);
            if (request.RequestUri.AbsolutePath.EndsWith("/code", StringComparison.Ordinal))
                return HttpStub.Json("""{"device_code":"opaque","user_code":"ABC-123","expires_in":300,"interval":1}""");
            if (form["code"] is not null) Assert.IsFalse(string.IsNullOrWhiteSpace(form["code_verifier"]));
            return HttpStub.Json("""{"access_token":"fixture","token_type":"bearer","expires_in":28800,"refresh_token":"rotated"}""");
        }
        Assert.AreEqual($"https://api.github.com/applications/{RelayApi.ClientId}/token", request.RequestUri.AbsoluteUri);
        var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{RelayApi.ClientId}:test-only"));
        Assert.AreEqual(new AuthenticationHeaderValue("Basic", expected), request.Headers.Authorization);
        var json = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
        var access = json.GetProperty("access_token").GetString();
        if (RejectGitHub || access == "invalid") return new(HttpStatusCode.NotFound);
        var client = access == "foreign" ? "unrelated-app" : RelayApi.ClientId;
        var user = access switch { "other" => 73, "no-id" => 0, _ => 42 };
        var login = access switch { "no-name" => "", "other" => "other-user", _ => "test-user" };
        var result = JsonSerializer.Serialize(new { app = new { client_id = client }, user = new { id = user, login } });
        return HttpStub.Json(result, access == "unavailable" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
    }

    internal static async Task<LoopbackRelay> StartAsync(string? allowedUsers = "*", ISshVault? vault = null, string? webRoot = null,
        bool sharedHost = false, string? tunnelDirectory = null)
    {
        var relay = new LoopbackRelay(allowedUsers, vault, webRoot, tunnelDirectory) { SharedHost = sharedHost };
        try { await relay.ListenAsync(relay.Ports.Reserve()); return relay; }
        catch { await relay.DisposeAsync(); throw; }
    }

    private void ConfigureViewers(WebApplicationBuilder builder, ISshVault vault)
    {
        builder.Services.AddSingleton(vault);
        builder.Configuration["Browser:DashboardHost"] = "127.0.0.1";
        builder.Configuration["Browser:TerminalHost"] = SharedHost ? "127.0.0.1" : "terminal.localhost";
        builder.Configuration["Browser:PreviewHost"] = SharedHost ? "127.0.0.1" : "preview.localhost";
        builder.Configuration["Browser:DataDirectory"] = Path.Combine(root.FullName, "profiles");
        builder.Configuration["Browser:Imports:0:Name"] = "operator-key";
        builder.Configuration["Browser:Imports:0:Owner"] = "42";
        builder.Configuration["Browser:Imports:0:Version"] = "0123456789abcdef0123456789abcdef";
    }

    internal static string WebRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DevTunnelSvc.slnx"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "DevTunnelSvc", "Relay", "wwwroot");
    }

    private async Task ListenAsync(int port)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(RelayApplication).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = webRoot,
            EnvironmentName = "Testing"
        });
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().PersistKeysToFileSystem(root.CreateSubdirectory("keys"));
        builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"] = null;
        builder.Configuration["GitHub:ClientSecret"] = "test-only";
        builder.Configuration["RELAY_ALLOWED_GITHUB_USER_IDS"] = AllowedUsers;
        builder.Configuration["Tunnels:DataDirectory"] = TunnelDirectory;
        builder.Configuration["Browser:PreviewHost"] = builder.Configuration["Browser:TerminalHost"] = null;
        if (testVault is not null) ConfigureViewers(builder, testVault);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port, local => local.UseHttps(certificate));
            options.Listen(IPAddress.Loopback, 0);
        });
        app = RelayApplication.Build(builder, GitHub, Clock);
        app.Use(InterceptAsync);
        app.MapGet("/test/redirect", (HttpContext context) =>
        {
            context.Response.Cookies.Append("untrusted", "test");
            return Results.Redirect("/healthz");
        });
        app.MapGet("/test/cookies", (HttpContext context) => context.Request.Cookies.Count);
        await app.StartAsync(Token);
        Origin = new Uri(app.Urls.Single(url => url.StartsWith("https:", StringComparison.Ordinal)));
        InsecureOrigin = new Uri(app.Urls.Single(url => url.StartsWith("http:", StringComparison.Ordinal)));
        if (Http.BaseAddress is null) Http.BaseAddress = Origin;
        if (Transport.BaseAddress is null) Transport.BaseAddress = Origin;
    }

    private async Task InterceptAsync(HttpContext context, RequestDelegate next)
    {
        var path = context.Request.Path;
        if (path == RelayApi.Exchange && BeforeExchangeReply is { } pause) context.Response.OnStarting(pause);
        if (PublicationError is int error && HttpMethods.IsPut(context.Request.Method) && path.StartsWithSegments("/api/v1/hosts"))
            context.Response.StatusCode = error;
        else if (MalformedLease && path == "/api/v1/tunnels/web/host")
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await RelayWire.SendNoticeAsync(socket, new(Guid.NewGuid(), 8080), context.RequestAborted);
        }
        else if (ViewerHandler is { } handle && path == "/api/v1/viewer")
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await DesktopWire.ReadAsync(socket, RelayWire.BlockSize, DesktopJson.Default.DesktopRequest, context.RequestAborted);
            await handle(socket, context.RequestAborted);
        }
        else await next(context);
    }

    internal async Task RestartAsync()
    {
        await StopAsync();
        await ListenAsync(Origin.Port);
    }

    internal async Task StopAsync()
    {
        await app.StopAsync(Token);
        await app.DisposeAsync();
        app = null!;
    }

    internal async Task<RelayTunnelProvider> MachineAsync(string access = "fixture", Action<string>? log = null)
    {
        var directory = root.CreateSubdirectory(Guid.NewGuid().ToString("N"));
        var servers = new RelayServers(directory.FullName, Cli.Credentials, GitHub, Transport, Clock, log ?? (_ => { }));
        machines.Add(servers);
        servers.Add("lab", Origin.AbsoluteUri);
        var provider = servers.Get("lab");
        await provider.Login.ReplaceAsync(new(access), Token);
        return provider;
    }

    internal async Task<HttpResponseMessage> RequestAsync(HttpMethod method, string path, string? bearer = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (bearer is not null) request.Headers.Authorization = new("Bearer", bearer);
        return await Http.SendAsync(request, Token);
    }

    internal async Task UntilAsync(Func<bool> ready)
    {
        while (!ready()) await Task.Delay(15, Token);
    }

    internal Task WaitForUnhostedAsync() => UntilAsync(() => Registry.List(42) is [{ Hosted: false }]);

    public async ValueTask DisposeAsync()
    {
        using var ports = Ports;
        foreach (var machine in machines) await machine.DisposeAsync();
        if (app is not null) await StopAsync();
        GitHub.Dispose();
        Http.Dispose();
        Transport.Dispose();
        certificate.Dispose();
        limit.Dispose();
        root.Delete(true);
    }
}
