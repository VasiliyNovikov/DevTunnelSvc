using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using DevTunnelSvc.Protocol;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Events;
using Microsoft.DevTunnels.Ssh.IO;
using Microsoft.DevTunnels.Ssh.Messages;

namespace DevTunnelSvc.SshViewer;

internal interface IViewerTerminal
{
    int Rows { get; }
    int Columns { get; }
    void Ready(Action<byte[]> send, Action<int, int> resize);
    void Write(byte[] bytes);
    void Failed(string message);
    Task<bool> TrustAsync(string fingerprint, CancellationToken ct);
}

internal sealed class ViewerShell(IViewerTerminal terminal)
{
    private volatile bool exited;

    internal async Task ShellAsync(SshChannel channel, CancellationTokenSource lifetime)
    {
        // A viewer has one shell. Cancel pending sends too: completing a channel
        // writer would still drain buffered input into the closed SSH channel.
        void Closed(object? sender, SshChannelClosedEventArgs e)
        {
            exited = e is { Exception: null, ExitSignal: null };
            lifetime.Cancel();
        }
        channel.Closed += Closed;
        try { await RunAsync(channel, lifetime); }
        catch (OperationCanceledException) when (exited) { /* The remote program finished. */ }
        finally { channel.Closed -= Closed; }
    }

    private async Task RunAsync(SshChannel channel, CancellationTokenSource lifetime)
    {
        var ct = lifetime.Token;
        channel.DataReceived += (_, data) =>
        {
            terminal.Write(data.ToArray());
            channel.AdjustWindow((uint)data.Count);
        };
        var pty = new TerminalRequestMessage
        {
            Term = "xterm-256color",
            Rows = (uint)terminal.Rows,
            Columns = (uint)terminal.Columns,
            WantReply = true
        };
        if (!await channel.RequestAsync(pty, ct) ||
            !await channel.RequestAsync(new ChannelRequestMessage { RequestType = ChannelRequestTypes.Shell, WantReply = true }, ct))
        {
            terminal.Failed("The SSH server refused an interactive shell.");
            return;
        }
        lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
        await SendInputAsync(channel, lifetime);
    }

    private async Task SendInputAsync(SshChannel channel, CancellationTokenSource lifetime)
    {
        var ct = lifetime.Token;
        var input = Channel.CreateBounded<Func<Task>>(64);
        void Enqueue(Func<Task> request)
        {
            if (ct.IsCancellationRequested || input.Writer.TryWrite(request)) return;
            terminal.Failed("Terminal input buffer full.");
            lifetime.Cancel();
        }
        ct.ThrowIfCancellationRequested();
        terminal.Ready(bytes => Enqueue(() => channel.SendAsync(bytes, ct)),
            (rows, columns) => Enqueue(() => channel.RequestAsync(new Resize(rows, columns) { RequestType = "window-change" }, ct)));
        await foreach (var request in input.Reader.ReadAllAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            await request();
        }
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

internal sealed class ViewerSession(IViewerTerminal terminal) : SshClientSession(ViewerAlgorithms.Create(), new TraceSource("ViewerSsh", SourceLevels.Off))
{
    internal const string ConnectionEnded = "SSH connection ended. Reconnect from the dashboard.";
    private readonly TaskCompletionSource authenticationReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task HandleMessageAsync(SshMessage message, CancellationToken cancellation)
    {
        await base.HandleMessageAsync(message, cancellation);
        // EXT_INFO can arrive after ConnectAsync. Wait for the user-auth service before selecting the one login signature.
        if (message is ServiceAcceptMessage { ServiceName: "ssh-userauth" }) authenticationReady.TrySetResult();
    }

    internal static async Task RunAsync(ClientWebSocket socket, IViewerTerminal terminal, CancellationToken ct)
    {
        try { await ConnectAsync(socket, terminal, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* The viewer was closed. */ }
        catch (SshConnectionException ex) { terminal.Failed($"SSH connection failed ({ex.DisconnectReason})."); }
        catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidDataException)
        {
            terminal.Failed("The SSH login could not be verified.");
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            terminal.Failed(ConnectionEnded);
        }
    }

    private static async Task ConnectAsync(ClientWebSocket socket, IViewerTerminal terminal, CancellationToken cancellation)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        lifetime.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = lifetime.Token;
        using var stream = new RelayStream(socket);
        var greeting = await stream.ReadGreetingAsync(ct);
        using var session = new ViewerSession(terminal);
        session.Closed += (_, _) => lifetime.Cancel();
        await session.ConnectAsync(stream, ct);
        var host = await session.VerifyHostAsync(greeting.Fingerprint, ct);
        if (!await session.SignInAsync(stream, greeting, host, ct))
        {
            terminal.Failed("SSH sign-in failed. Check the username and authorized public key.");
            return;
        }
        try
        {
            using var channel = await session.OpenChannelAsync(SshChannel.SessionChannelType, ct);
            await new ViewerShell(terminal).ShellAsync(channel, lifetime);
        }
        catch (SshChannelException) { terminal.Failed("The SSH server refused a terminal session."); }
    }

    private async Task<string> VerifyHostAsync(string expected, CancellationToken ct)
    {
        string? trusted = null;
        void CheckHost(object? sender, SshAuthenticatingEventArgs e)
        {
            if (e.AuthenticationType != SshAuthenticationType.ServerPublicKey || e.PublicKey is null) return;
            var digest = SHA256.HashData(e.PublicKey.GetPublicKeyBytes().Span);
            var fingerprint = "SHA256:" + Convert.ToBase64String(digest).TrimEnd('=');
            e.AuthenticationTask = ApproveAsync(fingerprint);
        }
        async Task<ClaimsPrincipal?> ApproveAsync(string fingerprint)
        {
            if (expected != fingerprint)
            {
                if (expected.Length != 0)
                {
                    terminal.Failed("SSH host key changed. Check the fingerprint with the administrator.");
                    return null;
                }
                if (!await terminal.TrustAsync(fingerprint, ct))
                {
                    terminal.Failed("Host not trusted.");
                    return null;
                }
            }
            trusted = fingerprint;
            return new ClaimsPrincipal();
        }
        Authenticating += CheckHost;
        try
        {
            if (!await AuthenticateServerAsync(ct) || trusted is null) throw new CryptographicException("SSH host not verified.");
            return trusted;
        }
        finally { Authenticating -= CheckHost; }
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
        var algorithm = ViewerAlgorithms.SelectLoginAlgorithm(this);
        if (algorithm is null)
        {
            terminal.Failed("The SSH server does not support RSA SHA-2 login signatures.");
            return null;
        }
        var id = SessionId ?? throw new CryptographicException("Missing SSH session ID.");
        var reply = await stream.SignAsync(new(id, host, algorithm.Name), ct);
        if (reply is not { Error: null, Signature: { } signature })
        {
            terminal.Failed(reply.Error ?? "Missing SSH login signature.");
            return null;
        }
        key.LoginSignature = signature;
        return key;
    }
}
