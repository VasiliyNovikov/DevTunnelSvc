using System.CommandLine;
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
}

internal sealed class Commands(TextReader input, TextWriter output, TextWriter error, Func<Request, CancellationToken, Task<string>> send, LocalActions localActions)
{
    public async Task<int> InvokeAsync(string[] args)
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
        root.Subcommands.Add(Forward(true));
        root.Subcommands.Add(Forward(false));
        AddLifetimeCommands(root);
        root.Subcommands.Add(Update());
        root.Subcommands.Add(AutoUpdate());
        root.Subcommands.Add(AutoUpdateWorker());
        foreach (var command in localActions.PlatformCommands) root.Subcommands.Add(command);
        var parsed = root.Parse(args);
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
        command.Subcommands.Add(Action("enable", (_, ct) => AutoUpdateConsent.ChangeAsync(true, send,
            (question, token) => AutoUpdateConsent.ConfirmAsync(input, output, question, token), ct)));
        command.Subcommands.Add(Action("disable", (_, ct) => send(new(AutoUpdateConsent.Disable), ct)));
        return command;
    }

    private Command AutoUpdateWorker()
    {
        var pid = new Argument<int>("service-pid");
        var tag = WorkerTagOption();
        var command = Action(AutoUpdates.Worker, (r, ct) => localActions.Update(new(false, true, r.GetValue(tag), r.GetRequiredValue(pid)), ct));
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
        var name = new Argument<string>("name");
        var destination = new Argument<string>("destination") { Description = "An SSH user@host or trusted relay https://host." };
        var key = new Option<string>("--key") { Description = "OpenSSH private key path. Defaults to ~/.ssh/id_rsa." };
        var port = new Option<int?>("--port") { Description = "SSH server port (default: 22)." };
        var add = Action("add", (r, ct) => send(Register(TunnelKey.RequireName(r.GetRequiredValue(name)),
            r.GetRequiredValue(destination), r.GetValue(port), r.GetValue(key)), ct));
        add.Arguments.Add(name);
        add.Arguments.Add(destination);
        add.Options.Add(key);
        add.Options.Add(port);
        servers.Subcommands.Add(add);
        servers.Subcommands.Add(Action("list", (_, ct) => send(new("server-list"), ct)));
        var alias = new Argument<string>("name");
        var remove = Action("remove", (r, ct) => send(new("server-remove", Server: r.GetRequiredValue(alias)), ct));
        remove.Arguments.Add(alias);
        servers.Subcommands.Add(remove);
        return servers;
    }

    private static Request Register(string name, string destination, int? port, string? key)
    {
        if (destination.Contains("://", StringComparison.Ordinal))
        {
            if (port.HasValue || key is not null) throw new ArgumentException("--port and --key apply only to SSH servers.");
            return new("relay-add", Server: name) { RelayOrigin = RelayServer.RequireOrigin(destination).AbsoluteUri };
        }
        return new("server-add") { Registration = new(name, destination, port ?? 22, SshServer.FromCli(key)) };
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
        var noBrowser = new Option<bool>("--no-browser") { Description = "Print the GitHub URL and one-time code without opening a browser." };
        var noClipboard = new Option<bool>("--no-clipboard") { Description = "Leave the clipboard unchanged during sign-in." };
        var command = Action("login", async (r, ct) =>
        {
            var alias = r.GetValue(server);
            string? origin = null;
            if (alias is null) await send(new("status"), ct);
            else
            {
                origin = await send(new("relay-origin", Server: TunnelKey.RequireName(alias)), ct);
                output.WriteLine($"Authorize only if you trust {origin} to receive this app's GitHub access token.");
            }
            var options = new LoginOptions(!r.GetValue(noBrowser), !r.GetValue(noClipboard), Relay: alias is not null);
            var signIn = await localActions.Login(output, options, ct);
            return await send(alias is null ? new("login", SignIn: signIn) :
                new("relay-login", SignIn: signIn, Server: alias) { RelayOrigin = origin }, ct);
        });
        command.Options.Add(server);
        command.Options.Add(noBrowser);
        command.Options.Add(noClipboard);
        return command;
    }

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
