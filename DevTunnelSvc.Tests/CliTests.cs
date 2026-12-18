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
        Assert.Contains("--target-ip", output);
        Assert.Contains("unhost <tunnel>:<port>", output);
        Assert.Contains("NAME on the default relay or SERVER/NAME", output);
        Assert.Contains("server default", output);
        Assert.DoesNotContain("regions", output);
        Assert.DoesNotContain("--protocol", output);
        Assert.DoesNotContain("user@host", output);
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
    public async Task RelayHelpExplainsTrustedOriginsAndSignInOptions()
    {
        var add = await Cli.CaptureAsync(["server", "add", "--help"]);
        Assert.Contains("trusted relay https://host", add.Output);
        Assert.DoesNotContain("--port", add.Output);
        Assert.DoesNotContain("--key", add.Output);
        Assert.Contains("--no-browser", add.Output);
        Assert.Contains("--no-clipboard", add.Output);
        var login = await Cli.CaptureAsync(["login", "--help"]);
        Assert.Contains("HTTPS relay", login.Output);
        Assert.Contains("without opening a browser", login.Output);
        Assert.Contains("clipboard unchanged", login.Output);
        Assert.Contains("registered HTTPS relay", (await Cli.CaptureAsync(["list", "--help"])).Output);
    }

    [TestMethod]
    public async Task HostAppKeepsProgramArgumentsOutOfCliParsing()
    {
        Request? request = null;
        const string target = "lab/blue-tunnel:8022";
        string[] arguments = ["a b", "", "--help", "@literal", "--", "-t", "session"];
        var executable = Environment.ProcessPath!;
        var result = await Cli.CaptureAsync(["host-app", target, "--mode", "independent", "--", executable, .. arguments],
            (r, _) => { request = r; return Task.FromResult("ok"); });
        Assert.AreEqual(0, result.Code, result.Error);
        Assert.IsNotNull(request);
        Assert.AreEqual("host-app", request.Command);
        Assert.AreEqual("relay/lab/blue-tunnel", request.Tunnel);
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
        const string mapping = "lab/blue-tunnel:8022:10022";
        var missing = await Cli.CaptureAsync(["host-app", mapping, "--", $"missing-{Guid.NewGuid():N}"]);
        Assert.Contains("PATH", missing.Error);
        var invalid = await Cli.CaptureAsync(["host-app", mapping, "--", Environment.ProcessPath!, "arg\0suffix"]);
        Assert.Contains("arguments", invalid.Error);
        var port = await Cli.CaptureAsync(["host-app", "lab/blue-tunnel:8022:invalid", "--", Environment.ProcessPath!]);
        Assert.Contains("TARGET_PORT", port.Error);
    }

    [TestMethod]
    public async Task HostSshPublishesAnExplicitServerNotAUserSpecifiedProgram()
    {
        const string target = "lab/work:8022:10022";
        Request? published = null;
        var result = await Cli.CaptureAsync(["host-ssh", target], (request, _) =>
        {
            published = request;
            return Task.FromResult("ready");
        });
        Assert.AreEqual(0, result.Code, result.Error);
        Assert.AreEqual(new Request("host-ssh", "relay/lab/work", 8022, 10022), published);
        string[][] invalid = [["host-ssh", target, "--", "program"], ["host-ssh", target, "--elevated"],
            ["host-app", target, "--load-profile", "--", "program"], ["host-ssh", target, "--env"],
            ["host-ssh", target, "--env", "FLAG=value", "--env"]];
        foreach (var args in invalid) Assert.AreEqual(2, (await Cli.CaptureAsync(args)).Code);
        var help = (await Cli.CaptureAsync(["host-ssh", "--help"])).Output;
        Assert.Contains("authorized_keys", help);
        Assert.Contains("--load-profile", help);
        Assert.Contains("--env", help);
    }

    [TestMethod]
    [DataRow("missing-value")]
    [DataRow("=private")]
    [DataRow("1NAME=private")]
    [DataRow("BAD NAME=private")]
    [DataRow("NAME=private\0suffix")]
    [DataRow("DTS_TEST=private")]
    public async Task HostSshRejectsInvalidOrRepeatedEnvironmentNamesBeforePublishing(string assignment)
    {
        var result = await Cli.CaptureAsync(["host-ssh", "lab/work:8022", "--env", "DTS_TEST=first", "--env", assignment],
            (_, _) => throw new AssertFailedException("Unexpected publication."));
        Assert.AreNotEqual(0, result.Code);
        Assert.Contains("--env", result.Error);
        Assert.DoesNotContain("private", result.Error);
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
        const string origin = "https://relay.invalid/";
        List<string> args = ["login", "--server", "lab"];
        if (noBrowser) args.Add("--no-browser");
        if (noClipboard) args.Add("--no-clipboard");
        var code = await Cli.RunAsync([.. args], output, error, (r, _) =>
        {
            requests.Add(r);
            return Task.FromResult(r.Command == "relay-origin" ? origin : "signed in");
        }, actions);
        Assert.AreEqual(0, code);
        Assert.HasCount(2, requests);
        Assert.AreEqual(new Request("relay-origin", Server: "lab"), requests[0]);
        Assert.AreEqual(new Request("relay-login", SignIn: saved, Server: "lab") { RelayOrigin = origin }, requests[1]);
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
    [DataRow("stop host:lab/blue-tunnel")]
    [DataRow("unhost")]
    [DataRow("regions")]
    [DataRow("create web --server lab --region euw")]
    [DataRow("server add lab https://relay.invalid --key key")]
    [DataRow("server add lab https://relay.invalid --port 22")]
    [DataRow("host lab/web:80 --protocol http")]
    [DataRow("connect lab/web:80 --protocol auto")]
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
    [DataRow("host lab/blue-tunnel --tunnel-port 8080 --target-port 3000")]
    [DataRow("connect lab/blue-tunnel:8080 --listen-port=5000")]
    public async Task RemovedPortOptionsPointToTheMappingSyntax(string command)
    {
        using var errors = new StringWriter();
        Assert.AreEqual(2, await Cli.RunAsync(command.Split(' '), TextWriter.Null, errors));
        Assert.Contains("use 'host TUNNEL:PORT[:TARGET_PORT]' or 'connect TUNNEL:PORT[:LISTEN_PORT]'", errors.ToString());
    }

    [TestMethod]
    [DataRow("host", "lab/blue-tunnel:8422", 8422)]
    [DataRow("host", "lab/blue-tunnel:8422:22", 22)]
    [DataRow("connect", "lab/blue-tunnel:8422", 8422)]
    [DataRow("connect", "lab/blue-tunnel:8422:18422", 18422)]
    public Task MappingsNameTheTunnelPortAndOptionallyTheLocalPort(string command, string mapping, int localPort) =>
        AssertSendsAsync([command, mapping], new(command, "relay/lab/blue-tunnel", 8422, localPort));

    [TestMethod]
    public async Task ForwardingHelpDistinguishesTheHostTargetFromTheClientListener()
    {
        var host = await Cli.CaptureAsync(["host", "--help"]);
        Assert.Contains("TARGET_PORT", host.Output);
        Assert.Contains("--target-ip", host.Output);
        Assert.Contains("127.0.0.1", host.Output);
        var connect = await Cli.CaptureAsync(["connect", "--help"]);
        Assert.Contains("LISTEN_PORT", connect.Output);
        Assert.DoesNotContain("--target-ip", connect.Output);
    }

    [TestMethod]
    public Task ExplicitTargetUsesACommandThatLoopbackOnlyServicesWillReject() =>
        AssertSendsAsync(["host", "lab/web:8080:80", "--target-ip=::ffff:192.0.2.1"],
            new("host-ip", "relay/lab/web", 8080, 80) { TargetIp = "192.0.2.1" });

    [TestMethod]
    [DataRow("router.local")]
    [DataRow("192.168.1")]
    [DataRow("192.168.1.1:80")]
    [DataRow("[::1]:80")]
    [DataRow("fe80::1%eth0")]
    [DataRow("0.0.0.0")]
    [DataRow("::")]
    public async Task InvalidTargetIpFailsBeforeResolvingTheDefaultRelay(string address)
    {
        var result = await Cli.CaptureAsync(["host", "web:80", "--target-ip", address]);
        Assert.AreNotEqual(0, result.Code);
        Assert.Contains("--target-ip", result.Error);
        Assert.IsEmpty(result.Output);
    }

    [TestMethod]
    [DataRow("connect")]
    [DataRow("host-app")]
    [DataRow("host-ssh")]
    public async Task OnlyPlainHostAcceptsATargetIp(string command)
    {
        var result = await Cli.CaptureAsync([command, "lab/web:80", "--target-ip", "127.0.0.2"]);
        Assert.AreEqual(2, result.Code);
        Assert.Contains("--target-ip", result.Error);
    }

    [TestMethod]
    [DataRow("host", "lab/blue-tunnel", "Expected TUNNEL:PORT[:TARGET_PORT]")]
    [DataRow("connect", "lab/blue-tunnel:8080:5000:1", "Expected TUNNEL:PORT[:LISTEN_PORT]")]
    [DataRow("host", "lab/blue-tunnel:ssh", "Expected TUNNEL:PORT[:TARGET_PORT]")]
    [DataRow("connect", "lab/blue-tunnel:8080:-5000", "Expected TUNNEL:PORT[:LISTEN_PORT]")]
    [DataRow("host", "lab/blue-tunnel:8080:70000", "between 1 and 65535")]
    [DataRow("connect", "web:0", "between 1 and 65535")]
    [DataRow("host", "blue-tunnel.use2:8080", "or SERVER/NAME")]
    [DataRow("connect", "ssh/lab/web:8080", "or SERVER/NAME")]
    [DataRow("delete", "blue-tunnel.use2", "or SERVER/NAME")]
    [DataRow("unhost", "ssh/lab/web:8080", "or SERVER/NAME")]
    [DataRow("disconnect", "connect:blue-tunnel.use2:8080", "or SERVER/NAME")]
    [DataRow("connect", "lab/:8080", "lowercase")]
    [DataRow("host", "bad.alias/web:8080", "lowercase")]
    [DataRow("host", "relay/lab/web:8080", "or SERVER/NAME")]
    [DataRow("connect", "relay/lab/web:8080:5000", "or SERVER/NAME")]
    [DataRow("unhost", "host:relay/lab/web:8080", "or SERVER/NAME")]
    [DataRow("delete", "relay/relay/lab/web", "or SERVER/NAME")]
    public async Task MalformedMappingsFailBeforeSendingARequest(string command, string mapping, string error)
    {
        var result = await Cli.CaptureAsync([command, mapping]);
        Assert.AreEqual(1, result.Code);
        Assert.Contains(error, result.Error);
        Assert.IsEmpty(result.Output);
    }

    [TestMethod]
    [DataRow("unhost", "lab/blue-tunnel:8080", "unhost", "host:relay/lab/blue-tunnel:8080")]
    [DataRow("unhost", "host:lab/blue-tunnel:8080", "unhost", "host:relay/lab/blue-tunnel:8080")]
    [DataRow("disconnect", "lab/blue-tunnel:8080", "disconnect-tunnel-port", "connect:relay/lab/blue-tunnel:8080")]
    [DataRow("unhost", "connect:lab/blue-tunnel:8080", "unhost", "connect:relay/lab/blue-tunnel:8080")]
    public Task RemovalCommandsAddTheirMappingPrefixWhenOmitted(string command, string mapping, string request, string name) =>
        AssertSendsAsync([command, mapping], new(request, name));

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
    public async Task DeletePassesOnlyTheNamedTunnelToTheRunningService()
    {
        Request? received = null;
        using var output = new StringWriter();
        Assert.AreEqual(0, await Cli.RunAsync(["delete", "lab/blue-tunnel"], output, TextWriter.Null, (r, _) =>
        { received = r; return Task.FromResult("deleted"); }));
        Assert.AreEqual(new Request("delete", "relay/lab/blue-tunnel"), received);
        Assert.Contains("deleted", output.ToString());
    }

    [TestMethod]
    public async Task RelayCatalogCommandsKeepTheSelectedAliasAndOptionalName()
    {
        await AssertSendsAsync(["create"], new("relay-create"));
        await AssertSendsAsync(["create", "web"], new("relay-create", "web"));
        await AssertSendsAsync(["create", "--server", "lab"], new("relay-create", Server: "lab"));
        await AssertSendsAsync(["create", "web", "--server", "lab"], new("relay-create", "web", Server: "lab"));
        await AssertSendsAsync(["list", "--server", "other"], new("relay-list", Server: "other"));
        await AssertSendsAsync(["list"], new("relay-list"));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("build-vm.euw")]
    [DataRow("Bad/Id")]
    public async Task InvalidCustomIdFailsBeforeContactingTheService(string id)
    {
        var result = await Cli.CaptureAsync(["create", id, "--server", "lab"]);
        Assert.AreNotEqual(0, result.Code);
        Assert.Contains("lowercase", result.Error);
        Assert.IsEmpty(result.Output);
    }
}

// Tests reach the CLI only through these defaults, which never touch the developer's real service or desktop.
internal static class Cli
{
#if WINDOWS
    internal static readonly WindowsPlatform Interactive = new(() => null, _ => throw new AssertFailedException("Unexpected launch."));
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
