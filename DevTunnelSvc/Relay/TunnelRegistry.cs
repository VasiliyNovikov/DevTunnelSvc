using System.Diagnostics.Metrics;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Relay;

internal sealed class RelayError(int status, string message) : Exception(message)
{
    internal int Status { get; } = status;
    internal static RelayError Missing() => new(StatusCodes.Status404NotFound, "Tunnel, host or port not found.");
    internal static RelayError Full() => new(StatusCodes.Status429TooManyRequests, "Relay capacity reached. Try again later.");
}

internal sealed class Allocation(long user, string name, Counter<long> traffic)
{
    private long bytes;
    internal long User { get; } = user;
    internal string Name { get; } = name;
    internal DateTimeOffset? Expires { get; set; }
    internal HostLease? Host { get; set; }
    internal int Connections { get; set; }
    internal void CountToHost(int size) => Count(size, "to_host");
    internal void CountToClient(int size) => Count(size, "to_client");

    private void Count(int size, string direction)
    {
        Interlocked.Add(ref bytes, size);
        traffic.Add(size, new KeyValuePair<string, object?>("direction", direction));
    }

    internal RelayTunnel Snapshot() => new(Name, Host is not null, Host is null ? [] : [.. Host.Ports.Keys.Order()],
        Connections, Interlocked.Read(ref bytes), Expires);
}

public sealed partial class TunnelRegistry
{
    private readonly TimeProvider clock;
    private readonly Counter<long> traffic;
    private readonly Lock gate = new();
    private readonly Dictionary<(long User, string Name), Allocation> tunnels = [];
    private readonly Dictionary<Guid, HostLease> hosts = [];
    private DateTimeOffset IdleDeadline => clock.GetUtcNow().AddMinutes(15);

    public TunnelRegistry(TimeProvider clock, IMeterFactory meters) : this(clock, meters.Create(RelayMetrics.MeterName)) { }

    internal TunnelRegistry(TimeProvider clock, Meter meter)
    {
        this.clock = clock;
        traffic = meter.CreateCounter<long>("relay.traffic.bytes", "By");
        meter.CreateObservableGauge("relay.tunnels.allocated", () => { lock (gate) return tunnels.Count; });
        meter.CreateObservableGauge("relay.tunnels.hosted", () => { lock (gate) return hosts.Count; });
        meter.CreateObservableGauge("relay.ports.published", () => { lock (gate) return hosts.Values.Sum(h => h.Ports.Count); });
        meter.CreateObservableGauge("relay.streams.pending", () => { lock (gate) return pending.Count; });
        meter.CreateObservableGauge("relay.streams.active", () => { lock (gate) return streams.Values.Sum() - pending.Count; });
    }

    internal RelayTunnel[] List(long user)
    {
        lock (gate) return [.. tunnels.Values.Where(t => t.User == user).OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => t.Snapshot())];
    }

    internal RelayTunnel Allocate(long user, string? requested, bool ensure)
    {
        var name = requested ?? Guid.NewGuid().ToString("N");
        if (!RelayApi.IsName(name)) throw new RelayError(400, "Use 1-32 lowercase letters, digits or hyphens, starting with a letter or digit.");
        lock (gate)
        {
            if (tunnels.TryGetValue((user, name), out var existing))
            {
                if (!ensure) throw new RelayError(409, "This tunnel already exists.");
                if (existing.Host is null) existing.Expires = IdleDeadline;
                return existing.Snapshot();
            }
            if (tunnels.Count >= 2048 || tunnels.Keys.Count(k => k.User == user) >= 64) throw RelayError.Full();
            var tunnel = new Allocation(user, name, traffic) { Expires = IdleDeadline };
            tunnels.Add((user, name), tunnel);
            return tunnel.Snapshot();
        }
    }

    internal void Delete(long user, string name)
    {
        lock (gate)
        {
            if (Find(user, name).Host is not null) throw new RelayError(409, "Unhost all ports before deleting this tunnel.");
            tunnels.Remove((user, name));
        }
    }

    internal void Expire()
    {
        var now = clock.GetUtcNow();
        lock (gate)
        {
            foreach (var (key, tunnel) in tunnels)
                if (tunnel.Expires <= now) tunnels.Remove(key);
        }
    }

    internal HostLease Claim(RelaySession session, string name)
    {
        lock (gate)
        {
            var tunnel = Find(session.User, name);
            if (tunnel.Host is not null) throw new RelayError(409, "A host is already connected to this tunnel.");
            var host = new HostLease(tunnel, session);
            hosts.Add(host.Id, host);
            tunnel.Expires = null;
            return tunnel.Host = host;
        }
    }

    internal void Release(HostLease host)
    {
        lock (gate)
        {
            if (!hosts.Remove(host.Id)) return;
            host.Tunnel.Host = null;
            host.Tunnel.Expires = IdleDeadline;
        }
        host.Dispose();
    }

    internal HostLease Owner(RelaySession session, Guid id)
    {
        lock (gate) return hosts.TryGetValue(id, out var host) && host.Session == session ? host : throw RelayError.Missing();
    }

    internal void Publish(RelaySession session, Guid id, int port)
    {
        if (port is < 1 or > 65535) throw new RelayError(400, "Invalid TCP port.");
        lock (gate)
        {
            var host = Owner(session, id);
            if (host.Ports.ContainsKey(port)) return;
            if (host.Ports.Count >= RelayApi.PortLimit) throw RelayError.Full();
            host.Ports.Add(port, new());
        }
    }

    internal void Withdraw(RelaySession session, Guid id, int port)
    {
        RelayLifetime removed;
        lock (gate)
        {
            if (!Owner(session, id).Ports.Remove(port, out removed!)) throw RelayError.Missing();
        }
        removed.Dispose();
    }

    private Allocation Find(long user, string name) => tunnels.GetValueOrDefault((user, name)) ?? throw RelayError.Missing();
}
