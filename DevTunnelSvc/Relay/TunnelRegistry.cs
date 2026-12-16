using System.Diagnostics.Metrics;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Relay;

internal sealed class RelayError(int status, string message) : Exception(message)
{
    internal int Status { get; } = status;
    internal static RelayError Missing() => new(StatusCodes.Status404NotFound, "Tunnel, host or port not found.");
    internal static RelayError Full() => new(StatusCodes.Status429TooManyRequests, "Relay capacity reached. Try again later.");
    internal static RelayError Storage() => new(StatusCodes.Status503ServiceUnavailable, "Tunnel storage is unavailable.");
}

public sealed partial class TunnelRegistry
{
    private readonly TimeProvider clock;
    private readonly Counter<long> traffic;
    private readonly ITunnelStore? store;
    // Only durable catalog mutations take commits. Never wait for it or perform I/O under gate.
    private readonly Lock commits = new();
    private readonly Lock gate = new();
    private readonly Dictionary<(long User, string Name), Allocation> tunnels = [];
    private readonly Dictionary<Guid, HostLease> hosts = [];
    private DateTimeOffset IdleDeadline => clock.GetUtcNow().AddDays(14);

    public TunnelRegistry(TimeProvider clock, IMeterFactory meters, IConfiguration configuration, IWebHostEnvironment environment,
        ILogger<TunnelRegistry> logger) : this(clock, meters.Create(RelayMetrics.MeterName),
        configuration["Tunnels:DataDirectory"] is { } path ? new TunnelStore(RelayFiles.PrivateDirectory(path, environment), logger) : null)
    { }

    internal TunnelRegistry(TimeProvider clock, Meter meter, ITunnelStore? store = null)
    {
        this.clock = clock;
        this.store = store;
        traffic = meter.CreateCounter<long>("relay.traffic.bytes", "By");
        if (store is not null) Restore(store);
        meter.CreateObservableGauge("relay.tunnels.allocated", () => { lock (gate) return tunnels.Count; });
        meter.CreateObservableGauge("relay.tunnels.hosted", () => { lock (gate) return hosts.Count; });
        meter.CreateObservableGauge("relay.ports.published", () => { lock (gate) return hosts.Values.Sum(h => h.Ports.Count); });
        meter.CreateObservableGauge("relay.streams.pending", () => { lock (gate) return pending.Count; });
        meter.CreateObservableGauge("relay.streams.active", () => { lock (gate) return streams.Values.Sum() - pending.Count; });
    }

    private bool Full(long user) => tunnels.Count >= 2048 || tunnels.Keys.Count(k => k.User == user) >= 64;

    private void Restore(ITunnelStore files)
    {
        var now = clock.GetUtcNow();
        foreach (var saved in files.Read())
        {
            if (saved.ExpiresAt <= now)
            {
                files.TryDelete(saved.User, saved.Name);
                continue;
            }
            if (Full(saved.User)) throw new InvalidDataException("Saved tunnels exceed relay capacity.");
            tunnels.Add((saved.User, saved.Name), new(saved, traffic));
        }
    }

    internal void Checkpoint(bool includeTraffic)
    {
        Expire();
        if (store is null) return;
        Allocation[] current;
        lock (gate) current = [.. tunnels.Values.Where(t => includeTraffic || t.MetadataChanged)];
        foreach (var tunnel in current)
        {
            lock (commits)
            {
                SavedTunnel? snapshot;
                lock (gate)
                {
                    // A name can have been deleted and reused since the sweep started.
                    if (tunnels.GetValueOrDefault((tunnel.User, tunnel.Name)) != tunnel) continue;
                    snapshot = tunnel.TakeCheckpoint(IdleDeadline);
                }
                if (snapshot is not null && !store.TrySave(snapshot)) tunnel.RetryCheckpoint();
            }
        }
    }

    internal RelayTunnel[] List(long user)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            return [.. tunnels.Values.Where(t => t.User == user && !t.Expired(now))
                .OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => t.Snapshot())];
        }
    }

    internal RelayTunnel Allocate(long user, string? requested, bool ensure)
    {
        var name = requested ?? Guid.NewGuid().ToString("N");
        if (!RelayApi.IsName(name)) throw new RelayError(400, "Use 1-32 lowercase letters, digits or hyphens, starting with a letter or digit.");
        if (Existing(user, name, ensure) is { } current) return current;
        lock (commits)
        {
            Expire();
            if (Existing(user, name, ensure) is { } concurrent) return concurrent;
            if (Full(user)) throw RelayError.Full();
            var saved = new SavedTunnel(1, user, name, IdleDeadline, [], []);
            if (store?.TrySave(saved) == false) throw RelayError.Storage();
            var tunnel = new Allocation(saved, traffic);
            lock (gate)
            {
                tunnels.Add((user, name), tunnel);
                return tunnel.Snapshot();
            }
        }
    }

    private RelayTunnel? Existing(long user, string name, bool ensure)
    {
        lock (gate)
        {
            if (!tunnels.TryGetValue((user, name), out var tunnel) || tunnel.Expired(clock.GetUtcNow())) return null;
            if (!ensure) throw new RelayError(409, "This tunnel already exists.");
            if (tunnel.Host is null) tunnel.UpdateHost(null, IdleDeadline);
            return tunnel.Snapshot();
        }
    }

    internal void Delete(long user, string name)
    {
        lock (commits)
        {
            Allocation tunnel;
            lock (gate)
            {
                tunnel = Find(user, name);
                if (tunnel.Host is not null) throw new RelayError(409, "Unhost all ports before deleting this tunnel.");
                tunnels.Remove((user, name));
            }
            if (store?.TryDelete(user, name) == false)
            {
                lock (gate) tunnels.Add((user, name), tunnel);
                throw RelayError.Storage();
            }
        }
    }

    internal void Expire()
    {
        lock (commits)
        {
            var now = clock.GetUtcNow();
            Allocation[] expired;
            lock (gate)
            {
                expired = [.. tunnels.Values.Where(t => t.Expired(now))];
                foreach (var tunnel in expired) tunnels.Remove((tunnel.User, tunnel.Name));
            }
            foreach (var tunnel in expired) store?.TryDelete(tunnel.User, tunnel.Name);
        }
    }

    internal HostLease Claim(RelaySession session, string name)
    {
        lock (gate)
        {
            var tunnel = Find(session.User, name);
            if (tunnel.Expired(clock.GetUtcNow())) throw RelayError.Missing();
            if (tunnel.Host is not null) throw new RelayError(409, "A host is already connected to this tunnel.");
            var host = new HostLease(tunnel, session);
            tunnel.UpdateHost(host, IdleDeadline);
            hosts.Add(host.Id, host);
            return host;
        }
    }

    internal void Release(HostLease host)
    {
        lock (gate)
        {
            if (!hosts.Remove(host.Id)) return;
            host.Tunnel.UpdateHost(null, IdleDeadline);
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
            host.Tunnel.UpdateHost(host, IdleDeadline);
        }
    }

    internal void Withdraw(RelaySession session, Guid id, int port)
    {
        RelayLifetime removed;
        lock (gate)
        {
            var host = Owner(session, id);
            if (!host.Ports.Remove(port, out removed!)) throw RelayError.Missing();
            host.Tunnel.UpdateHost(host, IdleDeadline);
        }
        removed.Dispose();
    }

    private Allocation Find(long user, string name) => tunnels.GetValueOrDefault((user, name)) ?? throw RelayError.Missing();
}
