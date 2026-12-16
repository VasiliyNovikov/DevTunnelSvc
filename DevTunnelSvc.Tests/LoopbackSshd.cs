using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace DevTunnelSvc.Tests;

internal sealed class LoopbackSshd : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("dts-");
    private readonly TestPorts ports = new();
    private Process? daemon;
    private Task<string>? stderr;
    private string PathOf(string name) => Path.Combine(root.FullName, name);
    internal int Port { get; }

    internal LoopbackSshd() => Port = ports.Reserve();

    internal async Task StartAsync(string terminalKey, string hostKeyType, string? loginAlgorithm, CancellationToken ct)
    {
        var serverKey = PathOf("hostkey");
        await KeygenAsync(serverKey, hostKeyType, ct);
        File.WriteAllText(PathOf("authorized"), terminalKey);
        File.WriteAllText(PathOf("config"), $"""
            ListenAddress 127.0.0.1
            Port {Port}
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
            DisableForwarding yes
            ForceCommand printf 'Terminal ready\n'; stty size; head -n 1; stty size; cat
            """);
        daemon = Start("/usr/sbin/sshd", "-D", "-e", "-f", PathOf("config"));
        stderr = daemon.StandardError.ReadToEndAsync(ct);
        while (true)
        {
            if (daemon.HasExited) Assert.Fail(await stderr);
            using var probe = new TcpClient();
            try { await probe.ConnectAsync(IPAddress.Loopback, Port, ct); return; }
            catch (SocketException) { await Task.Delay(30, ct); }
        }
    }

    internal static async Task KeygenAsync(string path, string kind, CancellationToken ct)
    {
        string[] size = kind == "rsa" ? ["-b", "2048"] : [];
        using var generator = Start("ssh-keygen", ["-q", "-t", kind, .. size, "-N", "", "-f", path]);
        await generator.WaitForExitAsync(ct);
        Assert.AreEqual(0, generator.ExitCode, await generator.StandardError.ReadToEndAsync(ct));
    }

    private static Process Start(string file, params string[] args) =>
        Process.Start(new ProcessStartInfo(file, args) { RedirectStandardError = true, UseShellExecute = false })!;

    public void Dispose()
    {
        if (daemon is { HasExited: false }) { daemon.Kill(entireProcessTree: true); daemon.WaitForExit(); }
        if (stderr is not null) Console.WriteLine(stderr.GetAwaiter().GetResult());
        daemon?.Dispose();
        ports.Dispose();
        root.Delete(true);
    }
}
