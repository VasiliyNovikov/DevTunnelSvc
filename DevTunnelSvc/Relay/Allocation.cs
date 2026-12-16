using System.Diagnostics.Metrics;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Relay;

internal sealed class Allocation(SavedTunnel saved, Counter<long> traffic)
{
    private readonly Lock totals = new();
    private readonly Dictionary<int, long> portBytes = saved.PortBytes;
    private long bytes = saved.PortBytes.Values.Sum();
    private int[] lastPorts = saved.LastPorts;
    private DateTimeOffset deadline = saved.ExpiresAt;
    private bool dirty;
    internal bool MetadataChanged { get; private set; }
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
        Host = host;
        deadline = until;
        if (host is { Ports.Count: > 0 }) lastPorts = [.. host.Ports.Keys.Order()];
        MetadataChanged = true;
    }

    internal SavedTunnel? TakeCheckpoint(DateTimeOffset until)
    {
        lock (totals)
        {
            // An active lease needs a recent deadline even if it carries no traffic before a crash.
            if (Host is null && !dirty && !MetadataChanged) return null;
            MetadataChanged = false;
            dirty = false;
            return new(1, User, Name, Expires ?? until, lastPorts, new(portBytes));
        }
    }

    internal void RetryCheckpoint()
    {
        lock (totals) dirty = true;
    }
}
