using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Events;
using Microsoft.DevTunnels.Ssh.Messages;

namespace DevTunnelSvc.Apps;

// One authenticated session channel per TCP connection. No shell, exec, subsystems or forwarding services.
internal sealed class AppSession : IDisposable
{
    private readonly AppTerminal terminal = new();
    private readonly TaskCompletionSource<SshStream> start = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SshStream? stream;
    private bool accepted;

    internal async Task RunAsync(TcpClient client, HostedApp app, AppAccess access, IKeyPair key, TraceSource trace, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        using var session = new SshServerSession(AppAccess.Configuration(), trace) { Credentials = new SshServerCredentials(key) };
        session.Authenticating += access.Authenticate;
        session.ChannelOpening += (_, e) => OpenChannel(e, lifetime);
        session.Closed += (_, _) => lifetime.Cancel();
        using var interrupt = lifetime.Token.Register(client.Dispose);
        client.NoDelay = true;
        await session.ConnectAsync(client.GetStream(), lifetime.Token);
        var ssh = await start.Task.WaitAsync(lifetime.Token);
        lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
        await terminal.RunAsync(app, ssh, lifetime.Token);
    }

    private void OpenChannel(SshChannelOpeningEventArgs e, CancellationTokenSource lifetime)
    {
        var channel = e.Channel;
        if (!e.IsRemoteRequest || channel.Session.Principal is null || channel.ChannelType != SshChannel.SessionChannelType || stream is not null)
        {
            e.FailureReason = SshChannelOpenFailureReason.AdministrativelyProhibited;
            return;
        }
        stream = new SshStream(channel);
        channel.Closed += (_, _) => lifetime.Cancel();
        channel.Request += HandleRequest;
    }

    private void HandleRequest(object? sender, SshRequestEventArgs<ChannelRequestMessage> e)
    {
        if (e.Principal is null) return;
        switch (e.RequestType)
        {
            case ChannelRequestTypes.Terminal:
                e.IsAuthorized = terminal.Request(e.Request.ConvertTo<TerminalRequestMessage>());
                break;
            case ChannelRequestTypes.Shell when terminal.Requested && !accepted:
                // A normal interactive SSH login requests "shell". Only start the locally configured argv.
                accepted = e.IsAuthorized = true;
                e.ResponseContinuation = _ => { start.TrySetResult(stream!); return Task.CompletedTask; };
                break;
            case "window-change" when terminal.Requested:
                var size = e.Request.ConvertTo<WindowChange>();
                e.IsAuthorized = terminal.Resize(size.Columns, size.Rows);
                break;
            case ChannelRequestTypes.Signal when accepted && e.Request is ChannelSignalMessage signal:
                e.IsAuthorized = terminal.Signal(signal.Signal);
                break;
        }
    }

    public void Dispose() => stream?.Dispose();
}
