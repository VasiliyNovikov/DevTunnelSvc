using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DevTunnelSvc.Protocol;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Events;
using Microsoft.DevTunnels.Ssh.IO;
using Microsoft.DevTunnels.Ssh.Messages;

[assembly: SupportedOSPlatform("browser")]

namespace DevTunnelSvc.BrowserSsh;

internal static partial class Terminal
{
    [JSImport("verify", "terminal")]
    internal static partial bool Verify(string expected, string actual);

    [JSImport("failed", "terminal")]
    internal static partial void Failed(string message);

    [JSImport("write", "terminal")]
    private static partial void Write(byte[] bytes);

    [JSImport("rows", "terminal")]
    private static partial int Rows();

    [JSImport("cols", "terminal")]
    private static partial int Columns();

    [JSImport("ready", "terminal")]
    private static partial void Ready(
        [JSMarshalAs<JSType.Function<JSType.String>>] Action<string> write,
        [JSMarshalAs<JSType.Function<JSType.Number, JSType.Number>>] Action<int, int> resize);

    internal static async Task ShellAsync(SshChannel channel, CancellationTokenSource lifetime)
    {
        var ct = lifetime.Token;
        var input = Channel.CreateBounded<Func<Task>>(64);
        channel.Closed += (_, close) => input.Writer.TryComplete(close.Exception);
        channel.DataReceived += (_, data) =>
        {
            Write(data.ToArray());
            channel.AdjustWindow((uint)data.Count);
        };
        var terminal = new TerminalRequestMessage
        {
            Term = "xterm-256color",
            Rows = (uint)Rows(),
            Columns = (uint)Columns(),
            WantReply = true
        };
        if (!await channel.RequestAsync(terminal, ct) ||
            !await channel.RequestAsync(new ChannelRequestMessage { RequestType = ChannelRequestTypes.Shell, WantReply = true }, ct))
        {
            Failed("The SSH server refused an interactive shell.");
            return;
        }
        lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
        void Enqueue(Func<Task> request)
        {
            if (input.Writer.TryWrite(request)) return;
            Failed("Terminal input buffer full.");
            lifetime.Cancel();
        }
        Ready(text => Enqueue(() => channel.SendAsync(Encoding.UTF8.GetBytes(text), ct)),
            (rows, columns) => Enqueue(() => channel.RequestAsync(new Resize(rows, columns) { RequestType = "window-change" }, ct)));
        await foreach (var request in input.Reader.ReadAllAsync(ct)) await request();
    }

    private sealed class Resize(int rows, int columns) : ChannelRequestMessage
    {
        protected override void OnWrite(ref SshDataWriter writer)
        {
            base.OnWrite(ref writer);
            writer.Write((uint)columns);
            writer.Write((uint)rows);
            writer.Write(0u);
            writer.Write(0u);
        }
    }
}

internal sealed partial class BrowserSession() : SshClientSession(BrowserAlgorithms.Create(), new TraceSource("BrowserSsh", SourceLevels.Off))
{
    private readonly TaskCompletionSource authenticationReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task HandleMessageAsync(SshMessage message, CancellationToken cancellation)
    {
        await base.HandleMessageAsync(message, cancellation);
        // EXT_INFO can arrive after ConnectAsync. Wait for the user-auth service before selecting the one login signature.
        if (message is ServiceAcceptMessage { ServiceName: "ssh-userauth" }) authenticationReady.TrySetResult();
    }

    [JSExport]
    internal static async Task RunAsync(string socket)
    {
        try { await ConnectAsync(new Uri(socket)); }
        catch (SshConnectionException ex) { Terminal.Failed($"SSH connection failed ({ex.DisconnectReason})."); }
        catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidDataException)
        {
            Terminal.Failed("The SSH login could not be verified.");
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException)
        {
            Terminal.Failed("SSH connection ended. Reconnect from the dashboard.");
        }
    }

    private static async Task ConnectAsync(Uri url)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = lifetime.Token;
        using var stream = new RelayStream();
        var greeting = await stream.ConnectAsync(url, ct);
        using var session = new BrowserSession();
        session.Closed += (_, _) => lifetime.Cancel();
        await session.ConnectAsync(stream, ct);
        var host = await VerifyHostAsync(session, greeting.Fingerprint, ct);
        if (!await session.SignInAsync(stream, greeting, host, ct))
        {
            Terminal.Failed("SSH sign-in failed. Check the username and authorized public key.");
            return;
        }
        try
        {
            using var channel = await session.OpenChannelAsync(SshChannel.SessionChannelType, ct);
            await Terminal.ShellAsync(channel, lifetime);
        }
        catch (SshChannelException) { Terminal.Failed("The SSH server refused a terminal session."); }
    }

    private static async Task<string> VerifyHostAsync(SshClientSession session, string expected, CancellationToken ct)
    {
        string? trusted = null;
        void CheckHost(object? sender, SshAuthenticatingEventArgs e)
        {
            if (e.AuthenticationType != SshAuthenticationType.ServerPublicKey || e.PublicKey is null) return;
            var digest = SHA256.HashData(e.PublicKey.GetPublicKeyBytes().Span);
            var fingerprint = "SHA256:" + Convert.ToBase64String(digest).TrimEnd('=');
            if (!Terminal.Verify(expected, fingerprint)) return;
            trusted = fingerprint;
            e.AuthenticationTask = Task.FromResult<ClaimsPrincipal?>(new ClaimsPrincipal());
        }
        session.Authenticating += CheckHost;
        try
        {
            if (!await session.AuthenticateServerAsync(ct) || trusted is null) throw new CryptographicException("SSH host not verified.");
            return trusted;
        }
        finally { session.Authenticating -= CheckHost; }
    }

    private async Task<bool> SignInAsync(RelayStream stream, SshGreeting greeting, string host, CancellationToken ct)
    {
        using var key = new VaultRsa.Key();
        key.SetPublicKeyBytes(greeting.PublicKey);
        var credentials = new SshClientCredentials(greeting.Username, key)
        {
            PrivateKeyProvider = (_, token) => SignLoginAsync(stream, key, host, token)
        };
        return await AuthenticateClientAsync(credentials, ct);
    }

    private async Task<IKeyPair?> SignLoginAsync(RelayStream stream, VaultRsa.Key key, string host, CancellationToken ct)
    {
        await authenticationReady.Task.WaitAsync(ct);
        var algorithm = BrowserAlgorithms.SelectLoginAlgorithm(this);
        if (algorithm is null)
        {
            Terminal.Failed("The SSH server does not support RSA SHA-2 login signatures.");
            return null;
        }
        var id = SessionId ?? throw new CryptographicException("Missing SSH session ID.");
        var reply = await stream.SignAsync(new(id, host, algorithm.Name), ct);
        if (reply is not { Error: null, Signature: { } signature })
        {
            Terminal.Failed(reply.Error ?? "Missing SSH login signature.");
            return null;
        }
        key.LoginSignature = signature;
        return key;
    }
}
