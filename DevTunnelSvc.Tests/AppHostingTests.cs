using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Tmds.Ssh;

namespace DevTunnelSvc.Tests;

public sealed partial class ServiceTests
{
    private string AuthorizedKeys => Path.Combine(stateDirectory.FullName, ".ssh", "authorized_keys");
    private AppAccess Access(bool managed = false) => new(stateDirectory.FullName, new(stateDirectory.FullName, managed), Cli.Credentials);
    private static CancellationTokenSource AppDeadline(int seconds = 15) => new(TimeSpan.FromSeconds(seconds));

    private TunnelService AppService(RelayServers? relays = null, bool managed = false, bool fail = false)
    {
        var providers = new TunnelProviders(fail ? new TestBackend { Fail = true } : backend, () => credential.IsSignedIn,
            new(stateDirectory.FullName), _ => backend, relays, Access(managed));
        return new(providers, credential, mappings, events.Enqueue);
    }

    private string AuthorizeTestKey()
    {
        var key = Path.Combine(stateDirectory.FullName, "identity.pem");
        stateDirectory.CreateSubdirectory(".ssh");
        using var rsa = RSA.Create(2048);
        using var pair = new Microsoft.DevTunnels.Ssh.Algorithms.Rsa.KeyPair(rsa);
        StateFile.WriteAtomically(key, Encoding.UTF8.GetBytes(rsa.ExportRSAPrivateKeyPem()));
        StateFile.WriteAtomically(AuthorizedKeys, Encoding.UTF8.GetBytes($"ssh-rsa {pair.GetPublicKeyBytes().ToBase64()} fixture\n"));
        return key;
    }

    private string KnownHosts(int port)
    {
        using var key = Access().OpenHostKey();
        var known = Path.Combine(stateDirectory.FullName, "known_hosts");
        File.WriteAllText(known, $"[127.0.0.1]:{port} {key.KeyAlgorithmName} {key.GetPublicKeyBytes().ToBase64()}\n");
        return known;
    }

    private static Task<SshClient> LoginAsync(int port, string identity, string known, CancellationToken ct, string user = "app") =>
        SshFileIdentity.WithKeyAsync(identity, async key =>
        {
            var client = new SshClient(new SshClientSettings
            {
                HostName = "127.0.0.1",
                UserName = user,
                Port = port,
                Credentials = [key],
                GlobalKnownHostsFilePaths = [],
                UserKnownHostsFilePaths = [known],
                AutoConnect = false
            });
            try { await client.ConnectAsync(ct); return client; }
            catch { client.Dispose(); throw; }
        }, ct);

    private static string[] InteractiveProgram => OperatingSystem.IsWindows()
        ? [Path.Combine(Environment.SystemDirectory, "choice.exe"), "/C", "AB", "/N", "/M", "Select"]
        : ["/usr/bin/head", "-n", "1"];

    private static async Task<RemoteProcess> StartTerminalAsync(SshClient client, CancellationToken ct)
    {
        var options = new ExecuteOptions { AllocateTerminal = true, TerminalType = "xterm-256color", TerminalSize = new(96, 26) };
        var process = await client.ExecuteShellAsync(options, ct);
        if (OperatingSystem.IsWindows()) await ReadUntilAsync(process, "Select", ct);
        return process;
    }

    private static async Task ReadUntilAsync(RemoteProcess process, string marker, CancellationToken ct)
    {
        var output = "";
        var buffer = new char[512];
        while (!output.Contains(marker, StringComparison.Ordinal))
        {
            var (_, count) = await process.ReadAsync(buffer, buffer, ct);
            Assert.IsGreaterThan(0, count, output);
            output += new string(buffer, 0, count);
            Assert.IsLessThan(8192, output.Length);
        }
    }

    [TestMethod]
    public async Task HostAppGivesConcurrentSshClientsIndependentTerminalsThroughTheRelay()
    {
        var identity = AuthorizeTestKey();
        await using var relay = await LoopbackRelay.StartAsync();
        await using var registered = OpenRelays(relay);
        await using var service = AppService(registered);
        await RegisterAsync(service, relay);
        var ct = relay.Token;
        const string tunnel = "relay/lab/terminal:8022";
        var port = LoopbackSshd.FreePort();
        using var pipe = new TestPipe(30);
        var server = pipe.ServeAsync(service, TextWriter.Null, events.Enqueue);
        try
        {
            var host = await Cli.CaptureAsync(["host-app", $"{tunnel}:{port}", "--", .. InteractiveProgram], pipe.SendAsync);
            Assert.AreEqual(0, host.Code, host.Error);
            Assert.Contains("SSH host key: SHA256:", host.Output);
            var local = LoopbackSshd.FreePort();
            var connect = await Cli.CaptureAsync(["connect", $"{tunnel}:{local}"], pipe.SendAsync);
            Assert.AreEqual(0, connect.Code, connect.Error);
            var known = KnownHosts(local);
            using var first = await LoginAsync(local, identity, known, ct);
            using var second = await LoginAsync(local, identity, known, ct);
            using var a = await StartTerminalAsync(first, ct);
            using var b = await StartTerminalAsync(second, ct);
            Assert.IsTrue(b.SetTerminalSize(new(88, 28)));
            await FinishAsync(a, "a", 1, ct);
            Assert.IsFalse(b.ExecutionAborted.IsCancellationRequested);
            await FinishAsync(b, "b", 2, ct);
            await pipe.SendAsync(Request.RemoveMapping(true, tunnel));
            Assert.IsFalse(mappings.Read().Single().Host);
            AssertPortFree(port);
        }
        finally { await pipe.StopAsync(server); }
    }

    private static async Task FinishAsync(RemoteProcess app, string answer, int code, CancellationToken ct)
    {
        await app.WriteAsync(OperatingSystem.IsWindows() ? answer : answer + "\r", ct);
        var (output, _) = await app.ReadToEndAsStringAsync(ct);
        if (!OperatingSystem.IsWindows()) Assert.Contains(answer, output);
        Assert.AreEqual(OperatingSystem.IsWindows() ? code : 0, await app.GetExitCodeAsync(ct), output);
    }

    private static void AssertPortFree(int port)
    {
        using var probe = new TcpListener(IPAddress.Loopback, port);
        probe.Start();
    }

    private static Request AppRequest(int port) => Host with
    {
        Command = "host-app",
        LocalPort = port,
        App = HostedApp.FromCli(InteractiveProgram)
    };

    private async Task<string> PublishAppAsync(TunnelService service, int port, CancellationToken ct, params string[] program)
    {
        await SignInAsync(service, "fixture", ct);
        var request = AppRequest(port);
        if (program.Length > 0) request = request with { App = HostedApp.FromCli(program) };
        await service.ExecuteAsync(request, ct);
        return KnownHosts(port);
    }

    private async Task<(int Port, string Key, string Hosts)> PrepareAppAsync(TunnelService service, CancellationToken ct, params string[] program)
    {
        var port = LoopbackSshd.FreePort();
        var key = AuthorizeTestKey();
        return (port, key, await PublishAppAsync(service, port, ct, program));
    }

    [TestMethod]
    public async Task AppRestoresItsHostIdentityAndStopsExistingSessionsOnRemoval()
    {
        using var limit = AppDeadline(20);
        var ct = limit.Token;
        var identity = AuthorizeTestKey();
        var port = LoopbackSshd.FreePort();
        string known;
        await using (var service = AppService())
        {
            known = await PublishAppAsync(service, port, ct);
            var registered = backend.Sessions.Single().Map;
            Assert.IsNull(registered.App);
            Assert.AreEqual("auto", registered.PortProtocol);
            Assert.AreEqual(port, registered.LocalPort);
            CollectionAssert.AreEqual(InteractiveProgram[1..], mappings.Read().Single().App!.Arguments);
        }
        AssertPortFree(port);
        await using var restored = AppService();
        while ((await restored.ExecuteAsync(new("status"), ct)).Contains("Restoring", StringComparison.Ordinal))
            await Task.Delay(10, ct);
        using var client = await LoginAsync(port, identity, known, ct);
        using var terminal = await StartTerminalAsync(client, ct);
        await restored.ExecuteAsync(Request.RemoveMapping(true, "blue-tunnel.use2:8080"), ct).WaitAsync(ct);
        while (!terminal.ExecutionAborted.IsCancellationRequested) await Task.Delay(10, ct);
        Assert.IsEmpty(mappings.Read());
        AssertPortFree(port);
    }

    [TestMethod]
    public async Task AppRejectsOtherUsersCommandsForwardingAndRevokedKeys()
    {
        using var limit = AppDeadline();
        var ct = limit.Token;
        await using var service = AppService();
        var (port, identity, known) = await PrepareAppAsync(service, ct);
        async Task DeniedAsync(Func<SshClient, Task> request)
        {
            using var client = await LoginAsync(port, identity, known, ct);
            await Assert.ThrowsAsync<SshException>(() => request(client));
        }
        await Assert.ThrowsAsync<SshConnectionException>(() => LoginAsync(port, identity, known, ct, "other"));
        await DeniedAsync(client => client.ExecuteAsync("not-the-hosted-app", ct));
        await DeniedAsync(client => client.ExecuteShellAsync(ct));
        await DeniedAsync(client => client.ExecuteSubsystemAsync("sftp", ct));
        await DeniedAsync(client => client.OpenTcpConnectionAsync("127.0.0.1", port, ct));
        File.WriteAllText(AuthorizedKeys, "no-pty " + File.ReadAllText(AuthorizedKeys));
        await Assert.ThrowsAsync<SshConnectionException>(() => LoginAsync(port, identity, known, ct));
        Assert.DoesNotContain(InteractiveProgram[0], string.Join('\n', events));
    }

    [TestMethod]
    public async Task AppCannotPublishWithoutKeysOrTakeAnotherTargetOrRunAsServiceIdentity()
    {
        var port = LoopbackSshd.FreePort();
        var request = AppRequest(port);
        var ct = CancellationToken.None;
        await credential.ReplaceAsync(new("fixture"), ct);
        await using var service = AppService();
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => service.ExecuteAsync(request, ct));
        AuthorizeTestKey();
        await using var managed = AppService(managed: true);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => managed.ExecuteAsync(request, ct));
        using (var occupied = new TcpListener(IPAddress.Loopback, port))
        {
            occupied.Start();
            await Assert.ThrowsExactlyAsync<SocketException>(() => service.ExecuteAsync(request, ct));
        }
        await using var failed = AppService(fail: true);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => failed.ExecuteAsync(request, ct));
        AssertNoMappings(backend);
        AssertPortFree(port);
    }

    [TestMethod]
    public async Task AppReportsTerminationOfTheSelectedPty()
    {
        await using var service = AppService();
        using var limit = AppDeadline();
        var ct = limit.Token;
        var (port, key, hosts) = await PrepareAppAsync(service, ct);
        using var client = await LoginAsync(port, key, hosts, ct);
        using var app = await StartTerminalAsync(client, ct);
        if (OperatingSystem.IsLinux())
        {
            await app.WriteAsync("ready", ct);
            app.WriteEof();
            await ReadUntilAsync(app, "ready", ct);
            Assert.IsTrue(app.SendSignal("INT"));
            Assert.AreEqual("INT", (await app.GetExitStatusAsync(ct)).ExitSignal);
        }
        else
        {
            app.WriteEof();
            Assert.IsTrue(app.SendSignal("TERM"));
            Assert.AreNotEqual(0, await app.GetExitCodeAsync(ct));
        }
    }

    [TestMethod]
    public async Task AppAcceptsAnOpenSshClientWithAnEd25519KeyAndAllocatesATty()
    {
        RequireOpenSshFixture();
        using var limit = AppDeadline();
        var ct = limit.Token;
        var identity = Path.Combine(stateDirectory.CreateSubdirectory(".ssh").FullName, "id_ed25519");
        await LoopbackSshd.KeygenAsync(identity, "ed25519", ct);
        File.Copy(identity + ".pub", AuthorizedKeys);
        var port = LoopbackSshd.FreePort();
        await using var service = AppService();
        var hosts = await PublishAppAsync(service, port, ct, "tty");
        var info = new ProcessStartInfo("ssh", (string[])["-F", "none", "-tt", "-o", "IdentityAgent=none",
            "-o", "IdentitiesOnly=yes", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", $"UserKnownHostsFile={hosts}", "-o", "GlobalKnownHostsFile=none", "-i", identity,
            "-p", port.ToString(CultureInfo.InvariantCulture), "app@127.0.0.1"])
        { RedirectStandardError = true, RedirectStandardOutput = true };
        var result = await Process.RunAndCaptureTextAsync(info, ct);
        Assert.AreEqual(0, result.ExitStatus.ExitCode, result.StandardError);
        Assert.Contains("/dev/pts/", result.StandardOutput);
    }

    [TestMethod]
    public async Task AppAllowsTmuxToShareANamedSessionBetweenIndependentClients()
    {
        RequireOpenSshFixture();
        if (!File.Exists("/usr/bin/tmux")) Assert.Inconclusive("Install tmux in the disposable Linux fixture.");
        using var limit = AppDeadline(25);
        var ct = limit.Token;
        var socket = Path.Combine(stateDirectory.FullName, "tmux");
        await using var service = AppService();
        var (port, key, hosts) = await PrepareAppAsync(service, ct, "tmux", "-S", socket, "-f", "/dev/null",
            "new-session", "-A", "-s", "together", "/usr/bin/cat");
        using var one = await LoginAsync(port, key, hosts, ct);
        using var first = await StartTerminalAsync(one, ct);
        await ReadUntilAsync(first, "together", ct);
        using var two = await LoginAsync(port, key, hosts, ct);
        using var second = await StartTerminalAsync(two, ct);
        await ReadUntilAsync(second, "together", ct);
        Assert.IsTrue(second.SetTerminalSize(new(82, 25)));
        await VerifyTmuxSizesAsync(socket, ct);
        await first.WriteAsync("both-clients\r", ct);
        await ReadUntilAsync(second, "both-clients", ct);
        await second.WriteAsync("\u0004", ct);
        Assert.AreEqual(0, await first.GetExitCodeAsync(ct));
    }

    private static async Task VerifyTmuxSizesAsync(string socket, CancellationToken ct)
    {
        var info = new ProcessStartInfo("tmux", (string[])["-S", socket, "list-clients", "-F", "#{client_width}x#{client_height}"])
        { RedirectStandardOutput = true, RedirectStandardError = true };
        while (true)
        {
            var sizes = await Process.RunAndCaptureTextAsync(info, ct);
            Assert.AreEqual(0, sizes.ExitStatus.ExitCode, sizes.StandardError);
            if (sizes.StandardOutput.Contains("82x25", StringComparison.Ordinal))
            {
                Assert.Contains("96x26", sizes.StandardOutput);
                return;
            }
            await Task.Delay(25, ct);
        }
    }

    private static void RequireOpenSshFixture()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("DEVTUNNELSVC_TEST_SSHD") != "1")
            Assert.Inconclusive("Use the disposable Linux OpenSSH fixture.");
    }
}
