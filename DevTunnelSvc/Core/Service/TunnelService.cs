using System.Globalization;
using System.Text.Json;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal sealed class TunnelService : IAsyncDisposable
{
    private readonly RelayServers relays;
    private readonly AppAccess appAccess;
    private readonly AppElevation? elevation;
    private readonly MappingFile mappings;
    private readonly Action<string> writeEvent;
    private readonly Dictionary<string, MappingSession> sessions = new(StringComparer.Ordinal);
    private IEnumerable<Mapping> SavedMappings => sessions.Values.Where(s => s.Saved).Select(s => s.Map);

    internal TunnelService(RelayServers relays, MappingFile mappings, Action<string> writeEvent, AppAccess appAccess, AppElevation? elevation = null)
    {
        this.relays = relays;
        this.appAccess = appAccess;
        this.elevation = elevation;
        this.mappings = mappings;
        this.writeEvent = writeEvent;
        foreach (var map in mappings.Read()) sessions.Add(map.Name, Track(map));
    }

    // The local control server serializes commands; relay sessions continue independently.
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
            "status" => () => Task.FromResult(Status()),
            LocalStatus.Command => () => Task.FromResult(StatusDetails()),
            "service-pid" => () => Task.FromResult(Environment.ProcessId.ToString(CultureInfo.InvariantCulture)),
            "logout" => () => EndSessionAsync(logout: true),
            "host" or Mapping.HostWithIp or "host-app" or "host-elevated-app" or "host-ssh" or Mapping.ConfiguredSsh or "host-elevated-ssh" or "connect"
                => () => OpenAsync(request, ct),
            "prepare-app-elevation" or "prepare-ssh-elevation" => () => PrepareElevationAsync(request),
            "unhost" => () => RemoveMappingAsync(request.RemovalName, host: true),
            "disconnect-tunnel-port" => () => RemoveMappingAsync(request.RemovalName, host: false),
            // Older CLIs name a client mapping by its listen port. Never let that match another mapping's tunnel port.
            "disconnect" => () => RemoveMappingAsync(RenamedClient(request.RemovalName), host: false),
            // A v3 CLI's "stop" wire request removes a named mapping; never reinterpret it as shutdown.
            "stop" => () => RemoveMappingAsync(RenamedClient(request.RemovalName), host: null),
            "shutdown" => () => EndSessionAsync(logout: false),
            "shutdown-for-update" => () => request.ServicePid == Environment.ProcessId ? EndSessionAsync(logout: false)
                : throw new InvalidOperationException("The selected service instance has changed. Check for updates again."),
            _ => ResolveCatalogCommand(request, ct),
        };
    }

    private Func<Task<string>> ResolveCatalogCommand(Request request, CancellationToken ct) => request.Command switch
    {
        "relay-create" => () => relays.Get(request.Server).CreateAsync(request.Tunnel, ct),
        "relay-add" => () => Task.FromResult(relays.Add(request.Server, request.RelayOrigin)),
        "relay-origin" => () => Task.FromResult(relays.Get(request.Server).Server.Origin.AbsoluteUri),
        "relay-login" => () => LoginRelayAsync(request, ct),
        "server-default" => () => Task.FromResult(request.Server is { } name ? relays.SetDefault(name) : relays.Get(null).Server.Name),
        "server-remove" => () => RemoveServerAsync(request, ct),
        "server-list" => () => Task.FromResult(relays.Registered()),
        "list" or "relay-list" => async () => TunnelSummary.FormatTable(await relays.Get(request.Server).ListAsync(ct)),
        "delete" => () => DeleteAsync(TunnelKey.Parse(request.TunnelName), ct),
        _ => throw new ArgumentException("Unknown service command."),
    };

    private async Task<string> LoginRelayAsync(Request request, CancellationToken ct)
    {
        var provider = relays.Get(TunnelKey.RequireName(request.Server));
        if (provider.Server.Origin.AbsoluteUri != request.RelayOrigin)
            throw new InvalidOperationException("Relay registration changed during sign-in. Start login again.");
        if (sessions.Values.Any(s => s.Map.Tunnel.Server == provider.Server.Name))
            throw new InvalidOperationException("Remove the relay's mappings before changing accounts.");
        // A failed logout must not carry a previous account's saved routes into a new grant.
        mappings.Save(SavedMappings);
        await provider.Login.ReplaceAsync(request.SignIn ?? throw new ArgumentException("Missing relay sign-in."), ct);
        return $"Signed in to {provider.Server.Name}.";
    }

    private Task<string> RemoveServerAsync(Request request, CancellationToken ct)
    {
        var relay = relays.Get(request.Server);
        if (request.RelayOrigin is { } displayed && displayed != relay.Server.Origin.AbsoluteUri)
            throw new InvalidOperationException("This server registration changed. Refresh and try again.");
        if (sessions.Values.Any(s => s.Map.Tunnel.Server == relay.Server.Name))
            throw new InvalidOperationException("Remove this server's mappings with 'unhost' or 'disconnect' first.");
        return relays.RemoveAsync(relay, ct);
    }

    private string Status() => string.Join(Environment.NewLine,
        sessions.Values.Select(s => $"{s.Map.Name}  {s.State}  {s.Description}")
            .Prepend(relays.SignedIn ? "Service running; signed in." : "Service running; signed out."));

    private string StatusDetails()
    {
        // A registered server may have no tunnels yet. Keep the default first and never include grants.
        var status = new LocalStatus(relays.SignedIn, [.. sessions.Values.Select(LocalMappingStatus.From)], relays.All.Count != 0)
        {
            Servers = [.. relays.All.Select(r => new LocalServerStatus(r.Server.Name, r.Login.SignedIn, r.Server.Origin.AbsoluteUri))]
        };
        return JsonSerializer.Serialize(status, StatusJson.Default.LocalStatus);
    }

    private Task<string> PrepareElevationAsync(Request request)
    {
        var map = Mapping.Create(host: true, request.TunnelName, request.TunnelPort, request.LocalPort);
        if (request.Command == "prepare-ssh-elevation") map = map.WithSshServer();
        if (elevation is null) throw new InvalidOperationException("Elevation requires the signed-in Windows per-user service.");
        _ = relays.Get(map.Tunnel.Server);
        CheckDuplicate(map, renewing: true);
        return Task.FromResult(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    }

    private async Task<string> OpenAsync(Request request, CancellationToken ct)
    {
        var map = request.OpenMapping();
        if (map.ApprovalId.HasValue && request.ServicePid != Environment.ProcessId)
            throw new InvalidOperationException("The service changed during approval. Run the original --elevated command again.");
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
            if (renewing && current.AwaitingElevation && current.Map.LocalPort == map.LocalPort && current.Map.IsSshServer == map.IsSshServer)
                return current;
            throw new InvalidOperationException($"Mapping {map.Name} already exists.");
        }
        return null;
    }

    private MappingSession Track(Mapping map, ILiveTunnel? connected = null) =>
        new(map, ct => OpenMappingAsync(map, ct), Task.Delay, writeEvent, connected);

    private async Task<ILiveTunnel> OpenMappingAsync(Mapping map, CancellationToken ct)
    {
        var open = relays.Resolve(map.Tunnel);
        if (!map.HasSshEndpoint) return await open(map, ct);
        var endpoint = map.ApprovalId.HasValue
            ? await (elevation ?? throw new ApprovalRequiredException()).AttachAsync(map, ct)
            : AppEndpoint.ForUser(map, appAccess);
        return await AppTunnel.OpenAsync(map.PortOnly(), open, endpoint, writeEvent, ct);
    }

    private string? RenamedClient(string? legacyName) => sessions.Values.FirstOrDefault(s => s.Map.WasNamed(legacyName))?.Map.Name;

    private async Task<string> RemoveMappingAsync(string? name, bool? host)
    {
        if (name is null || !sessions.TryGetValue(name, out var item))
            throw new ArgumentException("Mapping not found. Use 'status' to see mapping names.");
        if (host is not null && item.Map.Host != host)
            throw new ArgumentException(item.Map.Host ? "This is a host mapping. Use 'unhost'." : "This is a client mapping. Use 'disconnect'.");
        // Retain the locator for retry until the helper has acknowledged revocation.
        if (item.Map.ApprovalId.HasValue && elevation is not null)
            await elevation.RevokeAsync(item.Map, CancellationToken.None);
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
        return await relays.Get(key.Server).DeleteAsync(key, ct) ? $"Deleted {key}." : throw new InvalidOperationException($"Tunnel {key} was not found.");
    }

    private async Task<string> EndSessionAsync(bool logout)
    {
        if (logout && elevation is not null) await elevation.LogoutAsync();
        try { await DisposeAsync(); }
        finally
        {
            if (logout)
            {
                try { mappings.Save([]); }
                finally { await relays.LogoutAsync(); }
            }
        }
        return logout ? "Signed out. Saved credentials removed." : "Service stopping.";
    }

    public async ValueTask DisposeAsync()
    {
        try { await relays.CloseMappingsAsync(sessions.Values); }
        finally { sessions.Clear(); }
    }
}
