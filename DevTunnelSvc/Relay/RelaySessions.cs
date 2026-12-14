using System.Security.Cryptography;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Relay;

internal sealed class RelayLifetime : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    internal RelayLifetime() => Ended = lifetime.Token;
    internal CancellationToken Ended { get; }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }
}

internal sealed class RelaySession(long user, DateTimeOffset expires) : IDisposable
{
    private readonly RelayLifetime lifetime = new();
    internal long User { get; } = user;
    internal DateTimeOffset Expires { get; set; } = expires;
    internal CancellationToken Ended => lifetime.Ended;
    public void Dispose() => lifetime.Dispose();
}

internal sealed class RelaySessions(TimeProvider clock) : IDisposable
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, RelaySession> sessions = new(StringComparer.Ordinal);

    internal RelaySession? Find(string? token)
    {
        if (token is not { Length: 64 }) return null;
        lock (gate)
        {
            var session = sessions.GetValueOrDefault(token);
            return session?.Expires > clock.GetUtcNow() ? session : null;
        }
    }

    internal RelayAccess? Issue(long user, string? previous)
    {
        var expires = clock.GetUtcNow().AddSeconds(RelayApi.TokenLifetimeSeconds);
        lock (gate)
        {
            // Rotate only the bearer. Sockets belong to the verified session, not to a particular token.
            var session = Find(previous);
            if (session is not null)
            {
                if (session.User != user) throw new RelayError(403, "Cannot renew a session for a different user.");
                sessions.Remove(previous!);
                session.Expires = expires;
            }
            else
            {
                if (sessions.Count >= 4096 || sessions.Values.Count(s => s.User == user) >= 32) return null;
                session = new(user, expires);
            }
            var token = RandomNumberGenerator.GetHexString(64);
            sessions.Add(token, session);
            return new(token, RelayApi.TokenLifetimeSeconds);
        }
    }

    internal void Expire() => RemoveThrough(clock.GetUtcNow());
    public void Dispose() => RemoveThrough(DateTimeOffset.MaxValue);

    private void RemoveThrough(DateTimeOffset cutoff)
    {
        KeyValuePair<string, RelaySession>[] expired;
        lock (gate)
        {
            expired = [.. sessions.Where(pair => pair.Value.Expires <= cutoff)];
            foreach (var pair in expired) sessions.Remove(pair.Key);
        }
        foreach (var pair in expired) pair.Value.Dispose();
    }
}
