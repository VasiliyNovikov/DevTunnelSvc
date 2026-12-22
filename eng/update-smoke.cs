using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using DevTunnelSvc;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;

if (Environment.GetEnvironmentVariable("DEVTUNNELSVC_MANAGED_FIXTURE") is { } feed)
    return await ManagedSmoke.RunAsync(feed, args);

var state = Environment.GetEnvironmentVariable("DEVTUNNELSVC_SMOKE_STATE") ?? throw new InvalidOperationException("Missing isolated state directory.");
if (args is ["smoke-app-environment"])
{
    Console.WriteLine(ApprovedEnvironment.Create(state)["ProgramData"]);
    return 0;
}
using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
using var http = new HttpClient(new OfflineRelease(state));
return await new SmokeService(state, http, OfflineRelay.Create, limit.Token).RunAsync(args);

internal static class ManagedSmoke
{
    internal static async Task<int> RunAsync(string feed, string[] args)
    {
        using var offline = new HttpClient(new OfflineRelease(feed));
        if (args is ["__managed-scm", var owner])
            return ManagedServiceHost.Dispatch(ManagedInstance.ForService(owner), offline, WindowsPlatform.UserProtection, OfflineRelay.Create);
        if (args is ["smoke-login"] or ["smoke-pid"])
        {
            var reg = WindowsServiceRegistration.Require();
            var platform = new WindowsPlatform(() => reg, _ => throw new InvalidOperationException("Unexpected launch."));
            Console.WriteLine(args[0] == "smoke-login" ? await OfflineRelay.RegisterAsync(platform) :
                await platform.SendAsync(new("service-pid"), CancellationToken.None));
            return 0;
        }
        if (args is ["smoke-isolation", var credential])
        {
            var scope = WindowsServiceRegistration.Require().Instance!;
            static void Denied(Func<FileStream> open)
            {
                try { using var file = open(); }
                catch (UnauthorizedAccessException) { return; }
                throw new InvalidOperationException("Unexpected access to the private service installation.");
            }
            Denied(() => File.OpenWrite(scope.Image));
            Denied(() => File.OpenRead(Path.Combine(scope.State, "auth", Path.GetFileName(credential))));
            return 0;
        }
        return await new WindowsEntry(offline, WindowsServiceRegistration.Find).RunAsync(args);
    }
}

internal sealed class SmokeService(string state, HttpClient http, Func<HttpClient> createRelay, CancellationToken token)
{
    private readonly string pipe = "DevTunnelSvc-smoke-" + Path.GetFileName(state);
    private readonly string image = Environment.ProcessPath!;
    private readonly WindowsPlatform platform = new(() => null, _ => throw new InvalidOperationException("Unexpected interactive launch."));

    internal async Task<int> RunAsync(string[] args)
    {
        if (args is ["smoke-pid"])
        {
            try { Console.WriteLine(await Send(new("service-pid"), token)); return 0; }
            catch (IOException ex) when (ex.InnerException is TimeoutException) { return 1; }
        }
        if (args is ["start"] && File.Exists(Path.Combine(state, "reject-start"))) return 37;
        var update = new CliUpdate(http, CliApplication.Version, Installation);
        var actions = new LocalActions((_, _, _) => throw new NotSupportedException(), update.RunAsync, StartAsync,
            RegisterStartup, RunService, SmokeTray.Command(http, Installation, state), PowerShellCompletion.Command());
        return await CliApplication.RunAsync(args, Console.In, Console.Out, Console.Error, Send, actions);
    }

    private Task<string> RegisterStartup(bool refreshOnly, CancellationToken ct)
    {
        var path = Path.Combine(state, "startup");
        WindowsPlatform.InstallForUser(Path.Combine(state, "Documents"),
            () => WindowsPlatform.RegisterStartup(image, refreshOnly, File.ReadAllText(path), (_, value) => File.WriteAllText(path, value)), ct);
        return Task.FromResult("Startup registration checked.");
    }

    private Task<string> Send(Request request, CancellationToken ct) => Control.SendAsync(request, pipe, ct);

    private Task<string> StartAsync(CancellationToken ct) => ServiceLifetime.StartAsync(true, t => Send(new("status"), t),
        _ => WindowsPlatform.LaunchAsync(image, i => Process.Start(i)!.Dispose()), ct);

    private UpdateInstallation Installation()
    {
        new CliApplication(platform).RequireSingleFileUpdate();
        return new(image, state, pipe, ServiceLifetime.ExitCodeAsync, UpdateWorker.ParentClosed);
    }

    private async Task RunService(TextWriter log, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, ct);
        var background = new AutoUpdateActions(new CliApplication(platform).RequireSingleFileUpdate,
            t => new ReleaseUpdate(http).FindNewerAsync(CliApplication.Version, t),
            (pid, t) => AutoUpdateLauncher.LaunchAsync(platform, image, pid, t), TimeProvider.System);
        await ServiceLifetime.RunAsync(log, pipe, state, new(state), background, platform.Credentials, createRelay, lifetime.Token, SmokeTray.RecordNotifications(state));
    }
}

internal static class SmokeTray
{
    internal static TrayLifetime.Factory RecordNotifications(string state) => (name, writeEvent, queries, stopped) =>
        new TrayIcon(name, Control.SendAsync, writeEvent, queries, stopped, "DevTunnelSvc update test", _ => throw new InvalidOperationException("Unexpected launch."),
            (_, title, text) =>
            {
                File.AppendAllText(Path.Combine(state, "toasts"), $"{Environment.ProcessId}|{title}|{text}\n");
                return true;
            }, (_, _) => throw new InvalidOperationException("Unexpected sign-in."),
            (_, _) => throw new InvalidOperationException("Unexpected viewer."), state, (_, _, _) => { });

    internal static Command Command(HttpClient http, Func<UpdateInstallation> installation, string state) =>
        TrayUpdateUI.Command((pid, selected, worker, trayPid, ct) => TrayApplication.RunAsync(() =>
            new TrayUpdateUI(http, installation, (content, action) => Inspect(state, content, action)).RunAsync(pid, selected, worker, ct, trayPid)));

    private static Task<bool> Inspect(string state, TrayDialogContent content, string? action)
    {
        var dialog = new TrayDialog(content, action).Window;
        _ = TrayWindowHost.Handle(dialog);
        var copy = new FileInfo(Environment.ProcessPath!).Directory!.Name.StartsWith(".devtunnelsvc-update-", StringComparison.Ordinal);
        File.AppendAllText(Path.Combine(state, "dialogs"), $"{(copy ? "copy" : "installed")}|{action ?? "OK"}|{dialog.Title}|{content.Text.ReplaceLineEndings(" ")}\n");
        dialog.Close();
        return Task.FromResult(action is not null);
    }
}

internal sealed class OfflineRelay : HttpMessageHandler
{
    private const string Origin = "https://relay.invalid/";
    private const string Grant = "synthetic-offline-grant";
    internal static HttpClient Create() => new(new OfflineRelay());

    internal static async Task<string> RegisterAsync(WindowsPlatform platform)
    {
        await platform.SendAsync(new("relay-add", Server: "fixture") { RelayOrigin = Origin }, CancellationToken.None);
        return await platform.SendAsync(new("relay-login", SignIn: new(Grant), Server: "fixture") { RelayOrigin = Origin }, CancellationToken.None);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.RequestUri?.AbsoluteUri != Origin + "api/v1/auth/exchange" || request.Headers.Authorization?.Parameter != Grant)
            throw new InvalidOperationException("Unexpected relay request.");
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"token":"{{new string('a', 64)}}","expiresIn":900}""", Encoding.UTF8, "application/json")
        });
    }
}

internal sealed class OfflineRelease(string state) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        HttpContent content = request.RequestUri!.Host switch
        {
            "api.github.com" => new StringContent(File.ReadAllText(Path.Combine(state, "release.json")), Encoding.UTF8, "application/json"),
            "github.com" => new StreamContent(File.OpenRead(Path.Combine(state, "asset.zip"))),
            _ => throw new InvalidOperationException("Unexpected release request."),
        };
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
    }
}
