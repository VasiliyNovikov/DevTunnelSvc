using System.CommandLine;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc;

internal readonly record struct LoginOptions(bool OpenBrowser, bool CopyToClipboard);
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
        var root = new RootCommand("Control the DevTunnelSvc WebSocket relay client.");
        foreach (var name in new[] { "status", "logout" })
            root.Subcommands.Add(Action(name, (_, ct) => send(new(name), ct)));
        root.Subcommands.Add(List());
        root.Subcommands.Add(Create());
        root.Subcommands.Add(Server());
        root.Subcommands.Add(Login());
        root.Subcommands.Add(RemoveMapping(host: true));
        root.Subcommands.Add(RemoveMapping(host: false));
        root.Subcommands.Add(Delete());
        root.Subcommands.Add(Forward(host: true));
        root.Subcommands.Add(Forward(host: false));
        root.Subcommands.Add(HostApp(program));
        root.Subcommands.Add(HostSsh());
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
        var list = Action("list", (r, ct) => send(new("relay-list", Server: OptionalName(r.GetValue(server))), ct));
        list.Options.Add(server);
        return list;
    }

    private static Option<string> ServerOption() => new("--server") { Description = "Use this registered HTTPS relay instead of the default." };
    private static string? OptionalName(string? value) => value is null ? null : TunnelKey.RequireName(value);
    private Task<string> DefaultServerAsync(CancellationToken ct) => send(new("server-default"), ct);

    private Command Server()
    {
        var servers = new Command("server", "Manage local HTTPS relay registrations.");
        servers.Subcommands.Add(AddServer());
        servers.Subcommands.Add(Action("list", (_, ct) => send(new("server-list"), ct)));
        servers.Subcommands.Add(ServerCommand("default", "Show the default relay or select a registered relay by name."));
        servers.Subcommands.Add(ServerCommand("remove", "Remove a registration. Omit the name to remove the default relay."));
        return servers;
    }

    private Command ServerCommand(string verb, string description)
    {
        var alias = new Argument<string?>("name") { Arity = ArgumentArity.ZeroOrOne };
        var command = Action(verb, (r, ct) => send(new("server-" + verb, Server: OptionalName(r.GetValue(alias))), ct), description);
        command.Arguments.Add(alias);
        return command;
    }

    private Command AddServer()
    {
        var first = new Argument<string>("name-or-origin") { Description = "A trusted relay https://host, or a local name followed by the origin." };
        var destination = new Argument<string?>("origin") { Arity = ArgumentArity.ZeroOrOne };
        var add = Action("add", (r, ct) =>
        {
            var value = r.GetRequiredValue(first);
            var address = r.GetValue(destination);
            var alias = address is null ? null : TunnelKey.RequireName(value);
            var origin = RelayServer.RequireOrigin(address ?? value);
            return AddRelayAsync(alias, origin.AbsoluteUri, r, ct);
        }, "Register and sign in to a trusted HTTPS relay. The first registration becomes the default.");
        add.Arguments.Add(first);
        add.Arguments.Add(destination);
        add.Options.Add(noBrowser);
        add.Options.Add(noClipboard);
        return add;
    }

    private async Task<string> AddRelayAsync(string? alias, string origin, ParseResult result, CancellationToken ct)
    {
        output.WriteLine(await send(new("relay-add", Server: alias) { RelayOrigin = origin }, ct));
        alias ??= RelayServers.InitialAlias;
        try { return await LoginRelayAsync(alias, origin, result, ct); }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or InvalidOperationException or IOException or InvalidDataException)
        {
            error.WriteLine($"Retry sign-in with 'devtunnelsvc login --server {alias}'.");
            throw;
        }
    }

    private Command Create()
    {
        var id = new Argument<string?>("name") { Arity = ArgumentArity.ZeroOrOne, Description = "Tunnel name on the relay. Omit it to generate a name." };
        var server = ServerOption();
        var command = Action("create", (r, ct) => send(new("relay-create", OptionalName(r.GetValue(id)), Server: OptionalName(r.GetValue(server))), ct));
        command.Arguments.Add(id);
        command.Options.Add(server);
        return command;
    }

    private Command Login()
    {
        var server = ServerOption();
        var command = Action("login", async (r, ct) =>
        {
            // Pin both the alias and origin before opening the browser, even if the default changes during sign-in.
            var alias = OptionalName(r.GetValue(server)) ?? await DefaultServerAsync(ct);
            var origin = await send(new("relay-origin", Server: alias), ct);
            return await LoginRelayAsync(alias, origin, r, ct);
        });
        command.Options.Add(server);
        command.Options.Add(noBrowser);
        command.Options.Add(noClipboard);
        return command;
    }

    private async Task<string> LoginRelayAsync(string alias, string origin, ParseResult result, CancellationToken ct)
    {
        output.WriteLine($"Authorize only if you trust {origin} to receive this app's GitHub access token.");
        var signIn = await localActions.Login(output, new(!result.GetValue(noBrowser), !result.GetValue(noClipboard)), ct);
        return await send(new("relay-login", SignIn: signIn, Server: alias) { RelayOrigin = origin }, ct);
    }

    private Command Delete()
    {
        var name = new Argument<string>("tunnel") { Description = "NAME on the default server or SERVER/NAME." };
        var result = Action("delete", async (r, ct) =>
        {
            var tunnel = await ResolveTunnelAsync(r.GetRequiredValue(name), ct);
            return await send(new("delete", Control.TunnelId(tunnel)), ct);
        });
        result.Arguments.Add(name);
        return result;
    }

    private Command RemoveMapping(bool host)
    {
        var command = host ? "unhost" : "disconnect";
        var mapping = new Argument<string>("mapping") { Description = "TUNNEL:PORT, for example web:8080 or azure/web:8080." };
        var result = Action(command, async (r, ct) =>
        {
            var (role, spec) = Mapping.Removal(host, r.GetRequiredValue(mapping));
            var map = await ResolveMappingAsync(role, spec, ct);
            return await send(Request.RemoveMapping(host, Mapping.NameOf(role, Control.TunnelId(map.Tunnel), map.TunnelPort)), ct);
        });
        result.Arguments.Add(mapping);
        return result;
    }

    private Command Forward(bool host)
    {
        var name = host ? "host" : "connect";
        var targetIp = new Option<string>("--target-ip") { Description = "IPv4 or IPv6 address to connect to from the host (default 127.0.0.1)." };
        var mapping = new Argument<string>("mapping")
        {
            Description = host
                ? "TUNNEL:PORT[:TARGET_PORT], the tunnel port to host and the target port it reaches, which defaults to PORT."
                : "TUNNEL:PORT[:LISTEN_PORT], the tunnel port to connect and the local port to listen on, which defaults to PORT."
        };
        var command = Action(name, async (r, ct) =>
        {
            var target = host && r.GetValue(targetIp) is { } ip ? Mapping.ParseTargetIp(ip) : null;
            var map = await ResolveMappingAsync(host, r.GetRequiredValue(mapping), ct);
            return await send(Request.Open(map with { TargetIp = target }), ct);
        });
        command.Arguments.Add(mapping);
        if (host) command.Options.Add(targetIp);
        return command;
    }

    private Command HostApp(string[] program)
    {
        var command = SshHost("host-app", "Publish an interactive SSH app. Append -- PROGRAM [ARGS...]. Uses the host user's ~/.ssh/authorized_keys.",
            (map, _) => map.WithApp(HostedApp.FromCli(program)));
        var mode = new Option<string>("--mode") { Description = "Independent terminal per SSH client (default)." };
        mode.AcceptOnlyFromAmong("independent");
        command.Options.Add(mode);
        return command;
    }

    private sealed class SshServerArguments
    {
        internal Option<bool> Profile { get; } = new("--load-profile")
        { Description = "Load PowerShell profiles or start login Bash for both shells and remote commands." };
        internal Option<string[]> Environment { get; } = new("--env")
        {
            Arity = ArgumentArity.OneOrMore,
            HelpName = "NAME=VALUE",
            Description = "Set a session environment variable. Repeat for multiple names. Do not pass secrets."
        };

        internal SshServerArguments()
        {
            Environment.Validators.Add(result =>
            {
                if (result.Tokens.Count != result.IdentifierTokenCount)
                {
                    result.AddError("Specify one NAME=VALUE for each --env.");
                    return;
                }
                try { SshOptions.ParseEnvironment(result.Tokens.Select(token => token.Value)); }
                catch (ArgumentException ex) { result.AddError(ex.Message); }
            });
        }

        internal Mapping Configure(Mapping map, ParseResult result)
        {
            var loadProfile = result.GetValue(Profile);
            var variables = result.GetValue(Environment) ?? [];
            return map.WithSshServer(loadProfile || variables.Length != 0 ? new(loadProfile, variables) : null);
        }
    }

    private Command HostSsh()
    {
        var options = new SshServerArguments();
        var command = SshHost("host-ssh", "Allow shell access, arbitrary commands and system SFTP for keys in ~/.ssh/authorized_keys.", options.Configure);
        command.Options.Add(options.Profile);
        command.Options.Add(options.Environment);
        return command;
    }

    private Command SshHost(string name, string description, Func<Mapping, ParseResult, Mapping> configure)
    {
        var mapping = new Argument<string>("mapping") { Description = "TUNNEL:PORT[:SSH_PORT], with the SSH listener on host loopback." };
        var elevated = new Option<bool>("--elevated") { Description = "Request UAC and review administrator access and SSH keys for this Windows sign-in." };
        var command = Action(name, async (r, ct) =>
        {
            var map = configure(await ResolveMappingAsync(host: true, r.GetRequiredValue(mapping), ct), r);
            if (localActions.Elevation is { } elevation && r.GetValue(elevated)) return await elevation.PublishAsync(map, send, ct);
            return await send(Request.Open(map), ct);
        }, description);
        command.Arguments.Add(mapping);
        if (localActions.Elevation is not null) command.Options.Add(elevated);
        return command;
    }

    private async Task<Mapping> ResolveMappingAsync(bool host, string spec, CancellationToken ct)
    {
        var (name, tunnelPort, localPort) = Mapping.ParsePorts(host, spec);
        return new(host, await ResolveTunnelAsync(name, ct), tunnelPort, localPort);
    }

    // A shorthand is only a CLI convenience. Approval, persistence and recovery always use the full ID.
    private async Task<TunnelKey> ResolveTunnelAsync(string name, CancellationToken ct) =>
        RelayApi.IsName(name) ? TunnelKey.Relay(await DefaultServerAsync(ct), name) : TunnelKey.Parse(name);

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
