using System.CommandLine;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Platform;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc;

internal readonly record struct LoginOptions(bool OpenBrowser, bool CopyToClipboard, bool Relay = false);
internal readonly record struct UpdateOptions(bool CheckOnly, bool Force, string? WorkerTag = null, int? AutoServicePid = null);

internal sealed record LocalActions(
    Func<TextWriter, LoginOptions, CancellationToken, Task<GitHubCredential>> Login,
    Func<UpdateOptions, CancellationToken, Task<string>> Update,
    Func<CancellationToken, Task<string>> Start,
    Func<bool, CancellationToken, Task<string>> Install,
    Func<TextWriter, CancellationToken, Task> Run,
    params Command[] PlatformCommands)
{
    internal Func<CancellationToken, Task<string>>? Stop { get; init; }
    internal AppElevation? Elevation { get; init; }
}

internal sealed class Commands(TextReader input, TextWriter output, TextWriter error, Func<Request, CancellationToken, Task<string>> send, LocalActions localActions)
{
    private readonly Option<bool> noBrowser = new("--no-browser") { Description = "Print the GitHub URL and one-time code without opening a browser." };
    private readonly Option<bool> noClipboard = new("--no-clipboard") { Description = "Leave the clipboard unchanged during sign-in." };

    private RootCommand CreateRoot(string[] program)
    {
        var root = new RootCommand("Control the per-user Dev Tunnels service.");
        foreach (var name in new[] { "regions", "status", "logout" })
            root.Subcommands.Add(Action(name, (_, ct) => send(new(name), ct)));
        root.Subcommands.Add(List());
        root.Subcommands.Add(Create());
        root.Subcommands.Add(Server());
        root.Subcommands.Add(Login());
        root.Subcommands.Add(RemoveMapping(host: true));
        root.Subcommands.Add(RemoveMapping(host: false));
        root.Subcommands.Add(WithName("delete", "tunnel"));
        root.Subcommands.Add(Forward(host: true));
        root.Subcommands.Add(Forward(host: false));
        root.Subcommands.Add(HostApp(program));
        AddLifetimeCommands(root);
        root.Subcommands.Add(Update());
        root.Subcommands.Add(AutoUpdate());
        root.Subcommands.Add(AutoUpdateWorker());
        foreach (var command in localActions.PlatformCommands) root.Subcommands.Add(command);
        return root;
    }

    public async Task<int> InvokeAsync(string[] args)
    {
        // Don't let System.CommandLine expand response files or interpret options in the app's argv.
        var separator = args is ["host-app", ..] ? Array.IndexOf(args, "--") : -1;
        var root = CreateRoot(separator < 0 ? [] : args[(separator + 1)..]);
        var parsed = root.Parse(separator < 0 ? args : args[..separator]);
        if (parsed.Errors.Count != 0)
        {
            error.WriteLine("Invalid arguments. " + string.Join(" ", parsed.Errors.Select(e => e.Message)) + RemovedPortOptionsHint(args));
            return 2;
        }
        return await parsed.InvokeAsync(new InvocationConfiguration
        {
            Output = output,
            Error = error,
            EnableDefaultExceptionHandler = false,
            ProcessTerminationTimeout = TimeSpan.FromSeconds(30)
        });
    }

    private Command AutoUpdate()
    {
        var command = new Command("auto-update", "Manage automatic updates from stable releases.");
        command.Subcommands.Add(Action("status", (_, ct) => send(new(AutoUpdateConsent.Status), ct)));
        command.Subcommands.Add(Action("enable", (_, ct) => AutoUpdateConsent.ChangeAsync(enable: true, send,
            (question, token) => AutoUpdateConsent.ConfirmAsync(input, output, question, token), ct)));
        command.Subcommands.Add(Action("disable", (_, ct) => send(new(AutoUpdateConsent.Disable), ct)));
        return command;
    }

    private Command AutoUpdateWorker()
    {
        var pid = new Argument<int>("service-pid");
        var tag = WorkerTagOption();
        var command = Action(AutoUpdates.Worker, (r, ct) => localActions.Update(
            new(CheckOnly: false, Force: true, WorkerTag: r.GetValue(tag), AutoServicePid: r.GetRequiredValue(pid)), ct));
        command.Hidden = true;
        command.Arguments.Add(pid);
        command.Options.Add(tag);
        return command;
    }

    private Command Update()
    {
        var check = new Option<bool>("--check") { Description = "Check for a newer release without installing it or stopping the service." };
        var force = new Option<bool>("--force") { Description = "Without asking, stop a running service and its mappings, install a newer release, and start the service, even if it was stopped." };
        var tag = WorkerTagOption();
        var command = Action("update", (r, ct) => localActions.Update(new(r.GetValue(check), r.GetValue(force), r.GetValue(tag)), ct));
        command.Options.Add(check);
        command.Options.Add(force);
        command.Options.Add(tag);
        return command;
    }

    internal static Option<string?> WorkerTagOption() => new(UpdateWorker.TagOption) { Hidden = true };

    private Command List()
    {
        var server = ServerOption();
        var list = Action("list", (r, ct) => send(r.GetValue(server) is { } name ? new("list-ssh", Server: TunnelKey.RequireName(name)) : new("list"), ct));
        list.Options.Add(server);
        return list;
    }

    private static Option<string> ServerOption() => new("--server") { Description = "Use this registered server." };

    private Command Server()
    {
        var servers = new Command("server", "Manage local SSH and HTTPS relay registrations.");
        servers.Subcommands.Add(AddServer());
        servers.Subcommands.Add(Action("list", (_, ct) => send(new("server-list"), ct)));
        var alias = new Argument<string>("name");
        var remove = Action("remove", (r, ct) => send(new("server-remove", Server: r.GetRequiredValue(alias)), ct));
        remove.Arguments.Add(alias);
        servers.Subcommands.Add(remove);
        return servers;
    }

    private Command AddServer()
    {
        var name = new Argument<string>("name");
        var destination = new Argument<string>("destination") { Description = "An SSH user@host or trusted relay https://host." };
        var key = new Option<string>("--key") { Description = "OpenSSH private key path. Defaults to ~/.ssh/id_rsa." };
        var port = new Option<int?>("--port") { Description = "SSH server port (default: 22)." };
        var add = Action("add", (r, ct) =>
        {
            var alias = TunnelKey.RequireName(r.GetRequiredValue(name));
            var address = r.GetRequiredValue(destination);
            if (address.Contains("://", StringComparison.Ordinal))
            {
                if (r.GetValue(port).HasValue || r.GetValue(key) is not null) throw new ArgumentException("--port and --key apply only to SSH servers.");
                return AddRelayAsync(alias, RelayServer.RequireOrigin(address).AbsoluteUri, r, ct);
            }
            if (r.GetValue(noBrowser) || r.GetValue(noClipboard)) throw new ArgumentException("--no-browser and --no-clipboard apply only to HTTPS relays.");
            var registration = new SshRegistration(alias, address, r.GetValue(port) ?? 22, SshServer.FromCli(r.GetValue(key)));
            return send(new("server-add") { Registration = registration }, ct);
        }, "Register an SSH server or register and sign in to a trusted HTTPS relay.");
        add.Arguments.Add(name);
        add.Arguments.Add(destination);
        add.Options.Add(key);
        add.Options.Add(port);
        add.Options.Add(noBrowser);
        add.Options.Add(noClipboard);
        return add;
    }

    private async Task<string> AddRelayAsync(string alias, string origin, ParseResult result, CancellationToken ct)
    {
        output.WriteLine(await send(new("relay-add", Server: alias) { RelayOrigin = origin }, ct));
        try { return await LoginRelayAsync(alias, origin, result, ct); }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or InvalidOperationException or IOException or InvalidDataException)
        {
            error.WriteLine($"Retry sign-in with 'devtunnelsvc login --server {alias}'.");
            throw;
        }
    }

    private Command Create()
    {
        var id = new Argument<string?>("tunnel-id") { Arity = ArgumentArity.ZeroOrOne, Description = "Choose the tunnel ID without its cluster suffix. Omit it to generate an ID." };
        var region = new Option<string>("--region") { Description = "Create the tunnel in this region instead of the recommended one. Run 'regions' to compare them." };
        var server = ServerOption();
        var command = Action("create", (r, ct) =>
        {
            var selectedRegion = r.GetValue(region);
            if (r.GetValue(server) is { } alias)
            {
                if (selectedRegion is not null) throw new ArgumentException("Choose either --server or --region, not both.");
                return send(new("create-ssh", r.GetValue(id), Server: TunnelKey.RequireName(alias)), ct);
            }
            if (r.GetValue(id) is { } tunnelId)
                return send(new("create-with-id", TunnelKey.RequireId(tunnelId), Region: selectedRegion), ct);
            return send(selectedRegion is null ? new("create") : new("create-in-region", Region: selectedRegion), ct);
        });
        command.Arguments.Add(id);
        command.Options.Add(region);
        command.Options.Add(server);
        return command;
    }

    private Command Login()
    {
        var server = new Option<string>("--server") { Description = "Sign in to this registered HTTPS relay instead of Microsoft Dev Tunnels." };
        var command = Action("login", async (r, ct) =>
        {
            if (r.GetValue(server) is { } name)
            {
                var alias = TunnelKey.RequireName(name);
                var origin = await send(new("relay-origin", Server: alias), ct);
                return await LoginRelayAsync(alias, origin, r, ct);
            }
            await send(new("status"), ct);
            var signIn = await SignInAsync(r, relay: false, ct);
            return await send(new("login", SignIn: signIn), ct);
        });
        command.Options.Add(server);
        command.Options.Add(noBrowser);
        command.Options.Add(noClipboard);
        return command;
    }

    private async Task<string> LoginRelayAsync(string alias, string origin, ParseResult result, CancellationToken ct)
    {
        output.WriteLine($"Authorize only if you trust {origin} to receive this app's GitHub access token.");
        var signIn = await SignInAsync(result, relay: true, ct);
        return await send(new("relay-login", SignIn: signIn, Server: alias) { RelayOrigin = origin }, ct);
    }

    private Task<GitHubCredential> SignInAsync(ParseResult result, bool relay, CancellationToken ct) =>
        localActions.Login(output, new(!result.GetValue(noBrowser), !result.GetValue(noClipboard), relay), ct);

    private Command WithName(string command, string argument)
    {
        var name = new Argument<string>(argument);
        var result = Action(command, (r, ct) => send(new(command, r.GetRequiredValue(name)), ct));
        result.Arguments.Add(name);
        return result;
    }

    private Command RemoveMapping(bool host)
    {
        var command = host ? "unhost" : "disconnect";
        var mapping = new Argument<string>("mapping") { Description = "TUNNEL:PORT, the tunnel and the mapping's tunnel port, for example blue-tunnel.use2:8080." };
        var result = Action(command, (r, ct) => send(Request.RemoveMapping(host, r.GetRequiredValue(mapping)), ct));
        result.Arguments.Add(mapping);
        return result;
    }

    private Command Forward(bool host)
    {
        var name = host ? "host" : "connect";
        var mapping = new Argument<string>("mapping")
        {
            Description = host
                ? "TUNNEL:PORT[:TARGET_PORT], the tunnel port to host and the local port it reaches, which defaults to PORT."
                : "TUNNEL:PORT[:LISTEN_PORT], the tunnel port to connect and the local port to listen on, which defaults to PORT."
        };
        var protocol = new Option<string>("--protocol") { Description = "Tunnel port protocol: auto, http, or https. Defaults to auto for new ports; omit to keep an existing port's protocol." };
        protocol.CompletionSources.Add(Mapping.SupportedProtocols);
        var command = Action(name, (r, ct) =>
        {
            var map = Mapping.Parse(host, r.GetRequiredValue(mapping), host ? r.GetValue(protocol) : null);
            // An older service must not silently ignore an explicitly requested protocol.
            return send(new(map.PortProtocol is null ? name : "host-with-protocol", map.Tunnel.ToString(), map.TunnelPort, map.LocalPort, PortProtocol: map.PortProtocol), ct);
        });
        command.Arguments.Add(mapping);
        if (host) command.Options.Add(protocol);
        return command;
    }

    private Command HostApp(string[] program)
    {
        var mapping = new Argument<string>("mapping") { Description = "TUNNEL:PORT[:SSH_PORT], with the SSH listener on host loopback." };
        var mode = new Option<string>("--mode") { Description = "Independent terminal per SSH client (default)." };
        var elevated = new Option<bool>("--elevated") { Description = "Request UAC and review this app and its SSH keys for this Windows sign-in." };
        mode.AcceptOnlyFromAmong("independent");
        var command = Action("host-app", (r, ct) =>
        {
            var map = Mapping.Parse(host: true, r.GetRequiredValue(mapping));
            var app = HostedApp.FromCli(program);
            if (localActions.Elevation is { } elevation && r.GetValue(elevated)) return elevation.PublishAsync(map, app, send, ct);
            return send(new("host-app", map.Tunnel.ToString(), map.TunnelPort, map.LocalPort) { App = app }, ct);
        }, "Publish an interactive SSH app. Append -- PROGRAM [ARGS...]. Uses the host user's ~/.ssh/authorized_keys.");
        command.Arguments.Add(mapping);
        command.Options.Add(mode);
        if (localActions.Elevation is not null) command.Options.Add(elevated);
        return command;
    }

    // The ports moved into the mapping argument, which now matches the TUNNEL:PORT that unhost and disconnect take.
    private static string RemovedPortOptionsHint(string[] args) =>
        args.Any(arg => arg.StartsWith("--tunnel-port", StringComparison.Ordinal) || arg.StartsWith("--target-port", StringComparison.Ordinal)
            || arg.StartsWith("--listen-port", StringComparison.Ordinal))
            ? " Port options were removed; use 'host TUNNEL:PORT[:TARGET_PORT]' or 'connect TUNNEL:PORT[:LISTEN_PORT]'." : "";

    private void AddLifetimeCommands(RootCommand root)
    {
        var refresh = new Option<bool>("--refresh") { Description = "Refresh this installation's existing startup command without enabling startup." };
        var install = Action("install", (r, ct) => localActions.Install(r.GetValue(refresh), ct), "Register the per-user service for automatic startup.");
        install.Options.Add(refresh);
        root.Subcommands.Add(install);
        root.Subcommands.Add(Action("start", (_, ct) => localActions.Start(ct), "Start the per-user service in the background."));
        root.Subcommands.Add(Action("stop", (_, ct) => localActions.Stop is { } stop ? stop(ct) : send(new("shutdown"), ct),
            "Stop the service without forgetting its mappings or sign-in."));
        var run = new Command("run", "Run the service in the foreground.");
        run.SetAction((_, ct) => localActions.Run(error, ct));
        root.Subcommands.Add(run);
    }

    private Command Action(string name, Func<ParseResult, CancellationToken, Task<string>> handler, string? description = null)
    {
        var command = new Command(name, description);
        command.SetAction(async (r, ct) => output.WriteLine(await handler(r, ct)));
        return command;
    }
}
