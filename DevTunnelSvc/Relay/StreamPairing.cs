using System.Net.WebSockets;
using System.Threading.Channels;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Relay;

internal sealed class HostLease(Allocation tunnel, RelaySession session) : IDisposable
{
    internal Guid Id { get; } = Guid.NewGuid();
    internal Allocation Tunnel => tunnel;
    internal RelaySession Session => session;
    internal RelayLifetime Lifetime { get; } = new();
    internal Dictionary<int, RelayLifetime> Ports { get; } = [];
    internal Channel<RelayNotice> Notices { get; } = Channel.CreateBounded<RelayNotice>(RelayApi.StreamLimit);

    public void Dispose()
    {
        Lifetime.Dispose();
        Notices.Writer.TryComplete();
        foreach (var route in Ports.Values) route.Dispose();
    }
}

internal sealed record BrowserRoute(long User, string Name, int Port, CancellationToken Withdrawn);

internal sealed class StreamPair(HostLease host, int port, CancellationToken withdrawn)
{
    internal Guid Id { get; } = Guid.NewGuid();
    internal HostLease Host => host;
    internal CancellationToken Withdrawn => withdrawn;
    internal TaskCompletionSource<WebSocket> Target { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void CountToHost(int size) => Host.Tunnel.Count(port, size, "to_host");
    internal void CountToClient(int size) => Host.Tunnel.Count(port, size, "to_client");

    internal Task<WebSocket> ConnectAsync(CancellationToken ct)
    {
        if (!Host.Notices.Writer.TryWrite(new(Id, port))) throw RelayError.Full();
        return Target.Task.WaitAsync(RelayApi.HandshakeTimeout, ct);
    }
}

public sealed partial class TunnelRegistry
{
    private readonly Dictionary<Guid, StreamPair> pending = [];
    private readonly Dictionary<long, int> streams = [], watchers = [], viewerControls = [];

    private static void Reserve(Dictionary<long, int> usage, long user)
    {
        var count = usage.GetValueOrDefault(user);
        if (count >= RelayApi.StreamLimit || usage.Values.Sum() >= 1024) throw RelayError.Full();
        usage[user] = count + 1;
    }

    private static void Return(Dictionary<long, int> usage, long user)
    {
        if (--usage[user] == 0) usage.Remove(user);
    }

    private (HostLease Host, CancellationToken Withdrawn) Route(long user, string name, int port)
    {
        var host = Find(user, name).Host;
        if (host is null || !host.Ports.TryGetValue(port, out var route)) throw RelayError.Missing();
        return (host, route.Ended);
    }

    internal CancellationToken Watch(long user, string name, int port)
    {
        lock (gate)
        {
            var route = Route(user, name, port);
            Reserve(watchers, user);
            return route.Withdrawn;
        }
    }

    internal void Unwatch(long user)
    {
        lock (gate) Return(watchers, user);
    }

    internal void ReserveViewerControl(long user)
    {
        lock (gate) Reserve(viewerControls, user);
    }

    internal void ReleaseViewerControl(long user)
    {
        lock (gate) Return(viewerControls, user);
    }

    internal BrowserRoute Capture(long user, string name, int port)
    {
        lock (gate) return new(user, name, port, Route(user, name, port).Withdrawn);
    }

    internal StreamPair Begin(long user, string name, int port, CancellationToken? expected = null)
    {
        lock (gate)
        {
            var (host, withdrawn) = Route(user, name, port);
            if (expected.HasValue && expected.Value != withdrawn) throw RelayError.Missing();
            Reserve(streams, user);
            var pair = new StreamPair(host, port, withdrawn);
            pending.Add(pair.Id, pair);
            host.Tunnel.Connections++;
            return pair;
        }
    }

    internal StreamPair Take(RelaySession session, Guid id)
    {
        lock (gate)
        {
            if (!pending.TryGetValue(id, out var pair) || pair.Host.Session != session || pair.Withdrawn.IsCancellationRequested)
                throw RelayError.Missing();
            pending.Remove(id);
            return pair;
        }
    }

    internal void End(StreamPair pair)
    {
        lock (gate)
        {
            pending.Remove(pair.Id);
            pair.Host.Tunnel.Connections--;
            Return(streams, pair.Host.Session.User);
        }
        pair.Finished.SetResult();
    }
}
