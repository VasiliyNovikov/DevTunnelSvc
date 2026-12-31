using System.CommandLine;
using System.Diagnostics;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Platform;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc;

internal interface IHostPlatform
{
    CredentialProtection Credentials { get; }
    LoginDesktop Desktop { get; }
    bool ProbeBeforeLaunch { get; }
    ControlPipe Endpoint => new(Control.PipeName);
    Task<string> SendAsync(Request request, CancellationToken ct) => Control.SendAsync(request, Endpoint, ct);
    Func<UpdateOptions, CancellationToken, Task<string>>? NativeUpdate => null;
    AppElevation? AppElevation => null;
    SshPrograms.Factory CreateSshServer { get; }
    Task LaunchServiceAsync(CancellationToken ct);
    Task<string> StopAsync(Func<CancellationToken, Task<string>> stopForeground, CancellationToken ct) => stopForeground(ct);
    void RequireForegroundAllowed() { }
    Task InstallAsync(string executable, bool refreshOnly, CancellationToken ct);
    ProcessStartInfo AutoUpdateProcess(string executable, string pid);
    bool IsPublished(string executable);
    IDisposable? RegisterShutdown(CancellationTokenSource lifetime) => null;
}

internal sealed class CliApplication(IHostPlatform platform)
{
    private const string Usage = """
        Usage: devtunnelsvc <command> [options]
          install [--refresh]             Register for automatic startup, or refresh an existing registration without enabling it
          start                           Start the service in the background
          run                             Run the service in the foreground
          stop                            Stop the service and keep saved mappings and sign-in
          login [--server <name>] [--no-browser] [--no-clipboard]  Sign in to a registered relay with GitHub
          logout                          Forget all mappings and remove saved GitHub sign-ins
          server add [<name>] <https://host> [--no-browser] [--no-clipboard]
                                          Register and sign in to a trusted relay; the first becomes the default
          server list                     List all relay registrations and mark the default
          server default [<name>]          Show or change the default relay
          server remove [<name>]           Remove the default or named registration
          create [<name>] [--server <name>]  Create a named or generated tunnel
          delete <tunnel>                 Delete an owned tunnel
          list [--server <name>]          List tunnels on the default or named relay
          host <tunnel>:<port>[:<target-port>] [--target-ip <ip>]
                                          Forward to the target IP (default 127.0.0.1)
          connect <tunnel>:<port>[:<listen-port>]
                                          Use NAME on the default relay or SERVER/NAME; local port defaults to tunnel port
          host-app <tunnel>:<port>[:<ssh-port>] [--mode independent] -- <program> [args...]
                                          Run one interactive app per authorized SSH client
          host-ssh <tunnel>:<port>[:<ssh-port>] [--load-profile] [--env NAME=VALUE]...
                                          Grant SSH shell, command and optional system SFTP access as this user
          status                          Show active and restoring mappings on all relays
          unhost <tunnel>:<port>          Stop hosting and forget a host mapping
          disconnect <tunnel>:<port>      Close and forget a client connection
          update [--check] [--force]      Check or install a newer release; --force also stops and starts the service without asking
          auto-update status|enable|disable  Manage unattended stable updates for this user
          --version                       Print the embedded release version
        """;

    internal static string Version => ServiceLifetime.ApplicationVersion;
    private static readonly HttpClient Http = GitHubOAuth.CreateClient();

    // Only the native entry points call this overload. Test callers supply their own pipe and actions.
    public Task<int> RunAsync(string[] args, TrayLifetime.Factory? createTray = null, params Command[] platformCommands)
    {
        // Installed start/status probes have redirected stdout and must not consume a user's notice.
        if (!Console.IsOutputRedirected && !Console.IsErrorRedirected)
            CliUpdate.ShowPending(args, static () => InstanceLease.DefaultDirectory, Console.Error);

        Task<string> Send(Request request, CancellationToken ct) => platform.SendAsync(request, ct);
        var actions = new LocalActions(LoginAsync, (options, ct) => (platform.NativeUpdate ?? UpdateAsync)(options, ct),
            ct => ServiceLifetime.StartAsync(platform.ProbeBeforeLaunch, t => Send(new("status"), t), platform.LaunchServiceAsync, ct),
            (refresh, ct) => UpdateInstallation.FinishInstallAsync(ServiceLifetime.ApplicationExecutable(), InstanceLease.DefaultDirectory, platform.InstallAsync, refresh, ct),
            (log, ct) =>
            {
                platform.RequireForegroundAllowed();
                return RunServiceAsync(log, ct, createTray);
            }, platformCommands)
        {
            Stop = ct => platform.StopAsync(t => Send(new("shutdown"), t), ct),
            Elevation = platform.AppElevation
        };
        return RunAsync(args, Console.In, Console.Out, Console.Error, Send, actions);
    }

    public Task RunServiceAsync(TextWriter log, CancellationToken ct, TrayLifetime.Factory? tray = null, bool serveDesktop = false) =>
        ServiceLifetime.RunAsync(log, Control.PipeName, InstanceLease.DefaultDirectory,
            ServiceLifetime.UserHome with { CreateServer = platform.CreateSshServer }, BackgroundUpdates, platform.Credentials,
            RelayTransport.CreateClient, ct, tray, platform.RegisterShutdown, serveDesktop, platform.AppElevation);

    internal static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output, TextWriter error,
        Func<Request, CancellationToken, Task<string>> send, LocalActions actions)
    {
        if (args is [] or ["-h"] or ["--help"])
        {
            output.WriteLine(Usage);
            if (actions.Elevation is not null)
            {
                output.WriteLine("  host-app --elevated             Approve an elevated app and SSH keys for this Windows sign-in");
                output.WriteLine("  host-ssh --elevated             Approve full administrator SSH access for this Windows sign-in");
            }
            foreach (var command in actions.PlatformCommands.Where(c => !c.Hidden))
                output.WriteLine($"  {command.Name,-32}{command.Description}");
            return 0;
        }

        if (args is ["--version"])
        {
            output.WriteLine(Version);
            return 0;
        }

        if (args is ["service", ..] && !actions.PlatformCommands.Any(command => command.Name == "service"))
        {
            error.WriteLine("Invalid arguments. The 'service' prefix was removed. Use 'devtunnelsvc install', 'start', 'run', or 'stop' directly.");
            return 2;
        }

        try { return await new Commands(input, output, error, send, actions).InvokeAsync(args); }
        catch (OperationCanceledException) { error.WriteLine("Operation cancelled or timed out."); return 1; }
        catch (Exception ex) { error.WriteLine(AppLog.Detail(ex)); return 1; }
    }

    private Task<GitHubCredential> LoginAsync(TextWriter output, LoginOptions options, CancellationToken ct) =>
        new DeviceLogin(Http, Task.Delay, options.OpenBrowser ? platform.Desktop.OpenAsync : null,
            options.CopyToClipboard ? platform.Desktop.CopyUserCodeAsync : null).SignInAsync(output, ct);

    private Task<string> UpdateAsync(UpdateOptions options, CancellationToken ct) =>
        new CliUpdate(Http, Version, GetUpdateInstallation).RunAsync(options, ct);

    internal UpdateInstallation GetUpdateInstallation()
    {
        RequireSingleFileUpdate();
        return new(ServiceLifetime.ApplicationExecutable(), InstanceLease.DefaultDirectory, platform.Endpoint, ServiceLifetime.ExitCodeAsync, UpdateWorker.ParentClosed);
    }

    private AutoUpdateActions BackgroundUpdates => new(RequireSingleFileUpdate,
        ct => new ReleaseUpdate(Http).FindNewerAsync(Version, ct),
        (pid, ct) => AutoUpdateLauncher.LaunchAsync(platform, ServiceLifetime.ApplicationExecutable(), pid, ct), TimeProvider.System);

    internal void RequireSingleFileUpdate()
    {
        if (!platform.IsPublished(ServiceLifetime.ApplicationExecutable()))
            throw new InvalidOperationException("Only a published single-file executable can self-update.");
    }
}
