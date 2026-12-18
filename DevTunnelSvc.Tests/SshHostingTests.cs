using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Service;
using Microsoft.DevTunnels.Ssh.IO;
using Tmds.Ssh;
using SshBuffer = Microsoft.DevTunnels.Ssh.Buffer;

namespace DevTunnelSvc.Tests;

public sealed partial class ServiceTests
{
    private async Task<(int Port, string Identity, string Hosts)> PublishSshAsync(TunnelService service, CancellationToken ct, params string[] options)
    {
        var identity = AuthorizeTestKey();
        var port = appPorts.Reserve();
        await SignInAsync(service, "fixture", ct);
        var result = await Cli.CaptureAsync(["host-ssh", $"blue-tunnel:8080:{port}", .. options], service.ExecuteAsync);
        Assert.AreEqual(0, result.Code, result.Error);
        Assert.Contains($"lab/blue-tunnel:8080 -> localhost:{port} (SSH server)", result.Output);
        Assert.Contains("SSH host key: SHA256:", result.Output);
        return (port, identity, KnownHosts(port));
    }

    [TestMethod]
    public async Task SshProfileOptInSurvivesStorageWithoutChangingExistingServers()
    {
        var path = Path.Combine(stateDirectory.FullName, "mappings.json");
        StateFile.WriteAtomically(path, """
            {"version":2,"mappings":[{"kind":"host-ssh","tunnel":"lab/work","tunnelPort":8022,"localPort":10022}]}
            """u8.ToArray());
        var existing = mappings.Read().Single();
        Assert.IsTrue(existing.IsSshServer);
        Assert.IsNull(existing.Ssh);
        var result = await Cli.CaptureAsync(["host-ssh", "--load-profile", "lab/work:8023"], (request, _) =>
        {
            Assert.AreNotEqual("host-ssh", request.Command, "An older worker would silently ignore the profile request.");
            mappings.Save([existing, request.OpenMapping()]);
            return Task.FromResult("saved");
        });
        Assert.AreEqual(0, result.Code, result.Error);
        var saved = ReadMappingsV2(path);
        Assert.IsFalse(saved[0].TryGetProperty("ssh", out _));
        Assert.IsTrue(saved[1].GetProperty("ssh").GetProperty("loadProfile").GetBoolean());
        Assert.IsTrue(mappings.Read().Single(map => map.TunnelPort == 8023).Ssh is { LoadProfile: true });
    }

    [TestMethod]
    public async Task SshServerRestoresEnvironmentForTerminalAndRedirectedCommands()
    {
        var key = AuthorizeTestKey();
        var port = appPorts.Reserve();
        await using (var worker = await SignedInServiceAsync("fixture"))
        {
            using var pipe = new TestPipe(15);
            var serving = pipe.ServeAsync(worker, TextWriter.Null, RecordEvent);
            try
            {
                var result = await Cli.CaptureAsync(["host-ssh", $"blue-tunnel:8080:{port}",
                    "--env", "DTS_LABEL=work tree=1", "--env", "DTS_SUFFIX=ready", "--env", "DTS_EMPTY="], pipe.SendAsync);
                Assert.AreEqual(0, result.Code, result.Error);
                Assert.DoesNotContain("work tree", result.Output);
                Assert.IsNull(backend.Sessions.Single().Map.Ssh);
            }
            finally { await pipe.StopAsync(serving); }
        }

        using var deadline = AppDeadline();
        var ct = deadline.Token;
        var known = KnownHosts(port);
        await using var restored = CreateService(backend);
        await WaitForStateAsync(restored, "8080  Connected", ct);
        Assert.DoesNotContain("work tree", await restored.ExecuteAsync(new("status"), ct));
        var details = await restored.ExecuteAsync(new(LocalStatus.Command), ct);
        Assert.DoesNotContain("work tree", details);
        Assert.AreEqual("host-ssh", LocalStatus.Parse(details).Mappings.Single().Kind);
        var command = OperatingSystem.IsWindows()
            ? "set DTS_EMPTY && echo %DTS_LABEL%-%DTS_SUFFIX%"
            : "[[ -v DTS_EMPTY && -z $DTS_EMPTY ]] && echo \"$DTS_LABEL-$DTS_SUFFIX\"";
        foreach (var terminal in new[] { false, true })
        {
            using var ssh = await LoginAsync(port, key, known, ct);
            using var process = await ssh.ExecuteAsync(command, new ExecuteOptions { AllocateTerminal = terminal }, ct);
            var (output, error) = await process.ReadToEndAsStringAsync(ct);
            Assert.AreEqual(0, await process.GetExitCodeAsync(ct), $"PTY: {terminal}. {output} {error}");
            Assert.Contains("work tree=1-ready", output);
        }
        Assert.DoesNotContain("work tree", string.Join('\n', events));
    }

    [TestMethod]
    public async Task SshServerRestoresAndRunsBinaryCommandsWithIndependentOutputAndExitStatus()
    {
        using var deadline = AppDeadline(30);
        var ct = deadline.Token;
        (int Port, string Identity, string Hosts) target;
        await using (var worker = CreateService(backend))
        {
            target = await PublishSshAsync(worker, ct);
            Assert.AreEqual("host", backend.Sessions.Single().Map.Kind);
        }
        await using var restored = CreateService(backend);
        await WaitForStateAsync(restored, "host:lab/blue-tunnel:8080  Connected", ct);
        var status = LocalStatus.Parse(await restored.ExecuteAsync(new(LocalStatus.Command), ct));
        Assert.AreEqual("host-ssh", status.Mappings.Single().Kind);
        using var ssh = await LoginAsync(target.Port, target.Identity, target.Hosts, ct);
        var command = OperatingSystem.IsWindows()
            ? """powershell.exe -NoProfile -NonInteractive -Command "[Console]::OpenStandardInput().CopyTo([Console]::OpenStandardOutput()); [Console]::Error.Write('diagnostic'); exit 17" """
            : "cat; printf diagnostic >&2; exit 17";
        using var process = await ssh.ExecuteAsync(command, ct);
        using var stdout = new MemoryStream();
        using var stderr = new MemoryStream();
        var read = process.ReadToEndAsync(stdout, stderr, ct);
        var bytes = new byte[5 * 1024 * 1024 + 3];
        Random.Shared.NextBytes(bytes);
        await process.WriteAsync(bytes, ct);
        process.WriteEof();
        await read;
        Assert.AreEqual(17, await process.GetExitCodeAsync(ct));
        Assert.AreEqual("diagnostic", Encoding.UTF8.GetString(stderr.ToArray()));
        Assert.IsTrue(bytes.AsSpan().SequenceEqual(stdout.ToArray()));
        Assert.DoesNotContain("diagnostic", string.Join('\n', events));
    }

    [TestMethod]
    public async Task SshServerReleasesEveryRedirectedPipeBeforeUnhostReturns()
    {
        using var deadline = AppDeadline();
        var home = stateDirectory.FullName;
        var probe = new CommandPipeProbe(new NativeSshServer(home));
        var access = new AppAccess(home, new(home) { CreateServer = (_, _) => probe }, Cli.Credentials);
        await using var worker = new TunnelService(backend, mappings, RecordEvent, access);
        var target = await PublishSshAsync(worker, deadline.Token);
        using var client = await LoginAsync(target.Port, target.Identity, target.Hosts, deadline.Token);
        using var process = await client.ExecuteAsync("echo done", deadline.Token);
        Assert.AreEqual(0, await process.GetExitCodeAsync(deadline.Token));
        await worker.ExecuteAsync(Request.RemoveMapping(true, mappings.Read().Single().Name), deadline.Token);
        var (input, output, error) = probe.Pipes ?? throw new AssertFailedException("No command started.");
        Assert.Throws<ObjectDisposedException>(() => input.WriteByte(0));
        Assert.Throws<ObjectDisposedException>(() => output.ReadByte());
        Assert.Throws<ObjectDisposedException>(() => error.ReadByte());
    }

    private sealed class CommandPipeProbe(SshPrograms native) : SshPrograms
    {
        internal (Stream Input, Stream Output, Stream Error)? Pipes { get; private set; }
        internal override HostedApp Shell => native.Shell;
        internal override HostedApp? Sftp => native.Sftp;
        protected override HostedApp Interpret(string line) => native.Command(line)!;

        internal override (Process Child, IDisposable Group) Start(ProcessStartInfo start)
        {
            var command = native.Start(start);
            var child = command.Child;
            Pipes = (child.StandardInput.BaseStream, child.StandardOutput.BaseStream, child.StandardError.BaseStream);
            return command;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void QueuedSshOutputSurvivesReuseOfTheProcessReadBuffer(bool stderr)
    {
        var buffer = "!data!"u8.ToArray();
        var packet = CommandOutput.Packet(42, stderr, SshBuffer.From(buffer, 1, 4));
        "next"u8.CopyTo(buffer.AsSpan(1));
        var reader = new SshDataReader(packet.ToBuffer());
        Assert.AreEqual((byte)(stderr ? 95 : 94), reader.ReadByte());
        Assert.AreEqual(42u, reader.ReadUInt32());
        if (stderr) Assert.AreEqual(1u, reader.ReadUInt32());
        Assert.IsTrue(reader.ReadBinary().Span.SequenceEqual("data"u8));
    }

    [TestMethod]
    public async Task IncompleteCommandTreeTerminationIsReportedWithoutFaultingTheListener()
    {
        var failed = new AggregateException(new Win32Exception(5, "private command"));
        await AppEndpoint.RunSessionAsync(() => Task.FromException(failed), events.Enqueue);
        Assert.Contains("session failed", events.Single());
        Assert.DoesNotContain("private command", events.Single());
        var unexpected = new AggregateException(new InvalidCastException());
        await Assert.ThrowsExactlyAsync<AggregateException>(() =>
            AppEndpoint.RunSessionAsync(() => Task.FromException(unexpected), events.Enqueue));
    }

    [TestMethod]
    public async Task SshServerRejectsUnauthenticatedAndUnsupportedRequests()
    {
        using var deadline = AppDeadline();
        var ct = deadline.Token;
        await using var service = CreateService(backend);
        var (port, key, hosts) = await PublishSshAsync(service, ct);
        await Assert.ThrowsAsync<SshConnectionException>(() => LoginAsync(port, key, hosts, ct, "other"));
        await AssertRequestDeniedAsync(port, key, hosts, peer => peer.ExecuteAsync("echo ok\0suffix", ct), ct);
        await AssertRequestDeniedAsync(port, key, hosts, peer => peer.ExecuteSubsystemAsync("other", ct), ct);
        await AssertRequestDeniedAsync(port, key, hosts, peer => peer.OpenTcpConnectionAsync("127.0.0.1", port, ct), ct);
        if (new NativeSshServer(stateDirectory.FullName).Sftp is null)
            await AssertRequestDeniedAsync(port, key, hosts, peer => peer.ExecuteSubsystemAsync("sftp", ct), ct);
    }

    private async Task WithSshServerAsync(Func<TunnelService, SshClient, CancellationToken, Task> exercise)
    {
        using var deadline = AppDeadline();
        await using var worker = CreateService(backend);
        var (port, identity, hosts) = await PublishSshAsync(worker, deadline.Token);
        using var client = await LoginAsync(port, identity, hosts, deadline.Token);
        await exercise(worker, client, deadline.Token);
    }

    [TestMethod]
    [DataRow("TERM")]
    [DataRow("unhost")]
    public Task SshServerStopsOnlyTheSelectedCommandOrMapping(string action) => WithSshServerAsync(async (worker, ssh, ct) =>
    {
        using var running = await ssh.ExecuteAsync(OperatingSystem.IsWindows() ? "echo ready & set /p input=" : "echo ready; read input", ct);
        await ReadUntilAsync(running, "ready", ct);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observe = running.ExecutionAborted.Register(() => closed.TrySetResult());
        var map = mappings.Read().Single();
        if (action == "unhost") await worker.ExecuteAsync(Request.RemoveMapping(true, map.Name), ct).WaitAsync(ct);
        else Assert.IsTrue(running.SendSignal(action));
        await closed.Task.WaitAsync(ct);
        if (action == "unhost")
        {
            AssertPortFree(map.LocalPort);
            Assert.IsEmpty(mappings.Read());
        }
        else Assert.Contains($"{map.Name}  Connected", await worker.ExecuteAsync(new("status"), ct));
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task SshServerClosesAttachedChildrenButNotDetachedServices(bool detached)
    {
        RequireOpenSshFixture();
        return WithSshServerAsync((service, ssh, ct) => CheckChildLifetimeAsync(service, ssh, detached, ct));
    }

    private async Task CheckChildLifetimeAsync(TunnelService service, SshClient ssh, bool detached, CancellationToken ct)
    {
        var hold = Path.Combine(stateDirectory.FullName, "hold");
        File.WriteAllText(hold, "");
        // Only the detached service leaves the group and closes its copy of the SSH pipes.
        var start = detached ? "setsid" : "";
        var redirect = detached ? "</dev/null >/dev/null 2>&1" : "";
        var finish = detached ? "wait" : "exit 37";
        using var command = await ssh.ExecuteAsync($"""
            IFS= read -r root && cd "$root" || exit 1
            {start} timeout --foreground 30 /bin/sh -c 'touch ready; while test -f hold; do sleep 0.02; done; touch finished' {redirect} &
            while ! test -f ready; do sleep 0.02; done
            {finish}
            """, ct);
        try
        {
            await command.WriteLineAsync(stateDirectory.FullName, ct);
            await WaitForMarkerAsync("ready", ct);
            if (!detached) Assert.AreEqual(37, await command.GetExitCodeAsync(ct));
            await service.ExecuteAsync(Request.RemoveMapping(true, "host:lab/blue-tunnel:8080"), ct).WaitAsync(ct);
        }
        finally { File.Delete(hold); }
        if (detached) await WaitForMarkerAsync("finished", ct);
    }

    private async Task WaitForMarkerAsync(string name, CancellationToken ct)
    {
        var path = Path.Combine(stateDirectory.FullName, name);
        while (!File.Exists(path)) await Task.Delay(15, ct);
    }

    [TestMethod]
    public Task SshServerDrainsInputWhenTheCommandClosesStdinBeforeExiting()
    {
        RequireOpenSshFixture();
        return WithSshServerAsync(async (_, ssh, ct) =>
        {
            var gate = Path.Combine(stateDirectory.FullName, "pending");
            File.WriteAllText(gate, "");
            using var command = await ssh.ExecuteAsync("""
                IFS= read -r root && cd "$root" || exit 1
                exec 0<&-
                echo ready
                while test -f pending; do sleep 0.02; done
                printf completed
                printf warning >&2
                exit 19
                """, ct);
            try
            {
                await command.WriteLineAsync(stateDirectory.FullName, ct);
                await ReadUntilAsync(command, "ready", ct);
                // More than a channel window, so the sender needs credit even after the reader stopped.
                await command.WriteAsync(new byte[5 * 1024 * 1024], ct);
            }
            finally { File.Delete(gate); }
            var (output, error) = await command.ReadToEndAsStringAsync(ct);
            Assert.Contains("completed", output);
            Assert.AreEqual("warning", error);
            Assert.AreEqual(19, await command.GetExitCodeAsync(ct));
        });
    }

    [TestMethod]
    public async Task SshServerDoesNotAcceptAnAppOrRunUnderAServiceAccount()
    {
        var request = Host with { Command = "host-ssh", LocalPort = appPorts.Reserve() };
        var settings = new SshOptions(true, ["DTS_TEST=value"]);
        var configured = request with { Command = "host-ssh-configured", Ssh = settings };
        foreach (var invalid in new[] { request with { App = HostedApp.FromCli(InteractiveProgram) },
            request with { Ssh = settings }, Host with { Ssh = settings }, configured with { Ssh = null },
            configured with { Ssh = new(false, [null!]) }, configured with { Ssh = new(false, null!) },
            configured with { TargetIp = "127.0.0.2" }, configured with { Command = "host-ip", TargetIp = "127.0.0.2" },
            request with { Command = "host-elevated-ssh", ApprovalId = Guid.NewGuid(), Ssh = settings },
            request with { ApprovalId = Guid.NewGuid() }, request with { Command = "host-elevated-ssh" } })
            Assert.ThrowsExactly<ArgumentException>(() => invalid.OpenMapping());
        var approval = Guid.NewGuid();
        Assert.ThrowsExactly<ArgumentException>(() => configured.OpenMapping().WithApproval(approval));
        Assert.ThrowsExactly<ArgumentException>(() => Host.OpenMapping().WithApproval(approval).WithSshServer(settings));
        await using var managed = CreateService(backend, managed: true);
        await SignInAsync(managed, "fixture");
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => managed.ExecuteAsync(request, CancellationToken.None));
        Assert.Contains("per-user", failure.Message);
        AssertNoMappings(backend);
    }

    [TestMethod]
    public Task SshServerStartsARealShellAndExecutesARemoteLineThroughTheRelay() => WithRelayServiceAsync(async (relay, _, worker) =>
    {
        await RegisterAsync(worker, relay);
        var key = AuthorizeTestKey();
        await RunRelayCommandAsync(worker, relay, "host-ssh", $"lab/shell:8022:{appPorts.Reserve()}");
        var port = appPorts.Reserve();
        await RunRelayCommandAsync(worker, relay, "connect", $"lab/shell:8022:{port}");
        var known = KnownHosts(port);
        var ct = relay.Token;
        using var client = await LoginAsync(port, key, known, ct);
        var options = new ExecuteOptions { AllocateTerminal = true, TerminalType = "xterm" };
        using var shell = await client.ExecuteShellAsync(options, ct);
        await shell.WriteAsync("exit 23\r", ct);
        Assert.AreEqual(23, await shell.GetExitCodeAsync(ct));

        using var next = await LoginAsync(port, key, known, ct);
        using var command = await next.ExecuteAsync("echo hello", options, ct);
        await ReadUntilAsync(command, "hello", ct);
        Assert.AreEqual(0, await command.GetExitCodeAsync(ct));
    });

    [TestMethod]
    public async Task SshServerHandlesOpenSshScpUploadsAndDownloadsWithTheSystemSubsystem()
    {
        RequireOpenSshFixture();
        using var limit = AppDeadline(30);
        await using var worker = CreateService(backend);
        var (port, key, known) = await PublishSshAsync(worker, limit.Token);
        var upload = Path.Combine(stateDirectory.FullName, "payload.zip");
        var script = Path.Combine(stateDirectory.FullName, "setup.ps1");
        var destination = stateDirectory.CreateSubdirectory("received");
        var download = Path.Combine(stateDirectory.FullName, "received.zip");
        var payload = new byte[1024 * 1024 + 17];
        Random.Shared.NextBytes(payload);
        File.WriteAllBytes(upload, payload);
        File.WriteAllText(script, "example");
        async Task CopyAsync(params string[] args)
        {
            var info = OpenSshClient("scp", key, known, port, args);
            var result = await Process.RunAndCaptureTextAsync(info, limit.Token);
            Assert.AreEqual(0, result.ExitStatus.ExitCode, result.StandardError);
        }
        var remote = $"app@127.0.0.1:{destination.FullName}";
        await CopyAsync(upload, script, remote);
        Assert.AreEqual("example", File.ReadAllText(Path.Combine(destination.FullName, "setup.ps1")));
        await CopyAsync($"{remote}/payload.zip", download);
        Assert.IsTrue(payload.AsSpan().SequenceEqual(File.ReadAllBytes(download)));
    }
}
