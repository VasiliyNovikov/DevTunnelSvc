using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal sealed record TunnelListing(IReadOnlyList<TunnelSummary> Tunnels, string? Error = null)
{
    internal string Format()
    {
        var table = TunnelSummary.FormatTable(Tunnels);
        if (Error is null) return table;
        throw new InvalidOperationException(Tunnels.Count == 0 ? Error : $"{table}{Environment.NewLine}{Error}");
    }
}

internal sealed class TunnelProviders(ICloudTunnelProvider cloud, Func<bool> signedIn, SshServers servers, Func<SshServer, ITunnelProvider> ssh)
{
    internal SshServers Servers => servers;
    internal ICloudTunnelProvider Cloud => signedIn() ? cloud :
        throw new InvalidOperationException("Not signed in or saved sign-in expired. Run 'login' first.");

    internal ITunnelProvider For(string? server) => server is null ? Cloud : ssh(servers.Get(server));

    internal async Task<TunnelListing> ListAsync(CancellationToken ct)
    {
        var registered = servers.All;
        if (registered.Count == 0) return new(await Cloud.ListAsync(ct));
        var lists = registered.Select(s => ReadAsync(s.Name, ssh(s), ct)).ToList();
        if (signedIn()) lists.Add(ReadAsync("Microsoft Dev Tunnels", cloud, ct));
        var results = await Task.WhenAll(lists);
        var errors = results.Select(r => r.Error).OfType<string>().ToArray();
        return new([.. results.SelectMany(r => r.Tunnels)], errors.Length == 0 ? null : string.Join(Environment.NewLine, errors));
    }

    private static async Task<TunnelListing> ReadAsync(string name, ITunnelProvider provider, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try { return new(await provider.ListAsync(deadline.Token)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new([], $"Tunnel list timed out on {name}."); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new([], $"Could not list tunnels on {name}: {ControlServer.ErrorMessage(ex)}");
        }
    }
}
