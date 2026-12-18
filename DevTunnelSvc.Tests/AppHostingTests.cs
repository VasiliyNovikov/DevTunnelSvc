using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Microsoft.DevTunnels.Ssh.Events;
using Microsoft.DevTunnels.Ssh.IO;
using Microsoft.DevTunnels.Ssh.Messages;
using Org.BouncyCastle.Math.EC.Rfc8032;
using Tmds.Ssh;
using SshBuffer = Microsoft.DevTunnels.Ssh.Buffer;

namespace DevTunnelSvc.Tests;

public sealed partial class ServiceTests
{
    private string AuthorizedKeys => Path.Combine(stateDirectory.FullName, ".ssh", "authorized_keys");
    private AppAccess Access(bool managed = false) =>
        new(stateDirectory.FullName, new(stateDirectory.FullName, managed) { CreateServer = (home, options) => new NativeSshServer(home, options) }, Cli.Credentials);
    private static CancellationTokenSource AppDeadline(int seconds = 15) => new(TimeSpan.FromSeconds(seconds));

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

    private sealed class TestIdentity(RSA rsa) : PrivateKeyCredential(_ => ValueTask.FromResult(new Key(rsa)), "terminal-test");

    private static async Task<SshClient> LoginAsync(int port, string identity, string known, CancellationToken ct, string user = "app")
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(await File.ReadAllTextAsync(identity, ct));
        var client = new SshClient(new SshClientSettings
        {
            HostName = "127.0.0.1",
            UserName = user,
            Port = port,
            Credentials = [new TestIdentity(rsa)],
            GlobalKnownHostsFilePaths = [],
            UserKnownHostsFilePaths = [known],
            AutoConnect = false
        });
        try { await client.ConnectAsync(ct); return client; }
        catch { client.Dispose(); throw; }
    }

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
    public Task HostAppGivesConcurrentSshClientsIndependentTerminalsThroughTheRelay() => WithRelayServiceAsync(async (relay, _, service) =>
    {
        var identity = AuthorizeTestKey();
        await RegisterAsync(service, relay);
        var ct = relay.Token;
        const string tunnel = "lab/terminal:8022";
        var port = appPorts.Reserve();
        using var pipe = new TestPipe(30);
        var server = pipe.ServeAsync(service, TextWriter.Null, events.Enqueue);
        try
        {
            var host = await Cli.CaptureAsync(["host-app", $"{tunnel}:{port}", "--", .. InteractiveProgram], pipe.SendAsync);
            Assert.AreEqual(0, host.Code, host.Error);
            Assert.Contains($"{tunnel} -> localhost:{port} (SSH app)", host.Output);
            Assert.Contains("SSH host key: SHA256:", host.Output);
            var local = appPorts.Reserve();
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
            await pipe.SendAsync(Request.RemoveMapping(true, $"host:{tunnel}"));
            Assert.IsFalse(mappings.Read().Single().Host);
            Assert.DoesNotContain("SSH app", await pipe.SendAsync(new("status")));
            AssertPortFree(port);
        }
        finally { await pipe.StopAsync(server); }
    });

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
        var port = appPorts.Reserve();
        var key = AuthorizeTestKey();
        return (port, key, await PublishAppAsync(service, port, ct, program));
    }

    [TestMethod]
    public async Task AppRestoresItsHostIdentityAndStopsExistingSessionsOnRemoval()
    {
        using var limit = AppDeadline(20);
        var ct = limit.Token;
        var identity = AuthorizeTestKey();
        var port = appPorts.Reserve();
        string known;
        await using (var service = CreateService(backend))
        {
            known = await PublishAppAsync(service, port, ct);
            var registered = backend.Sessions.Single().Map;
            Assert.IsNull(registered.App);
            Assert.AreEqual(port, registered.LocalPort);
            CollectionAssert.AreEqual(InteractiveProgram[1..], mappings.Read().Single().App!.Arguments);
        }
        AssertPortFree(port);
        var ready = NextEvent("Restored host mapping.");
        await using var restored = CreateService(backend);
        await ready.WaitAsync(ct);
        using var client = await LoginAsync(port, identity, known, ct);
        using var terminal = await StartTerminalAsync(client, ct);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observe = terminal.ExecutionAborted.Register(() => aborted.TrySetResult());
        await restored.ExecuteAsync(Request.RemoveMapping(host: true, "host:relay/lab/blue-tunnel:8080"), ct).WaitAsync(ct);
        await aborted.Task.WaitAsync(ct);
        Assert.IsTrue(backend.Sessions.All(session => session.Disposed));
        Assert.IsEmpty(mappings.Read());
        AssertPortFree(port);
    }

    [TestMethod]
    public async Task AppRejectsOtherUsersCommandsForwardingAndRevokedKeys()
    {
        using var limit = AppDeadline();
        var ct = limit.Token;
        await using var service = CreateService(backend);
        var (port, identity, known) = await PrepareAppAsync(service, ct);
        Task DeniedAsync(Func<SshClient, Task> request) => AssertRequestDeniedAsync(port, identity, known, request, ct);
        await Assert.ThrowsAsync<SshConnectionException>(() => LoginAsync(port, identity, known, ct, "other"));
        await DeniedAsync(client => client.ExecuteAsync("not-the-hosted-app", ct));
        await DeniedAsync(client => client.ExecuteAsync("not-the-hosted-app", new ExecuteOptions { AllocateTerminal = true }, ct));
        await DeniedAsync(client => client.ExecuteShellAsync(ct));
        await DeniedAsync(client => client.ExecuteSubsystemAsync("sftp", ct));
        await DeniedAsync(client => client.OpenTcpConnectionAsync("127.0.0.1", port, ct));
        File.WriteAllText(AuthorizedKeys, "no-pty " + File.ReadAllText(AuthorizedKeys));
        await Assert.ThrowsAsync<SshConnectionException>(() => LoginAsync(port, identity, known, ct));
        Assert.DoesNotContain(InteractiveProgram[0], string.Join('\n', events));
    }

    private static async Task AssertRequestDeniedAsync(int port, string identity, string known,
        Func<SshClient, Task> request, CancellationToken ct)
    {
        using var client = await LoginAsync(port, identity, known, ct);
        await Assert.ThrowsAsync<SshException>(() => request(client));
    }

    [TestMethod]
    public async Task UnknownRelayCannotAcquireTheApplicationHostIdentity()
    {
        AuthorizeTestKey();
        await using var relays = new RelayServers(stateDirectory.FullName, Cli.Credentials, http, http, TimeProvider.System, RecordEvent);
        await using var service = CreateService(relays);
        var request = AppRequest(appPorts.Reserve());
        var failure = await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.ExecuteAsync(request, CancellationToken.None));
        Assert.Contains("server list", failure.Message);
        Assert.IsFalse(File.Exists(Path.Combine(stateDirectory.FullName, "app-host-key")));
        Assert.IsEmpty(mappings.Read());
    }

    [TestMethod]
    public async Task AppCannotPublishWithoutKeysOrTakeAnotherTargetOrRunAsServiceIdentity()
    {
        var port = appPorts.Reserve();
        var request = AppRequest(port);
        var ct = CancellationToken.None;
        await using var service = await SignedInServiceAsync("fixture");
        var missing = await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => service.ExecuteAsync(request, ct));
        Assert.Contains("authorized_keys", missing.Message);
        AuthorizeTestKey();
        await using var managed = CreateService(backend, managed: true);
        var wrongIdentity = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => managed.ExecuteAsync(request, ct));
        Assert.Contains("per-user service", wrongIdentity.Message);
        using (var occupied = new TcpListener(IPAddress.Loopback, port))
        {
            occupied.Start();
            await Assert.ThrowsExactlyAsync<SocketException>(() => service.ExecuteAsync(request, ct));
        }
        backend.Fail = true;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ExecuteAsync(request, ct));
        AssertNoMappings(backend);
        AssertPortFree(port);
    }

    [TestMethod]
    public async Task AppRegistrationRequiresLocalAbsolutePathsAndAValidArgumentVector()
    {
        await using var service = CreateService(backend);
        var request = AppRequest(appPorts.Reserve());
        var app = request.App!;
        async Task RejectAsync(HostedApp? invalid, string reason)
        {
            var error = await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
                service.ExecuteAsync(request with { App = invalid }, CancellationToken.None));
            Assert.Contains(reason, error.Message);
        }
        await RejectAsync(null, "application");
        await RejectAsync(app with { Executable = "relative" }, "absolute");
        await RejectAsync(app with { WorkingDirectory = "." }, "absolute");
        await RejectAsync(app with { Executable = app.Executable + "\0other" }, "absolute");
        await RejectAsync(app with { WorkingDirectory = app.WorkingDirectory + "\0" }, "absolute");
        await RejectAsync(app with { Arguments = ["one", null!] }, "arguments");
        await RejectAsync(app with { Arguments = ["one\0two"] }, "arguments");
        AssertNoMappings(backend);
    }

    [TestMethod]
    public async Task AppDoesNotPublishIfTheExecutableOrWorkingDirectoryDisappears()
    {
        using var deadline = AppDeadline();
        var ct = deadline.Token;
        var request = AppRequest(appPorts.Reserve());
        var absent = Path.Combine(stateDirectory.FullName, "absent.exe");
        await using var service = await SignedInServiceAsync("test");
        AuthorizeTestKey();
        Task Publish(HostedApp app) => service.ExecuteAsync(request with { App = app }, ct);
        var configured = request.App!;
        var cwd = await Assert.ThrowsExactlyAsync<DirectoryNotFoundException>(() => Publish(configured with { WorkingDirectory = absent }));
        Assert.Contains("working directory", cwd.Message);
        var missing = configured with { Executable = absent };
        Assert.Contains("executable", (await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => Publish(missing))).Message);
        if (!OperatingSystem.IsWindows())
        {
            StateFile.WriteAtomically(absent, []);
            Assert.Contains("not executable", (await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => Publish(missing))).Message);
            File.SetUnixFileMode(absent, StateFile.OwnerFile | UnixFileMode.UserExecute);
            missing.RequireAvailable();
        }
        AssertNoMappings(backend);
        AssertPortFree(request.LocalPort);
    }

    [TestMethod]
    public void AppKeyStorageRejectsInsecurePermissionsAndLinks()
    {
        if (OperatingSystem.IsWindows()) return;
        AuthorizeTestKey();
        var access = Access();
        using var first = access.OpenHostKey();
        var hostKey = Path.Combine(stateDirectory.FullName, "app-host-key");
        var folder = Path.GetDirectoryName(AuthorizedKeys)!;
        void RejectPermission(string path, UnixFileMode extra, string reason)
        {
            var mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, mode | extra);
            Assert.Contains(reason, Assert.ThrowsExactly<UnauthorizedAccessException>(() => access.OpenHostKey()).Message);
            File.SetUnixFileMode(path, mode);
        }
        RejectPermission(AuthorizedKeys, UnixFileMode.OtherWrite, "write");
        RejectPermission(folder, UnixFileMode.GroupWrite, "write");
        RejectPermission(hostKey, UnixFileMode.GroupRead, "0600");
        foreach (var path in new[] { hostKey, AuthorizedKeys })
        {
            File.Move(path, path + ".real");
            File.CreateSymbolicLink(path, path + ".real");
            Assert.ThrowsExactly<IOException>(() => access.OpenHostKey());
            File.Delete(path);
            File.Move(path + ".real", path);
        }
        Directory.Move(folder, folder + ".real");
        Directory.CreateSymbolicLink(folder, folder + ".real");
        Assert.ThrowsExactly<IOException>(() => access.OpenHostKey());
    }

    [TestMethod]
    public void AppNeverReplacesADamagedHostKeyOrUsesAnInvalidAuthorizationFile()
    {
        AuthorizeTestKey();
        var grant = File.ReadAllText(AuthorizedKeys);
        var access = Access();
        File.WriteAllText(AuthorizedKeys, $"# not a grant\nno-pty {grant}ssh-rsa invalid!\n");
        Assert.Contains("No plain", Assert.ThrowsExactly<InvalidDataException>(() => access.OpenHostKey()).Message);
        const int limit = 256 * 1024;
        File.WriteAllText(AuthorizedKeys, grant.PadRight(limit));
        using var first = access.OpenHostKey();
        File.AppendAllText(AuthorizedKeys, "\n");
        Assert.Contains("size limit", Assert.ThrowsExactly<InvalidDataException>(() => access.OpenHostKey()).Message);
        File.WriteAllText(AuthorizedKeys, grant);
        var hostKey = Path.Combine(stateDirectory.FullName, "app-host-key");
        foreach (var length in new[] { 0, 16385 })
        {
            File.WriteAllBytes(hostKey, new byte[length]);
            Assert.Contains("host key size", Assert.ThrowsExactly<InvalidDataException>(() => access.OpenHostKey()).Message);
            Assert.AreEqual(length, new FileInfo(hostKey).Length);
        }
    }

    [TestMethod]
    [DataRow("ecdsa-sha2-nistp256")]
    [DataRow("ecdsa-sha2-nistp384")]
    [DataRow("ecdsa-sha2-nistp521")]
    public async Task AppAcceptsOnlyMatchingUnrestrictedEcdsaGrants(string algorithm)
    {
        var verifier = AppAccess.Configuration().PublicKeyAlgorithms.Single(a => a?.KeyAlgorithmName == algorithm)!;
        using var authorized = verifier.GenerateKeyPair();
        using var other = verifier.GenerateKeyPair();
        stateDirectory.CreateSubdirectory(".ssh");
        var lines = $"\n# fixture\nrestrict {algorithm} {other.GetPublicKeyBytes().ToBase64()}\n{algorithm} {authorized.GetPublicKeyBytes().ToBase64()} test";
        StateFile.WriteAtomically(AuthorizedKeys, Encoding.ASCII.GetBytes(lines));
        var access = Access();
        var login = new SshAuthenticatingEventArgs(SshAuthenticationType.ClientPublicKey, "app", publicKey: authorized);
        access.Authenticate(null, login);
        Assert.IsNotNull(await login.AuthenticationTask!);
        var denied = new SshAuthenticatingEventArgs(SshAuthenticationType.ClientPublicKey, "app", publicKey: other);
        access.Authenticate(null, denied);
        Assert.IsNull(denied.AuthenticationTask);
    }

    [TestMethod]
    public void AppEd25519VerifierRejectsMalformedKeysAndMismatchedSignatures()
    {
        var algorithm = new Ed25519ClientKey();
        using var key = algorithm.CreateKeyPair();
        var secret = RandomNumberGenerator.GetBytes(Ed25519.SecretKeySize);
        var bytes = new byte[Ed25519.PublicKeySize];
        Ed25519.GeneratePublicKey(secret, bytes);
        static SshBuffer Encode(string type, byte[] bytes)
        {
            var writer = new SshDataWriter();
            writer.Write(type, Encoding.ASCII);
            writer.WriteBinary(SshBuffer.From(bytes));
            return writer.ToBuffer();
        }
        var valid = Encode("ssh-ed25519", bytes);
        foreach (var invalid in new[] { Encode("ssh-rsa", bytes), Encode("ssh-ed25519", bytes[1..]),
            Encode("ssh-ed25519", new byte[32]), SshBuffer.Concat(valid, new SshBuffer(1)) })
            Assert.Contains("Invalid Ed25519", Assert.ThrowsExactly<InvalidDataException>(() => key.SetPublicKeyBytes(invalid)).Message);
        key.SetPublicKeyBytes(valid);
        using var verifier = algorithm.CreateVerifier(key);
        var proof = new SshBuffer(Ed25519.SignatureSize);
        Ed25519.Sign(secret, "first"u8, proof.Span);
        Assert.IsFalse(verifier.Verify(SshBuffer.From("second"u8.ToArray()), proof));
        Assert.IsFalse(verifier.Verify(SshBuffer.From("first"u8.ToArray()), proof.Slice(0, 10)));
    }

    [TestMethod]
    public void AppRejectsInvalidTerminalNamesAndWindowSizesWithoutConsumingThePtyRequest()
    {
        var terminal = new AppTerminal();
        bool Request(string name, uint width = 80, uint height = 24) =>
            terminal.Request(new TerminalRequestMessage { Term = name, Columns = width, Rows = height });
        Assert.IsFalse(Request("xterm\nTERM=other"));
        Assert.IsFalse(Request(new string('a', 65)));
        Assert.IsFalse(Request("vt100", 1025));
        Assert.IsFalse(Request("vt100", height: 1025));
        Assert.IsTrue(Request(new string('a', 64), 1024, 1024));
        Assert.IsFalse(Request("another"));
        Assert.IsFalse(terminal.Resize(uint.MaxValue, 24));
        Assert.IsTrue(terminal.Resize(0, 25));
        Assert.IsTrue(new AppTerminal().Request(new TerminalRequestMessage()));
    }

    [TestMethod]
    public async Task AppPreservesTheClientTerminalTypeInsteadOfAssumingXterm()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var deadline = AppDeadline();
        var token = deadline.Token;
        await using var service = CreateService(backend);
        var (port, identity, hosts) = await PrepareAppAsync(service, token, "printenv", "TERM");
        using var client = await LoginAsync(port, identity, hosts, token);
        using var app = await client.ExecuteShellAsync(new ExecuteOptions { AllocateTerminal = true, TerminalType = "vt100" }, token);
        var (output, _) = await app.ReadToEndAsStringAsync(token);
        Assert.AreEqual("vt100", output.Trim());
        Assert.AreEqual(0, await app.GetExitCodeAsync(token));
    }

    [TestMethod]
    public async Task AppBoundsPendingSshLoginsAndReclaimsTheirSlots()
    {
        using var deadline = AppDeadline();
        await using var service = CreateService(backend);
        var token = deadline.Token;
        var (port, key, hosts) = await PrepareAppAsync(service, token);
        var pending = new List<TcpClient>();
        var banner = new byte[4];
        try
        {
            for (var i = 0; i < 32; i++)
            {
                var client = new TcpClient();
                pending.Add(client);
                await client.ConnectAsync(IPAddress.Loopback, port, token);
                await client.GetStream().ReadExactlyAsync(banner, token);
                Assert.IsTrue(banner.AsSpan().SequenceEqual("SSH-"u8));
            }
            using var overflow = new TcpClient();
            await overflow.ConnectAsync(IPAddress.Loopback, port, token);
            Assert.AreEqual(0, await overflow.GetStream().ReadAsync(banner, token));
            var drains = pending.Select(client => client.GetStream().CopyToAsync(Stream.Null, token)).ToArray();
            foreach (var client in pending) client.Client.Shutdown(SocketShutdown.Send);
            await Task.WhenAll(drains);
        }
        finally { foreach (var client in pending) client.Dispose(); }
        using var next = await LoginAsync(port, key, hosts, token);
        Assert.Contains("session limit", string.Join('\n', events));
        using var app = await StartTerminalAsync(next, token);
        await FinishAsync(app, "b", 2, token);
    }

    [TestMethod]
    public async Task AppReportsTerminationOfTheSelectedPty()
    {
        await using var service = CreateService(backend);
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
    [DataRow("before-shell")]
    [DataRow("close-channel")]
    [DataRow("after-exit")]
    public async Task PeerCloseReleasesTheSshSessionWithoutStoppingTheHost(string stage)
    {
        using var deadline = AppDeadline();
        var ct = deadline.Token;
        var key = AuthorizeTestKey();
        await using var endpoint = new AppEndpoint(HostedApp.FromCli(InteractiveProgram), Access());
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var connecting = LoginAsync(port, key, KnownHosts(port), ct);
        using var socket = await listener.AcceptTcpClientAsync(ct);
        using var shutdown = new CancellationTokenSource();
        var serving = AppEndpoint.RunSessionAsync(() => endpoint.ServeAsync(socket.GetStream(), shutdown.Token), events.Enqueue);
        try
        {
            using var peer = await connecting;
            if (stage != "before-shell")
            {
                using var terminal = await StartTerminalAsync(peer, ct);
                if (stage == "after-exit") await FinishAsync(terminal, "b", 2, ct);
            }
            // Closing a running channel alone must stop its PTY, even if the SSH connection stays open.
            if (stage != "close-channel") peer.Dispose();
            await serving.WaitAsync(ct);
            Assert.IsEmpty(events);
        }
        finally { await shutdown.CancelAsync(); await serving; }
    }

    [TestMethod]
    public async Task AppExitLetsTheClientFinishTheSshExchangeWithoutOpeningAnotherTerminal()
    {
        using var deadline = AppDeadline();
        await using var worker = CreateService(backend);
        var (port, key, known) = await PrepareAppAsync(worker, deadline.Token);
        using var peer = await LoginAsync(port, key, known, deadline.Token);
        using var app = await StartTerminalAsync(peer, deadline.Token);
        await FinishAsync(app, "a", 1, deadline.Token);

        // A channel refusal proves the transport still accepts the client's final packets.
        await Assert.ThrowsAsync<SshChannelException>(() => StartTerminalAsync(peer, deadline.Token));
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
        var port = appPorts.Reserve();
        await using var service = CreateService(backend);
        var hosts = await PublishAppAsync(service, port, ct, "tty");
        var info = OpenSshClient("ssh", identity, hosts, port, "-tt", "app@127.0.0.1");
        var result = await Process.RunAndCaptureTextAsync(info, ct);
        Assert.AreEqual(0, result.ExitStatus.ExitCode, result.StandardError);
        Assert.Contains("/dev/pts/", result.StandardOutput);
    }

    private static ProcessStartInfo OpenSshClient(string tool, string identity, string hosts, int port, params string[] args) =>
        new(tool, (string[])["-F", "none", "-o", "IdentityAgent=none", "-o", "IdentitiesOnly=yes", "-o", "BatchMode=yes",
            "-o", "StrictHostKeyChecking=yes", "-o", $"UserKnownHostsFile={hosts}", "-o", "GlobalKnownHostsFile=none",
            "-i", identity, "-o", $"Port={port.ToString(CultureInfo.InvariantCulture)}", .. args])
        { RedirectStandardError = true, RedirectStandardOutput = true };

    [TestMethod]
    public async Task AppAllowsTmuxToShareANamedSessionBetweenIndependentClients()
    {
        RequireOpenSshFixture();
        if (!File.Exists("/usr/bin/tmux")) Assert.Inconclusive("Install tmux in the disposable Linux fixture.");
        using var limit = AppDeadline(25);
        var ct = limit.Token;
        var socket = Path.Combine(stateDirectory.FullName, "tmux");
        await using var service = CreateService(backend);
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
