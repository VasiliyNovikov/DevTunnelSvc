using System.Globalization;
using System.Text.Json;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal sealed class TunnelService : IAsyncDisposable
{
    private readonly TunnelProviders providers;
    private readonly SessionCredential credential;
    private readonly MappingFile mappings;
    private readonly Action<string> writeEvent;
    private readonly Dictionary<string, MappingSession> sessions = new(StringComparer.Ordinal);
    private IEnumerable<Mapping> SavedMappings => sessions.Values.Where(s => s.Saved).Select(s => s.Map);

    internal TunnelService(TunnelProviders providers, SessionCredential credential, MappingFile mappings, Action<string> writeEvent)
    {
        this.providers = providers;
        this.credential = credential;
        this.mappings = mappings;
        this.writeEvent = writeEvent;
        Restore(mappings.Read());
    }

    private void Restore(IEnumerable<Mapping> saved)
    {
        foreach (var map in saved)
        {
            // Before v0.1.23, several client mappings could share a tunnel port. Restore only the first.
            if (sessions.ContainsKey(map.Name)) writeEvent("Skipped a saved client mapping that repeats a tunnel port.");
            else sessions.Add(map.Name, Track(map));
        }
    }

    // The local control server serializes commands; SDK sessions continue independently.
    public async Task<string> ExecuteAsync(Request request, CancellationToken ct)
    {
        var operation = "request";
        try
        {
            var execute = ResolveCommand(request, ct);
            // Only a recognized command name may reach the log, never the request or its result.
            operation = request.Command;
            var result = await execute();
            if (operation is not ("status" or "service-pid" or LocalStatus.Command)) writeEvent($"Command {operation} completed.");
            return result;
        }
        catch (Exception ex) { writeEvent($"Control {operation} failed: {AppLog.ErrorCode(ex)}"); throw; }
    }

    private Func<Task<string>> ResolveCommand(Request request, CancellationToken ct)
    {
        request.RequireCompatible();
        return request.Command switch
        {
            "login" => () => LoginAsync(request.SignIn, ct),
            "mapping-import-status" => () => Task.FromResult(mappings.ImportPending ? "pending" : "complete"),
            "login-with-mappings" => () => EnrollAsync(request, ct),
            "status" => () => Task.FromResult(Status()),
            LocalStatus.Command => () => Task.FromResult(JsonSerializer.Serialize(
                new LocalStatus(credential.IsSignedIn, [.. sessions.Values.Select(LocalMappingStatus.From)], providers.Servers.All.Count != 0, providers.HasRelays), StatusJson.Default.LocalStatus)),
            "service-pid" => () => Task.FromResult(Environment.ProcessId.ToString(CultureInfo.InvariantCulture)),
            "logout" => () => EndSessionAsync(logout: true),
            "host" or "host-with-protocol" or "host-app" or "host-elevated-app" or "connect" => () => OpenAsync(request, ct),
            "prepare-app-elevation" => () => PrepareElevationAsync(request),
            "unhost" => () => RemoveMappingAsync(request.Tunnel, host: true),
            "disconnect-tunnel-port" => () => RemoveMappingAsync(request.Tunnel, host: false),
            // Older CLIs name a client mapping by its listen port. Never let that match another mapping's tunnel port.
            "disconnect" => () => RemoveMappingAsync(RenamedClient(request.Tunnel), host: false),
            // A v3 CLI's "stop" wire request removes a named mapping; never reinterpret it as shutdown.
            "stop" => () => RemoveMappingAsync(RenamedClient(request.Tunnel), host: null),
            "shutdown" => () => EndSessionAsync(logout: false),
            "shutdown-for-update" => () => request.ServicePid == Environment.ProcessId ? EndSessionAsync(logout: false)
                : throw new InvalidOperationException("The selected service instance has changed. Check for updates again."),
            _ => ResolveCatalogCommand(request, ct),
        };
    }

    private Func<Task<string>> ResolveCatalogCommand(Request request, CancellationToken ct) => request.Command switch
    {
        "create" => () => providers.Cloud.CreateAsync(tunnelId: null, region: null, ct),
        // Distinct commands keep older services from silently ignoring the requested provider, ID or region.
        "create-in-region" => () => providers.Cloud.CreateAsync(tunnelId: null, request.Region ?? throw new ArgumentException("Missing region."), ct),
        "create-with-id" => () => providers.Cloud.CreateAsync(TunnelKey.RequireId(request.Tunnel), request.Region, ct),
        "create-ssh" => () => providers.Named(request.Server).CreateAsync(request.Tunnel, null, ct),
        "server-add" => () => Task.FromResult(providers.Register(request.Registration)),
        "relay-add" => () => Task.FromResult(providers.RegisterRelay(request.Server, request.RelayOrigin)),
        "relay-origin" => () => Task.FromResult(providers.Relays.Get(request.Server).Server.Origin.AbsoluteUri),
        "relay-login" => () => LoginRelayAsync(request, ct),
        "server-remove" => () => RemoveServerAsync(TunnelKey.RequireName(request.Server), ct),
        "server-list" => () => Task.FromResult(providers.Registered()),
        "list" => () => ListAsync(ct),
        "list-ssh" => async () => TunnelSummary.FormatTable(await providers.Named(request.Server).ListAsync(ct)),
        "regions" => () => RegionsAsync(ct),
        "delete" => () => DeleteAsync(TunnelKey.Parse(request.Tunnel), ct),
        _ => throw new ArgumentException("Unknown service command."),
    };

    private async Task<string> LoginRelayAsync(Request request, CancellationToken ct)
    {
        var provider = providers.Relays.Get(request.Server);
        if (provider.Server.Origin.AbsoluteUri != request.RelayOrigin)
            throw new InvalidOperationException("Relay registration changed during sign-in. Start login again.");
        if (sessions.Values.Any(s => s.Map.Tunnel.Server == request.Server))
            throw new InvalidOperationException("Remove the relay's mappings before changing accounts.");
        mappings.Save(SavedMappings);
        await provider.Login.ReplaceAsync(request.SignIn ?? throw new ArgumentException("Missing relay sign-in."), ct);
        return $"Signed in to {provider.Server.Name}.";
    }

    private Task<string> RemoveServerAsync(string server, CancellationToken ct)
    {
        if (sessions.Values.Any(s => s.Map.Tunnel.Server == server))
            throw new InvalidOperationException("Remove this server's mappings with 'unhost' or 'disconnect' first.");
        return providers.RemoveAsync(server, ct);
    }

    private async Task<string> LoginAsync(GitHubCredential? signIn, CancellationToken ct)
    {
        if (sessions.Values.Any(s => s.Map.Tunnel.Server is null))
            throw new InvalidOperationException("Use 'unhost' or 'disconnect' to remove active mappings before changing accounts.");
        if (signIn is null) throw new ArgumentException("Missing sign-in credential.");
        // A failed logout must not carry a previous account's saved routes into a new grant.
        mappings.Save(SavedMappings);
        await credential.ReplaceAsync(signIn, ct);
        return "Signed in. Credential saved.";
    }

    private async Task<string> EnrollAsync(Request request, CancellationToken ct)
    {
        if (!mappings.ImportPending || request.Import is null) throw new InvalidOperationException("Mapping enrollment is not pending.");
        var imported = MappingFile.Imported(request.Import);
        var routes = imported.Where(map => map.Tunnel.Server is null && !map.HostsApp).ToArray();
        var message = await LoginAsync(request.SignIn, ct);
        mappings.Save(SavedMappings.Concat(routes));
        Restore(routes);
        mappings.FinishImport();
        var notice = imported.Length == routes.Length ? "" : " Personal SSH mappings were not imported. Register SSH and HTTPS relays separately. Apps require the per-user service.";
        return $"{message} Imported {routes.Length} saved mappings.{notice}";
    }

    private string Status() => string.Join(Environment.NewLine,
        sessions.Values.Select(s => $"{s.Map.Name}  {s.State}  {s.Description}")
            .Prepend(credential.IsSignedIn ? "Service running; signed in." : "Service running; signed out."));

    private async Task<string> ListAsync(CancellationToken ct) => (await providers.ListAsync(ct)).Format();

    private async Task<string> RegionsAsync(CancellationToken ct) => TunnelRegion.FormatTable(await providers.Cloud.ListRegionsAsync(ct));

    private Task<string> PrepareElevationAsync(Request request)
    {
        var map = Mapping.Create(host: true, request.Tunnel, request.TunnelPort, request.LocalPort);
        providers.RequireElevation(map.Tunnel);
        CheckDuplicate(map, renewing: true);
        return Task.FromResult(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    }

    private async Task<string> OpenAsync(Request request, CancellationToken ct)
    {
        var map = request.OpenMapping();
        if (map.ApprovalId.HasValue && request.ServicePid != Environment.ProcessId)
            throw new InvalidOperationException("The service changed during approval. Run 'host-app --elevated' again.");
        var previous = CheckDuplicate(map, map.ApprovalId.HasValue);
        var relay = await OpenMappingAsync(map, ct);
        try { mappings.Save(SavedMappings.Where(m => m.Name != map.Name).Append(map)); }
        catch { await relay.DisposeAsync(); throw; }
        var session = Track(map, relay);
        sessions[map.Name] = session;
        if (previous is not null) await previous.DisposeAsync();
        return $"{map.Name}  {session.Description}";
    }

    private MappingSession? CheckDuplicate(Mapping map, bool renewing)
    {
        if (sessions.TryGetValue(map.Name, out var current))
        {
            if (renewing && current.AwaitingElevation && current.Map.LocalPort == map.LocalPort) return current;
            throw new InvalidOperationException($"Mapping {map.Name} already exists.");
        }
        // With relay protocol v2, a tunnel's ports share one SSH session, which forwards to each local port only once.
        if (map.Host && map.Tunnel.Server is null && sessions.Values.Any(s => s.Map.Host && s.Map.Tunnel == map.Tunnel && s.Map.LocalPort == map.LocalPort))
            throw new InvalidOperationException($"Tunnel {map.Tunnel} already forwards a port to localhost:{map.LocalPort}.");
        return null;
    }

    private MappingSession Track(Mapping map, ILiveTunnel? connected = null) =>
        new(map, ct => OpenMappingAsync(map, ct), Task.Delay, writeEvent, connected);

    private Task<ILiveTunnel> OpenMappingAsync(Mapping map, CancellationToken ct) => providers.OpenAsync(map, writeEvent, ct);

    private string? RenamedClient(string? legacyName) => sessions.Values.FirstOrDefault(s => s.Map.WasNamed(legacyName))?.Map.Name;

    private async Task<string> RemoveMappingAsync(string? name, bool? host)
    {
        if (name is null || !sessions.TryGetValue(name, out var item))
            throw new ArgumentException("Mapping not found. Use 'status' to see mapping names.");
        if (host is not null && item.Map.Host != host)
            throw new ArgumentException(item.Map.Host ? "This is a host mapping. Use 'unhost'." : "This is a client mapping. Use 'disconnect'.");
        // Retain the locator for retry until the helper has acknowledged revocation.
        await providers.RevokeAsync(item.Map, CancellationToken.None);
        mappings.Save(SavedMappings.Where(map => map.Name != name));
        item.Saved = false;
        await item.DisposeAsync();
        sessions.Remove(name);
        return host == false ? $"Disconnected {name}." : $"Stopped {name}.";
    }

    private async Task<string> DeleteAsync(TunnelKey key, CancellationToken ct)
    {
        if (sessions.Values.Any(s => s.Map.Tunnel == key))
            throw new InvalidOperationException("Use 'unhost' or 'disconnect' to remove this tunnel's active mappings before deleting it.");
        return await providers.For(key).DeleteAsync(key, ct) ? $"Deleted {key}." : throw new InvalidOperationException($"Tunnel {key} was not found.");
    }

    private async Task<string> EndSessionAsync(bool logout)
    {
        if (logout) await providers.RevokeApprovalsAsync();
        try { await DisposeAsync(); }
        finally
        {
            if (logout)
            {
                try { mappings.FinishImport(); mappings.Save([]); }
                finally { await Task.WhenAll(credential.ReplaceAsync(null, CancellationToken.None), providers.LogoutAsync()); }
            }
        }
        return logout ? "Signed out. Saved credential removed." : "Service stopping.";
    }

    public async ValueTask DisposeAsync()
    {
        try { await Task.WhenAll(sessions.Values.Select(s => s.DisposeAsync().AsTask())); }
        finally { sessions.Clear(); }
    }
}
