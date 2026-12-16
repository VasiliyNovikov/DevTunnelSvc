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
    private readonly TunnelStore? store;
    private readonly Lock gate = new();
    private readonly Dictionary<(long User, string Name), Allocation> tunnels = [];
    private readonly Dictionary<Guid, HostLease> hosts = [];
    private DateTimeOffset IdleDeadline => clock.GetUtcNow().AddDays(14);

    public TunnelRegistry(TimeProvider clock, IMeterFactory meters, IConfiguration configuration, IWebHostEnvironment environment,
        ILogger<TunnelRegistry> logger) : this(clock, meters.Create(RelayMetrics.MeterName),
        configuration["Tunnels:DataDirectory"] is { } path ? new TunnelStore(RelayFiles.PrivateDirectory(path, environment), logger) : null)
    { }

    internal TunnelRegistry(TimeProvider clock, Meter meter, TunnelStore? store = null)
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

    private void Restore(TunnelStore files)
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
            tunnels.Add((saved.User, saved.Name), new(saved, traffic, files));
        }
    }

    internal void Checkpoint()
    {
        if (store is null) return;
        Allocation[] current;
        lock (gate) current = [.. tunnels.Values];
        foreach (var tunnel in current) tunnel.Checkpoint(IdleDeadline);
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
        lock (gate)
        {
            // Reclaim expired names and capacity even between background sweeps.
            Expire();
            if (tunnels.TryGetValue((user, name), out var existing))
            {
                if (!ensure) throw new RelayError(409, "This tunnel already exists.");
                if (existing.Host is null) existing.Save(IdleDeadline);
                return existing.Snapshot();
            }
            if (Full(user)) throw RelayError.Full();
            var deadline = IdleDeadline;
            var tunnel = new Allocation(new(1, user, name, deadline, [], []), traffic, store);
            tunnel.Save(deadline);
            tunnels.Add((user, name), tunnel);
            return tunnel.Snapshot();
        }
    }

    internal void Delete(long user, string name)
    {
        lock (gate)
        {
            var tunnel = Find(user, name);
            if (tunnel.Host is not null) throw new RelayError(409, "Unhost all ports before deleting this tunnel.");
            tunnel.Forget(expired: false);
            tunnels.Remove((user, name));
        }
    }

    internal void Expire()
    {
        var now = clock.GetUtcNow();
        lock (gate)
        {
            foreach (var (key, tunnel) in tunnels)
            {
                if (!tunnel.Expired(now)) continue;
                tunnel.Forget(expired: true);
                tunnels.Remove(key);
            }
        }
    }

    internal HostLease Claim(RelaySession session, string name)
    {
        lock (gate)
        {
            var tunnel = Find(session.User, name);
            if (tunnel.Expired(clock.GetUtcNow())) throw RelayError.Missing();
            if (tunnel.Host is not null) throw new RelayError(409, "A host is already connected to this tunnel.");
            var host = tunnel.Claim(session, IdleDeadline);
            hosts.Add(host.Id, host);
            return host;
        }
    }

    internal void Release(HostLease host)
    {
        lock (gate)
        {
            if (!hosts.Remove(host.Id)) return;
            host.Tunnel.Release(IdleDeadline);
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
            host.Tunnel.Save(IdleDeadline, [.. host.Ports.Keys.Append(port).Order()]);
            host.Ports.Add(port, new());
        }
    }

    internal void Withdraw(RelaySession session, Guid id, int port)
    {
        RelayLifetime removed;
        lock (gate)
        {
            var host = Owner(session, id);
            if (!host.Ports.TryGetValue(port, out removed!)) throw RelayError.Missing();
            if (host.Ports.Count > 1) host.Tunnel.Save(IdleDeadline, [.. host.Ports.Keys.Where(p => p != port).Order()]);
            host.Ports.Remove(port);
        }
        removed.Dispose();
    }

    private Allocation Find(long user, string name) => tunnels.GetValueOrDefault((user, name)) ?? throw RelayError.Missing();
}
