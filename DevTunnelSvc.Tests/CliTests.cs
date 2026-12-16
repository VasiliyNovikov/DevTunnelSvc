using System.Diagnostics;
using System.Reflection;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed class CliTests
{
    [TestMethod]
    [DataRow(null)]
    [DataRow("-h")]
    [DataRow("--help")]
    public async Task HelpPrintsUsage(string? option)
    {
        var (exitCode, output, error) = await Cli.CaptureAsync(option is null ? [] : [option]);

        Assert.AreEqual(0, exitCode);
        Assert.Contains("Usage: devtunnelsvc", output);
        Assert.Contains("--version", output);
        Assert.Contains("unhost <tunnel>:<port>", output);
        Assert.DoesNotContain("stop <mapping>", output);
        Assert.DoesNotContain("service install", output);
        Assert.IsEmpty(error);
    }

    [TestMethod]
    public async Task VersionPrintsTheEmbeddedReleaseVersion()
    {
        var result = await Cli.CaptureAsync(["--version"]);

        var expected = typeof(CliApplication).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.AreEqual(0, result.Code);
        Assert.AreEqual(expected + Environment.NewLine, result.Output);
        Assert.IsEmpty(result.Error);
    }

    [TestMethod]
    public async Task UnknownArgumentFails()
    {
        var result = await Cli.CaptureAsync(["--unknown"]);
        Assert.AreNotEqual(0, result.Code);
        Assert.IsEmpty(result.Output);
        Assert.Contains("Invalid arguments", result.Error);
        Assert.DoesNotContain("Port options were removed", result.Error);
    }

    [TestMethod]
    public async Task RelayHelpDistinguishesTrustedOriginsAndSshOnlyOptions()
    {
        var add = await Cli.CaptureAsync(["server", "add", "--help"]);
        Assert.Contains("trusted relay https://host", add.Output);
        Assert.Contains("SSH server port", add.Output);
        Assert.Contains("OpenSSH private key", add.Output);
        Assert.Contains("--no-browser", add.Output);
        Assert.Contains("--no-clipboard", add.Output);
        var login = await Cli.CaptureAsync(["login", "--help"]);
        Assert.Contains("HTTPS relay", login.Output);
        Assert.Contains("without opening a browser", login.Output);
        Assert.Contains("clipboard unchanged", login.Output);
        Assert.Contains("registered server", (await Cli.CaptureAsync(["list", "--help"])).Output);
    }

    [TestMethod]
    public async Task HostAppKeepsProgramArgumentsOutOfCliParsing()
    {
        Request? request = null;
        const string target = "blue-tunnel.use2:8022";
        string[] arguments = ["a b", "", "--help", "@literal", "--", "-t", "session"];
        var executable = Environment.ProcessPath!;
        var result = await Cli.CaptureAsync(["host-app", target, "--mode", "independent", "--", executable, .. arguments],
            (r, _) => { request = r; return Task.FromResult("ok"); });
        Assert.AreEqual(0, result.Code, result.Error);
        Assert.IsNotNull(request);
        Assert.AreEqual("host-app", request.Command);
        Assert.AreEqual(8022, request.LocalPort);
        Assert.IsNotNull(request.App);
        Assert.AreEqual(executable, request.App.Executable);
        Assert.AreEqual(Environment.CurrentDirectory, request.App.WorkingDirectory);
        CollectionAssert.AreEqual(arguments, request.App.Arguments);
        Assert.AreEqual(2, (await Cli.CaptureAsync(["host-app", target, "--mode", "shared", "--", executable])).Code);
        Assert.Contains("application", (await Cli.CaptureAsync(["host-app", target, "--"])).Error);
    }

    [TestMethod]
    public async Task HostAppExplainsTheSshTargetAndRejectsUnlaunchableCommandsLocally()
    {
        var help = await Cli.CaptureAsync(["host-app", "--help"]);
        Assert.Contains("SSH_PORT", help.Output);
        Assert.Contains("authorized_keys", help.Output);
        Assert.Contains("Independent terminal", help.Output);
        const string mapping = "blue-tunnel.use2:8022:10022";
        var missing = await Cli.CaptureAsync(["host-app", mapping, "--", $"missing-{Guid.NewGuid():N}"]);
        Assert.Contains("PATH", missing.Error);
        var invalid = await Cli.CaptureAsync(["host-app", mapping, "--", Environment.ProcessPath!, "arg\0suffix"]);
        Assert.Contains("arguments", invalid.Error);
        var port = await Cli.CaptureAsync(["host-app", "blue-tunnel.use2:8022:invalid", "--", Environment.ProcessPath!]);
        Assert.Contains("TARGET_PORT", port.Error);
    }

    [TestMethod]
    public async Task SshRegistrationAndCreateUseDistinctRequestsAndKeepTheSelectedKey()
    {
        var requests = new List<Request>();
        Task<string> Record(Request r, CancellationToken ct) { requests.Add(r); return Task.FromResult("ok"); }
        var add = await Cli.CaptureAsync(["server", "add", "lab", "tunnel@[::1]", "--key", "relay.key", "--port", "2222"], Record);
        Assert.AreEqual(0, add.Code, add.Error);
        Assert.AreEqual(new SshRegistration("lab", "tunnel@[::1]", 2222, Path.GetFullPath("relay.key")), requests.Single().Registration);
        Assert.AreNotEqual(0, (await Cli.CaptureAsync(["server", "add", "lab", "tunnel@host", "--no-browser"], Record)).Code);
        Assert.AreEqual(0, (await Cli.CaptureAsync(["create", "demo", "--server", "lab"], Record)).Code);
        Assert.AreEqual(new Request("create-ssh", "demo", Server: "lab"), requests[1]);
        Assert.AreNotEqual(0, (await Cli.CaptureAsync(["create", "--server", "lab", "--region", "euw"], Record)).Code);
        Assert.AreNotEqual(0, (await Cli.CaptureAsync(["connect", "ssh/lab/..:80"], Record)).Code);
        Assert.HasCount(2, requests);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task LoginTransfersCredentialToServiceButNeverPrintsIt(bool noBrowser, bool noClipboard)
    {
        List<Request> requests = [];
        using var output = new StringWriter();
        using var error = new StringWriter();
        var saved = new DevTunnelSvc.Auth.GitHubCredential("secret", DateTimeOffset.UtcNow.AddHours(8), "private-refresh");
        var actions = Cli.NoLocalActions with
        {
            Login = (writer, options, _) =>
            {
                Assert.AreEqual(!noBrowser, options.OpenBrowser);
                Assert.AreEqual(!noClipboard, options.CopyToClipboard);
                Assert.HasCount(1, requests);
                writer.WriteLine("visit GitHub");
                return Task.FromResult(saved);
            }
        };
        List<string> args = ["login"];
        if (noBrowser) args.Add("--no-browser");
        if (noClipboard) args.Add("--no-clipboard");
        var code = await Cli.RunAsync([.. args], output, error, (r, _) =>
        {
            requests.Add(r);
            return Task.FromResult(r.Command == "login" ? "signed in" : "running");
        }, actions);
        Assert.AreEqual(0, code);
        Assert.HasCount(2, requests);
        Assert.AreEqual(new Request("status"), requests[0]);
        Assert.AreEqual(new Request("login", SignIn: saved), requests[1]);
        Assert.Contains("visit GitHub", output.ToString());
        Assert.DoesNotContain("secret", output.ToString());
        Assert.DoesNotContain("private-refresh", output.ToString());
        Assert.IsEmpty(error.ToString());
    }

    [TestMethod]
    public async Task PlatformCommandsAndCheckOnlyUpdateDispatchWithoutRemoteAccess()
    {
        List<string> called = [];
        Task<string> Record(string op) { called.Add(op); return Task.FromResult(op); }
        var actions = Cli.NoLocalActions with
        {
            Start = _ => Record("start"),
            Install = (refresh, _) => Record(refresh ? "refresh" : "install"),
            Run = (_, _) => Record("run"),
            Update = (options, _) => Record($"{(options.CheckOnly ? "check" : "apply")}{(options.Force ? "-force" : "")}")
        };
        string[][] commands = [["install"], ["install", "--refresh"], ["start"], ["run"], ["stop"],
            ["update", "--check"], ["update"], ["update", "--force"], ["update", "--force", "--check"]];
        foreach (var command in commands)
            Assert.AreEqual(0, await Cli.RunAsync(command, TextWriter.Null, TextWriter.Null, (r, _) => Record(r.Command), actions));
        Assert.AreEqual("install,refresh,start,run,shutdown,check,apply,apply-force,check-force", string.Join(',', called));
        using var error = new StringWriter();
        Assert.AreNotEqual(0, await Cli.RunAsync(["status"], TextWriter.Null, error, (_, _) => throw new OperationCanceledException()));
        Assert.Contains("cancelled", error.ToString());
    }

    [TestMethod]
    [DataRow("service install")]
    [DataRow("service start")]
    [DataRow("service run")]
    [DataRow("service stop")]
    [DataRow("service --help")]
    [DataRow("stop host:blue-tunnel.use2")]
    [DataRow("unhost")]
    public async Task RemovedOrMisusedCommandsFailWithoutContactingTheService(string command)
    {
        var result = await Cli.CaptureAsync(command.Split(' '));
        Assert.AreEqual(2, result.Code);
        Assert.Contains("Invalid arguments", result.Error);
        Assert.IsEmpty(result.Output);
    }

    [TestMethod]
    public async Task UpdateHelpDistinguishesReadOnlyChecksFromUnattendedRestarts()
    {
        var help = await Cli.CaptureAsync(["update", "--help"]);
        Assert.AreEqual(0, help.Code);
        Assert.Contains("without installing it or stopping the service", help.Output);
        Assert.Contains("Without asking, stop a running service and its mappings", help.Output);
        Assert.Contains("even if it was stopped", help.Output);
        Assert.IsEmpty(help.Error);
    }

    [TestMethod]
    [DataRow(" Yes ", true)]
    [DataRow("Y", true)]
    [DataRow("yes please", false)]
    [DataRow("", false)]
    public async Task AutoUpdateRequiresExplicitConsentBeforeEnabling(string answer, bool accepted)
    {
        List<string> requests = [];
        using var output = new StringWriter();
        using var input = new StringReader(answer);
        Assert.AreEqual(0, await Cli.RunAsync(["auto-update", "enable"], output, TextWriter.Null, (r, _) =>
        {
            requests.Add(r.Command);
            return Task.FromResult(r.Command == "auto-update-status" ? AutoUpdateConsent.Disabled : AutoUpdateConsent.Enabled);
        }, input: input));
        Assert.Contains("Active tunnel connections will be interrupted", output.ToString());
        Assert.Contains("Saved port mappings will be restored", output.ToString());
        Assert.Contains("[y/N]", output.ToString());
        Assert.Contains(accepted ? "enabled." : "not enabled.", output.ToString());
        Assert.AreEqual(accepted ? "auto-update-status,auto-update-enable" : "auto-update-status", string.Join(',', requests));
    }

    [TestMethod]
    [DataRow("enable", "auto-update-status")]
    [DataRow("disable", "auto-update-disable")]
    [DataRow("status", "auto-update-status")]
    public async Task ExistingOptInStatusAndOptOutDoNotPrompt(string verb, string expectedRequest)
    {
        using var output = new StringWriter();
        var result = verb == "disable" ? AutoUpdateConsent.Disabled : AutoUpdateConsent.Enabled;
        Assert.AreEqual(0, await Cli.RunAsync(["auto-update", verb], output, TextWriter.Null, (r, _) =>
        {
            Assert.AreEqual(new Request(expectedRequest), r);
            return Task.FromResult(result);
        }));
        Assert.AreEqual(result + Environment.NewLine, output.ToString());
    }

    [TestMethod]
    [DataRow("host blue-tunnel.use2 --tunnel-port 8080 --target-port 3000")]
    [DataRow("connect blue-tunnel.use2:8080 --listen-port=5000")]
    public async Task RemovedPortOptionsPointToTheMappingSyntax(string command)
    {
        using var errors = new StringWriter();
        Assert.AreEqual(2, await Cli.RunAsync(command.Split(' '), TextWriter.Null, errors));
        Assert.Contains("use 'host TUNNEL:PORT[:TARGET_PORT]' or 'connect TUNNEL:PORT[:LISTEN_PORT]'", errors.ToString());
    }

    [TestMethod]
    [DataRow("host", "blue-tunnel.use2:8422", 8422)]
    [DataRow("host", "blue-tunnel.use2:8422:22", 22)]
    [DataRow("connect", "blue-tunnel.use2:8422", 8422)]
    [DataRow("connect", "blue-tunnel.use2:8422:18422", 18422)]
    public Task MappingsNameTheTunnelPortAndOptionallyTheLocalPort(string command, string mapping, int localPort) =>
        AssertSendsAsync([command, mapping], new(command, "blue-tunnel.use2", 8422, localPort));

    [TestMethod]
    [DataRow("host", "blue-tunnel.use2", "Expected TUNNEL:PORT[:TARGET_PORT]")]
    [DataRow("connect", "blue-tunnel.use2:8080:5000:1", "Expected TUNNEL:PORT[:LISTEN_PORT]")]
    [DataRow("host", "blue-tunnel.use2:ssh", "Expected TUNNEL:PORT[:TARGET_PORT]")]
    [DataRow("connect", "blue-tunnel.use2:8080:-5000", "Expected TUNNEL:PORT[:LISTEN_PORT]")]
    [DataRow("host", "blue-tunnel.use2:8080:70000", "between 1 and 65535")]
    [DataRow("connect", "blue-tunnel:8080", "tunnel ID and cluster")]
    public async Task MalformedMappingsFailBeforeSendingARequest(string command, string mapping, string error)
    {
        var result = await Cli.CaptureAsync([command, mapping]);
        Assert.AreEqual(1, result.Code);
        Assert.Contains(error, result.Error);
    }

    [TestMethod]
    [DataRow("unhost", "blue-tunnel.use2:8080", "unhost", "host:blue-tunnel.use2:8080")]
    [DataRow("unhost", "host:blue-tunnel.use2:8080", "unhost", "host:blue-tunnel.use2:8080")]
    [DataRow("disconnect", "blue-tunnel.use2:8080", "disconnect-tunnel-port", "connect:blue-tunnel.use2:8080")]
    [DataRow("unhost", "connect:blue-tunnel.use2:8080", "unhost", "connect:blue-tunnel.use2:8080")]
    public Task RemovalCommandsAddTheirMappingPrefixWhenOmitted(string command, string mapping, string request, string name) =>
        AssertSendsAsync([command, mapping], new(request, name));

    [TestMethod]
    [DataRow(null, "host", null)]
    [DataRow("auto", "host-with-protocol", "auto")]
    [DataRow("HTTPS", "host-with-protocol", "https")]
    public async Task OnlyAnExplicitPortProtocolRequiresAProtocolAwareService(string? option, string operation, string? expected)
    {
        List<string> args = ["host", "blue-tunnel.use2:443:8443"];
        if (option is not null) args.AddRange(["--protocol", option]);
        await AssertSendsAsync([.. args], new(operation, "blue-tunnel.use2", 443, 8443, PortProtocol: expected));
    }

    // The command sends exactly the expected request and prints the service's reply.
    private static async Task AssertSendsAsync(string[] args, Request expected)
    {
        var result = await Cli.CaptureAsync(args, (request, _) =>
        {
            Assert.AreEqual(expected, request);
            return Task.FromResult("sent");
        });
        Assert.AreEqual(0, result.Code, result.Error);
        Assert.Contains("sent", result.Output);
    }

    [TestMethod]
    [DataRow("host", "tcp", "Unsupported port protocol")]
    [DataRow("connect", "http", "--protocol")]
    public async Task InapplicableProtocolsFailBeforeSendingARequest(string command, string protocol, string error)
    {
        var result = await Cli.CaptureAsync([command, "blue-tunnel.use2:22:9422", "--protocol", protocol]);
        Assert.AreNotEqual(0, result.Code);
        Assert.Contains(error, result.Error);
        Assert.IsEmpty(result.Output);
    }

    [TestMethod]
    public async Task DeletePassesOnlyTheNamedTunnelToTheRunningService()
    {
        Request? received = null;
        using var output = new StringWriter();
        Assert.AreEqual(0, await Cli.RunAsync(["delete", "blue-tunnel.use2"], output, TextWriter.Null, (r, _) =>
        { received = r; return Task.FromResult("deleted"); }));
        Assert.AreEqual(new Request("delete", "blue-tunnel.use2"), received);
        Assert.Contains("deleted", output.ToString());
    }

    [TestMethod]
    public async Task CreateOnlyUsesTheNewWireCommandWhenAnIdIsRequested()
    {
        List<Request> requests = [];
        Task<string> Record(Request request, CancellationToken _) { requests.Add(request); return Task.FromResult("created"); }
        string[][] commands = [["create"], ["create", "--region", "euw"], ["create", "build-vm"], ["create", "--region", "euw", "lab-host"]];
        foreach (var command in commands)
        {
            var result = await Cli.CaptureAsync(command, Record);
            Assert.AreEqual(0, result.Code, result.Error);
            Assert.AreEqual("created" + Environment.NewLine, result.Output);
        }
        CollectionAssert.AreEqual(new Request[] { new("create"), new("create-in-region", Region: "euw"),
            new("create-with-id", "build-vm"), new("create-with-id", "lab-host", Region: "euw") }, requests);
        using var help = new StringWriter();
        Assert.AreEqual(0, await Cli.RunAsync(["create", "--help"], help, TextWriter.Null, Record));
        Assert.Contains("instead of the recommended one", help.ToString());
        Assert.Contains("tunnel-id", help.ToString());
        Assert.HasCount(commands.Length, requests);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("build-vm.euw")]
    [DataRow("Bad/Id")]
    public async Task InvalidCustomIdFailsBeforeContactingTheService(string id)
    {
        var result = await Cli.CaptureAsync(["create", id]);
        Assert.AreNotEqual(0, result.Code);
        Assert.Contains("tunnel ID", result.Error);
        Assert.IsEmpty(result.Output);
    }
}

// Tests reach the CLI only through these defaults, which never touch the developer's real service or desktop.
internal static class Cli
{
#if WINDOWS
    internal static readonly WindowsPlatform Interactive = new(() => null, _ => throw new AssertFailedException("Unexpected launch."), () => []);
    internal static readonly CredentialProtection Credentials = Interactive.Credentials;
#else
    internal static readonly CredentialProtection Credentials = new LinuxPlatform("unused", "unused", (_, _) => throw new AssertFailedException("Unexpected systemctl.")).Credentials;
#endif
    internal static readonly AutoUpdateActions NoBackgroundUpdates = new(() => throw new AssertFailedException("Unexpected auto-update opt-in."),
        _ => throw new AssertFailedException("Unexpected release poll."), (_, _) => throw new AssertFailedException("Unexpected updater."), TimeProvider.System);
    internal static readonly LocalActions NoLocalActions = new(
        (_, _, _) => throw new AssertFailedException("Unexpected login."),
        (_, _) => throw new AssertFailedException("Unexpected update."),
        _ => throw new AssertFailedException("Unexpected service start."),
        (_, _) => throw new AssertFailedException("Unexpected service install."),
        (_, _) => throw new AssertFailedException("Unexpected service run."));

    internal static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        Func<Request, CancellationToken, Task<string>>? send = null, LocalActions? actions = null, TextReader? input = null) =>
        CliApplication.RunAsync(args, input ?? TextReader.Null, output, error, send ?? ((_, _) => throw new AssertFailedException("Unexpected service request.")),
            actions ?? NoLocalActions);

    internal static async Task<(int Code, string Output, string Error)> CaptureAsync(string[] args,
        Func<Request, CancellationToken, Task<string>>? send = null, LocalActions? actions = null)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await RunAsync(args, output, error, send, actions);
        return (code, output.ToString(), error.ToString());
    }

    internal static async Task<string> CompleteInShellAsync(ProcessStartInfo shell)
    {
        // The PowerShell global-tool launcher needs dotnet on PATH before the shell starts.
        shell.Environment["COMPLETION_TEST_BIN"] = AppContext.BaseDirectory;
        shell.RedirectStandardOutput = shell.RedirectStandardError = true;
        var result = await Process.RunAndCaptureTextAsync(shell);
        if (result.ExitStatus.ExitCode == 77) Assert.Inconclusive(result.StandardOutput.Trim());
        Assert.AreEqual(0, result.ExitStatus.ExitCode, result.StandardError);
        Assert.IsEmpty(result.StandardError);
        return result.StandardOutput.ReplaceLineEndings("\n");
    }
}
