using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed class SshRelayTests
{
    [TestMethod]
    public Task IndependentMachinesDiscoverAndForwardThroughAnUnmodifiedOpenSshServer() => WithRelayAsync(ForwardAsync);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task DefaultRsaPemIdentityCanCreateAndDiscoverATunnel(bool pkcs8) => WithRelayAsync(async (relay, ct) =>
    {
        await relay.UseRsaPemAsync(pkcs8, ct);
        var host = relay.Provider(useDefaultKey: true);
        var id = await host.CreateAsync("pem-app", null, ct);
        Assert.AreEqual("ssh/relay/pem-app", id);
        Assert.AreEqual(id, (await relay.Provider(useDefaultKey: false).ListAsync(ct)).Single().Tunnel);
    });

    [TestMethod]
    public async Task MissingEncryptedAndPublicOnlyIdentitiesFailLocallyWithAnActionableError()
    {
        var directory = Directory.CreateTempSubdirectory("devtunnel-key-tests-");
        try
        {
            var path = Path.Combine(directory.FullName, "id_rsa");
            Task Connect() => SshFileIdentity.WithKeyAsync<bool>(path, _ => throw new AssertFailedException("Tried connecting with an unusable key."), CancellationToken.None);
            Assert.Contains(path, (await Assert.ThrowsExactlyAsync<FileNotFoundException>(Connect)).Message);
            using var rsa = RSA.Create(2048);
            var encrypted = rsa.ExportEncryptedPkcs8PrivateKeyPem("fixture-only", new(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000));
            foreach (var unusable in new[] { encrypted, rsa.ExportSubjectPublicKeyInfoPem(), "invalid fixture identity" })
            {
                await File.WriteAllTextAsync(path, unusable);
                var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(Connect);
                Assert.Contains("unencrypted", error.Message);
                Assert.Contains(path, error.Message);
                Assert.DoesNotContain(unusable, error.Message);
            }
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    public Task RelayRejectsUntrustedHostsKeysAndCatalogs() => WithRelayAsync(async (relay, ct) =>
    {
        var client = relay.Provider(useDefaultKey: false);
        Assert.IsEmpty(await client.ListAsync(ct));
        await relay.AssertPrivateCatalogRequiredAsync(client, ct);
        await relay.AssertRejectedCredentialsAsync(client, ct);
    });

    private static async Task WithRelayAsync(Func<LoopbackSshd, CancellationToken, Task> test)
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("DEVTUNNELSVC_TEST_SSHD") != "1")
            Assert.Inconclusive("Run in a disposable Linux environment with DEVTUNNELSVC_TEST_SSHD=1.");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = limit.Token;
        using var relay = new LoopbackSshd();
        await relay.StartAsync(ct);
        await test(relay, ct);
    }

    private static async Task ForwardAsync(LoopbackSshd relay, CancellationToken ct)
    {
        var host = relay.Provider(useDefaultKey: true);
        var client = relay.Provider(useDefaultKey: false);
        const string tunnel = "ssh/relay/web";
        Assert.AreEqual(tunnel, await host.CreateAsync("web", null, ct));
        Assert.AreEqual(tunnel, (await client.ListAsync(ct)).Single().Tunnel);
        using var app = new TcpListener(IPAddress.Loopback, 0);
        app.Start();
        var port = LoopbackSshd.FreePort();
        var hosting = Mapping.Create(true, tunnel, 8080, ((IPEndPoint)app.LocalEndpoint).Port);
        var missing = TunnelKey.Ssh("relay", "missing");
        Assert.IsFalse(await client.DeleteAsync(missing, ct));
        Assert.Contains(missing.ToString(), (await Assert.ThrowsExactlyAsync<IOException>(() => host.OpenAsync(hosting with { Tunnel = missing }, ct))).Message);
        Assert.Contains("not hosted", (await Assert.ThrowsExactlyAsync<IOException>(() => client.OpenAsync(Mapping.Create(false, tunnel, 8080, port), ct))).Message);
        Assert.Contains("raw TCP", (await Assert.ThrowsExactlyAsync<ArgumentException>(() => host.OpenAsync(hosting with { PortProtocol = "http" }, ct))).Message);
        await using (var published = await host.OpenAsync(hosting, ct))
        {
            Assert.AreEqual("Connected", published.State);
            Assert.AreEqual(8080, (await client.ListAsync(ct)).Single().TunnelPorts.Single());
            await Assert.ThrowsAsync<Tmds.Ssh.SftpException>(() => client.DeleteAsync(hosting.Tunnel, ct));
            Assert.Contains("already hosted", (await Assert.ThrowsExactlyAsync<IOException>(() => client.OpenAsync(hosting, ct))).Message);
            await VerifySeparateNamespaceAsync(client, hosting, ct);
            await using var connected = await client.OpenAsync(Mapping.Create(false, tunnel, 8080, port), ct);
            await ForwardingTests.ReachAppAsync(app, port, ct);
            await relay.RestartAsync(ct);
            await Task.WhenAll(published.ConnectionLost, connected.ConnectionLost).WaitAsync(ct);
            Assert.AreEqual("Disconnected", published.State);
            await published.ReconnectAsync(ct);
            await connected.ReconnectAsync(ct);
            await ForwardingTests.ReachAppAsync(app, port, ct);
        }
        Assert.IsEmpty((await client.ListAsync(ct)).Single().TunnelPorts);
        Assert.IsTrue(await client.DeleteAsync(TunnelKey.Parse(tunnel), ct));
        Assert.IsEmpty(await host.ListAsync(ct));
        Assert.IsEmpty(Directory.GetFileSystemEntries(relay.CatalogPath));
    }

    private static async Task VerifySeparateNamespaceAsync(SshTunnelProvider provider, Mapping other, CancellationToken ct)
    {
        var second = TunnelKey.Parse(await provider.CreateAsync(null, null, ct));
        await using (await provider.OpenAsync(other with { Tunnel = second }, ct))
        {
            var rows = await provider.ListAsync(ct);
            Assert.HasCount(2, rows);
            Assert.IsTrue(rows.All(r => r.TunnelPorts.Single() == other.TunnelPort));
        }
        Assert.IsTrue(await provider.DeleteAsync(second, ct));
    }

}

internal sealed class LoopbackSshd : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("dts-");
    private readonly int port = FreePort();
    private Process? daemon;
    private Task<string>? stderr;
    private string PathOf(string name) => Path.Combine(root.FullName, name);
    internal string CatalogPath => PathOf("remote/.devtunnelsvc");
    internal int Port => port;

    internal static int FreePort()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        return ((IPEndPoint)reservation.LocalEndpoint).Port;
    }

    internal async Task StartAsync(CancellationToken ct, string? terminalKey = null, string hostKeyType = "ed25519", string? loginAlgorithm = null)
    {
        var hostKeys = root.CreateSubdirectory("host/.ssh").FullName;
        var clientKeys = root.CreateSubdirectory("client/.ssh").FullName;
        var remote = root.CreateSubdirectory("remote").FullName;
        var serverKey = PathOf("hostkey");
        var defaultKey = Path.Combine(hostKeys, "id_rsa");
        await KeygenAsync(defaultKey, "rsa", ct);
        await KeygenAsync(serverKey, hostKeyType, ct);
        await KeygenAsync(PathOf("custom"), "ed25519", ct);
        var keysForLogin = terminalKey ?? (File.ReadAllText(defaultKey + ".pub") + File.ReadAllText(PathOf("custom.pub")));
        File.WriteAllText(PathOf("authorized"), keysForLogin);
        var known = $"[127.0.0.1]:{port} {File.ReadAllText(serverKey + ".pub")}";
        foreach (var keys in new[] { hostKeys, clientKeys }) File.WriteAllText(Path.Combine(keys, "known_hosts"), known);
        File.WriteAllText(PathOf("config"), $"""
            ListenAddress 127.0.0.1
            Port {port}
            HostKey {serverKey}
            PidFile {PathOf("pid")}
            AuthorizedKeysFile {PathOf("authorized")}
            StrictModes no
            AllowUsers {Environment.UserName}
            AuthenticationMethods publickey
            {(loginAlgorithm is null ? "" : $"PubkeyAcceptedAlgorithms {loginAlgorithm}")}
            PasswordAuthentication no
            KbdInteractiveAuthentication no
            UsePAM yes
            AllowTcpForwarding yes
            AllowStreamLocalForwarding yes
            GatewayPorts no
            StreamLocalBindUnlink yes
            ForceCommand {(terminalKey is null ? "internal-sftp -d " + remote : "printf 'Terminal ready\\n'; stty size; head -n 1; stty size; cat")}
            Subsystem sftp internal-sftp
            """);
        await LaunchAsync(ct);
    }

    private async Task LaunchAsync(CancellationToken ct)
    {
        daemon = Start("/usr/sbin/sshd", "-D", "-e", "-f", PathOf("config"));
        stderr = daemon.StandardError.ReadToEndAsync(ct);
        await WaitForListenerAsync(ct);
    }

    internal SshTunnelProvider Provider(bool useDefaultKey) => new(
        new("relay", $"{Environment.UserName}@127.0.0.1", port, useDefaultKey ? null : PathOf("custom"), Guid.NewGuid()), new(PathOf(useDefaultKey ? "host" : "client")));

    internal async Task AssertRejectedCredentialsAsync(SshTunnelProvider client, CancellationToken ct)
    {
        Task Denied() => Assert.ThrowsAsync<Tmds.Ssh.SshException>(() => client.ListAsync(ct));
        var known = PathOf("client/.ssh/known_hosts");
        File.Delete(known);
        await Denied();
        File.WriteAllText(known, $"[127.0.0.1]:{port} {File.ReadAllText(PathOf("custom.pub"))}");
        await Denied();
        File.Copy(PathOf("host/.ssh/known_hosts"), known, overwrite: true);
        File.WriteAllText(PathOf("authorized"), File.ReadAllText(PathOf("host/.ssh/id_rsa.pub")));
        await Denied();
    }

    internal async Task AssertPrivateCatalogRequiredAsync(SshTunnelProvider client, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        async Task Reject() => Assert.Contains("0700", (await Assert.ThrowsExactlyAsync<IOException>(() => client.ListAsync(ct))).Message);
        var mode = File.GetUnixFileMode(CatalogPath);
        File.SetUnixFileMode(CatalogPath, mode | UnixFileMode.GroupWrite);
        await Reject();
        File.SetUnixFileMode(CatalogPath, mode);
        var target = PathOf("other-private-directory");
        Directory.Move(CatalogPath, target);
        Directory.CreateSymbolicLink(CatalogPath, target);
        await Reject();
        Directory.Delete(CatalogPath);
        Directory.Move(target, CatalogPath);
    }

    private async Task WaitForListenerAsync(CancellationToken ct)
    {
        while (true)
        {
            if (daemon!.HasExited) Assert.Fail(await stderr!);
            using var probe = new TcpClient();
            try { await probe.ConnectAsync(IPAddress.Loopback, port, ct); return; }
            catch (SocketException) { await Task.Delay(30, ct); }
        }
    }

    internal async Task UseRsaPemAsync(bool pkcs8, CancellationToken ct)
    {
        // Change only the encoding of this fixture's generated key; sshd keeps the same authorized public key.
        var path = PathOf("host/.ssh/id_rsa");
        await RunKeygenAsync(["-q", "-p", "-m", "PEM", "-P", "", "-N", "", "-f", path], ct);
        if (!pkcs8) return;
        using var rsa = RSA.Create();
        rsa.ImportFromPem(await File.ReadAllTextAsync(path, ct));
        await File.WriteAllTextAsync(path, rsa.ExportPkcs8PrivateKeyPem(), ct);
    }

    internal static Task KeygenAsync(string path, string kind, CancellationToken ct)
    {
        string[] size = kind == "rsa" ? ["-b", "2048"] : [];
        return RunKeygenAsync(["-q", "-t", kind, .. size, "-N", "", "-f", path], ct);
    }

    private static async Task RunKeygenAsync(string[] arguments, CancellationToken ct)
    {
        using var generator = Start("ssh-keygen", arguments);
        await generator.WaitForExitAsync(ct);
        Assert.AreEqual(0, generator.ExitCode, await generator.StandardError.ReadToEndAsync(ct));
    }

    private static Process Start(string file, params string[] args) =>
        Process.Start(new ProcessStartInfo(file, args) { RedirectStandardError = true, UseShellExecute = false })!;

    internal async Task RestartAsync(CancellationToken ct)
    {
        Stop();
        await LaunchAsync(ct);
    }

    private void Stop()
    {
        if (daemon is { HasExited: false }) { daemon.Kill(entireProcessTree: true); daemon.WaitForExit(); }
        if (stderr is not null) Console.WriteLine(stderr.GetAwaiter().GetResult());
        daemon?.Dispose();
        daemon = null;
    }

    public void Dispose()
    {
        Stop();
        root.Delete(true);
    }
}
