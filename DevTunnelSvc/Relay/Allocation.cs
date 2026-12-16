using System.Diagnostics.Metrics;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Relay;

internal sealed class Allocation(SavedTunnel saved, Counter<long> traffic, TunnelStore? store)
{
    private readonly Lock writes = new();
    private readonly Lock totals = new();
    private readonly Dictionary<int, long> portBytes = saved.PortBytes;
    private long bytes = saved.PortBytes.Values.Sum();
    private int[] lastPorts = saved.LastPorts;
    private DateTimeOffset deadline = saved.ExpiresAt;
    private volatile bool dirty;
    private bool forgotten;
    internal long User { get; } = saved.User;
    internal string Name { get; } = saved.Name;
    internal HostLease? Host { get; private set; }
    private DateTimeOffset? Expires => Host is null ? deadline : null;
    internal int Connections { get; set; }
    internal bool Expired(DateTimeOffset now) => Expires <= now;

    internal void Count(int port, int size, string direction)
    {
        lock (totals)
        {
            portBytes[port] = portBytes.GetValueOrDefault(port) + size;
            bytes += size;
            dirty = true;
        }
        traffic.Add(size, new KeyValuePair<string, object?>("direction", direction));
    }

    internal RelayTunnel Snapshot()
    {
        int[] live = Host is null ? [] : [.. Host.Ports.Keys.Order()];
        var display = Host is null ? lastPorts : live;
        lock (totals)
            return new(Name, Host is not null, live, Connections, bytes, Expires,
                [.. display.Select(port => new RelayPortTraffic(port, portBytes.GetValueOrDefault(port)))]);
    }

    internal void UpdateHost(HostLease? host, DateTimeOffset until)
    {
        lock (writes)
        {
            Host = host;
            deadline = until;
            if (host is { Ports.Count: > 0 }) lastPorts = [.. host.Ports.Keys.Order()];
            // Storage failure must not reject a live route change or strand a dead lease.
            // Keep the current state and retry at the next checkpoint.
            SaveSnapshot(until);
        }
    }

    internal void Forget(bool expired)
    {
        lock (writes)
        {
            if (store?.TryDelete(User, Name) == false && !expired) throw RelayError.Storage();
            forgotten = true;
        }
    }

    internal void Checkpoint(DateTimeOffset until)
    {
        lock (writes)
        {
            // An active lease needs a recent deadline even if it carries no traffic before a crash.
            if (!forgotten && (Host is not null || dirty)) SaveSnapshot(Expires ?? until);
        }
    }

    private void SaveSnapshot(DateTimeOffset until)
    {
        if (store is null) return;
        SavedTunnel snapshot;
        lock (totals)
        {
            snapshot = new(1, User, Name, until, lastPorts, new(portBytes));
            dirty = false;
        }
        if (!store.TrySave(snapshot)) dirty = true;
    }
}
