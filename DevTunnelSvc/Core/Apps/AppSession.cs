using System.Diagnostics;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Events;
using Microsoft.DevTunnels.Ssh.Messages;

namespace DevTunnelSvc.Apps;

// One authenticated session per connection. A fixed app can only answer a PTY-backed shell request.
internal sealed class AppSession(HostedApp app, SshPrograms? server, Func<IDictionary<string, string>>? environment) : IDisposable
{
    private readonly AppTerminal terminal = new(environment, server?.Variables);
    private readonly TaskCompletionSource<HostedApp> start = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SshStream? stream;
    private bool accepted;

    internal async Task RunAsync(Stream client, AppAccess access, IKeyPair key, TraceSource trace, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var channelLifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        using var session = new ServerSession(trace) { Credentials = new SshServerCredentials(key) };
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Authenticating += access.Authenticate;
        session.ChannelOpening += (_, e) => OpenChannel(e, channelLifetime);
        session.Closed += (_, _) => { lifetime.Cancel(); disconnected.TrySetResult(); };
        using var interrupt = lifetime.Token.Register(client.Dispose);
        await session.ConnectAsync(client, lifetime.Token);
        var program = await start.Task.WaitAsync(channelLifetime.Token);
        lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
        if (terminal.Requested) await terminal.RunAsync(program, stream!, channelLifetime.Token);
        else await SshCommand.RunAsync(server!, program, stream!, session.Output!, environment, channelLifetime.Token);
        // OpenSSH sends its disconnect after the channel closes. Cutting the transport first can
        // replace a successful exit status with a broken pipe (255).
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    private void OpenChannel(SshChannelOpeningEventArgs e, CancellationTokenSource channelLifetime)
    {
        var channel = e.Channel;
        if (!e.IsRemoteRequest || channel.Session.Principal is null || channel.ChannelType != SshChannel.SessionChannelType || stream is not null)
        {
            e.FailureReason = SshChannelOpenFailureReason.AdministrativelyProhibited;
            return;
        }
        stream = new SshStream(channel);
        channel.Closed += (_, _) => channelLifetime.Cancel();
        channel.Request += (_, request) => HandleRequest(request, channelLifetime);
    }

    private void HandleRequest(SshRequestEventArgs<ChannelRequestMessage> e, CancellationTokenSource lifetime)
    {
        if (e.Principal is null) return;
        switch (e.RequestType)
        {
            case ChannelRequestTypes.Terminal when !accepted:
                e.IsAuthorized = terminal.Request(e.Request.ConvertTo<TerminalRequestMessage>());
                break;
            case "window-change" when terminal.Requested:
                var size = e.Request.ConvertTo<WindowChange>();
                e.IsAuthorized = terminal.Resize(size.Columns, size.Rows);
                break;
            case ChannelRequestTypes.Signal when accepted && e.Request is ChannelSignalMessage signal:
                e.IsAuthorized = Signal(signal.Signal, lifetime);
                break;
            default:
                if (!accepted && SelectProgram(e) is { } program) Accept(e, program);
                break;
        }
    }

    private bool Signal(string? signal, CancellationTokenSource lifetime)
    {
        if (terminal.Requested) return terminal.Signal(signal);
        if (signal is not ("HUP" or "TERM" or "KILL" or "INT")) return false;
        lifetime.Cancel();
        return true;
    }

    private HostedApp? SelectProgram(SshRequestEventArgs<ChannelRequestMessage> e) => e.RequestType switch
    {
        ChannelRequestTypes.Shell when terminal.Requested || server is not null => app,
        ChannelRequestTypes.Command => server?.Command(e.Request.ConvertTo<CommandRequestMessage>().Command),
        "subsystem" when !terminal.Requested && e.Request.ConvertTo<SubsystemRequest>().Name == "sftp" => server?.Sftp,
        _ => null
    };

    private void Accept(SshRequestEventArgs<ChannelRequestMessage> e, HostedApp program)
    {
        if (!terminal.Requested)
        {
            var channel = stream!.Channel;
            ((ServerSession)channel.Session).Output = new CommandOutput(channel);
        }
        accepted = e.IsAuthorized = true;
        e.ResponseContinuation = _ => { start.TrySetResult(program); return Task.CompletedTask; };
    }

    private sealed class SubsystemRequest : ChannelRequestMessage
    {
        internal string? Name { get; private set; }

        protected override void OnRead(ref Microsoft.DevTunnels.Ssh.IO.SshDataReader reader)
        {
            base.OnRead(ref reader);
            Name = reader.ReadString(System.Text.Encoding.ASCII);
        }
    }

    private sealed class ServerSession(TraceSource trace) : SshServerSession(AppAccess.Configuration(), trace)
    {
        internal CommandOutput? Output { get; set; }

        protected override Task HandleMessageAsync(SshMessage message, CancellationToken cancellation)
        {
            if (message is ChannelWindowAdjustMessage adjustment && Output?.Adjust(adjustment) == true)
                return Task.CompletedTask;
            return base.HandleMessageAsync(message, cancellation);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Output?.Dispose();
            base.Dispose(disposing);
        }
    }

    public void Dispose() => stream?.Dispose();
}
