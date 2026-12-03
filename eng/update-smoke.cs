using System.Diagnostics;
using System.Globalization;
using System.Text;
using DevTunnelSvc;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;

var state = Environment.GetEnvironmentVariable("DEVTUNNELSVC_SMOKE_STATE") ?? throw new InvalidOperationException("Missing isolated state directory.");
using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
using var http = new HttpClient(new OfflineRelease(state));
return await new SmokeService(state, http, limit.Token).RunAsync(args);

internal sealed class SmokeService(string state, HttpClient http, CancellationToken token)
{
    private readonly string pipe = "DevTunnelSvc-smoke-" + Path.GetFileName(state);
    private readonly string image = Environment.ProcessPath!;

    internal async Task<int> RunAsync(string[] args)
    {
        if (args is ["smoke-pid"])
        {
            try { Console.WriteLine(await Send(new("service-pid"), token)); return 0; }
            catch (IOException ex) when (ex.InnerException is TimeoutException) { return 1; }
        }
        if (args is ["start"] && File.Exists(Path.Combine(state, "reject-start"))) return 37;
        if (args is [TrayMenu.UpdateWorker, var servicePid, ..])
            return await SmokeTray.RunAsync(args, servicePid, http, Installation, state, token);
        var update = new CliUpdate(http, DevTunnelSvc.Program.Version, Installation);
        var actions = new LocalActions((_, _, _) => throw new NotSupportedException(), update.RunAsync, StartAsync,
            _ => throw new NotSupportedException(), RunService);
        return await DevTunnelSvc.Program.RunAsync(args, Console.In, Console.Out, Console.Error, Send, actions);
    }

    private Task<string> Send(Request request, CancellationToken ct) => Control.SendAsync(request, pipe, ct);

    private Task<string> StartAsync(CancellationToken ct) => ServiceLifetime.StartAsync(true, t => Send(new("status"), t),
        t => ServiceLifetime.LaunchAsync(image, i => Process.Start(i)!.Dispose(), (_, _) => throw new NotSupportedException(), t), ct);

    private UpdateInstallation Installation()
    {
        DevTunnelSvc.Program.RequireSingleFileUpdate();
        return new(image, state, pipe, ServiceLifetime.ExitCodeAsync, UpdateWorker.ParentClosed);
    }

    private async Task RunService(TextWriter log, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, ct);
        var background = new AutoUpdateActions(DevTunnelSvc.Program.RequireSingleFileUpdate,
            t => new ReleaseUpdate(http).FindNewerAsync(DevTunnelSvc.Program.Version, t), (pid, t) => AutoUpdateLauncher.LaunchAsync(image, pid, t), Task.Delay);
        await ServiceLifetime.RunAsync(log, pipe, state, background, lifetime.Token,
            (name, writeEvent, queries, stopped) => new TrayIcon(name, writeEvent, queries, stopped,
                "DevTunnelSvc update test", _ => throw new InvalidOperationException("Unexpected launch."), RecordToast, (_, _, _) => { }));
    }

    private bool RecordToast(ShellIconData _, string title, string text)
    {
        File.AppendAllText(Path.Combine(state, "toasts"), $"{Environment.ProcessId}|{title}|{text}\n");
        return true;
    }
}

internal static class SmokeTray
{
    internal static Task<int> RunAsync(string[] args, string pid, HttpClient http, Func<UpdateInstallation> installation, string state, CancellationToken ct)
    {
        (string? Selected, string? Worker) versions = args switch
        {
            [_, _] => (null, null),
            [_, _, var version] => (version, null),
            [_, _, UpdateWorker.TagOption, var tag] => (null, tag),
            _ => throw new ArgumentException("Invalid tray worker arguments.")
        };
        return TrayApplication.RunAsync(() => new TrayUpdateUI(http, installation, (content, action) => Inspect(state, content, action))
            .RunAsync(int.Parse(pid, CultureInfo.InvariantCulture), versions.Selected, versions.Worker, ct));
    }

    private static Task<bool> Inspect(string state, TrayDialogContent content, string? action)
    {
        var dialog = new TrayDialog(content, action);
        _ = WinRT.Interop.WindowNative.GetWindowHandle(dialog);
        var copy = new FileInfo(Environment.ProcessPath!).Directory!.Name.StartsWith(".devtunnelsvc-update-", StringComparison.Ordinal);
        File.AppendAllText(Path.Combine(state, "dialogs"), $"{(copy ? "copy" : "installed")}|{action ?? "OK"}|{dialog.Title}|{content.Text.ReplaceLineEndings(" ")}\n");
        dialog.Close();
        return Task.FromResult(action is not null);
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
