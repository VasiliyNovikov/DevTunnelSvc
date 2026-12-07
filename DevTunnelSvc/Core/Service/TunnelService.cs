using System.Globalization;
using System.Text.Json;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Service;

internal sealed class TunnelService : IAsyncDisposable
{
    private readonly ITunnelBackend backend;
    private readonly SessionCredential credential;
    private readonly MappingFile mappings;
    private readonly Action<string> writeEvent;
    private readonly Dictionary<string, MappingSession> sessions = new(StringComparer.Ordinal);
    private IEnumerable<Mapping> SavedMappings => sessions.Values.Where(s => s.Saved).Select(s => s.Map);

    internal TunnelService(ITunnelBackend backend, SessionCredential credential, MappingFile mappings, Action<string> writeEvent)
    {
        this.backend = backend;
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
                new LocalStatus(credential.IsSignedIn, [.. sessions.Values.Select(LocalMappingStatus.From)]), StatusJson.Default.LocalStatus)),
            "service-pid" => () => Task.FromResult(Environment.ProcessId.ToString(CultureInfo.InvariantCulture)),
            "logout" => () => EndSessionAsync(logout: true),
            "create" => () => Authenticated().CreateAsync(tunnelId: null, region: null, ct),
            // Distinct commands keep older services from silently ignoring a requested ID or region.
            "create-in-region" => () => Authenticated().CreateAsync(tunnelId: null, request.Region ?? throw new ArgumentException("Missing region."), ct),
            "create-with-id" => () => Authenticated().CreateAsync(TunnelKey.RequireId(request.Tunnel), request.Region, ct),
            "list" => () => ListAsync(ct),
            "regions" => () => RegionsAsync(ct),
            "delete" => () => DeleteAsync(TunnelKey.Parse(request.Tunnel), ct),
            "host" or "host-with-protocol" or "connect" => () => OpenAsync(request, ct),
            "unhost" => () => RemoveMappingAsync(request.Tunnel, host: true),
            "disconnect-tunnel-port" => () => RemoveMappingAsync(request.Tunnel, host: false),
            // Older CLIs name a client mapping by its listen port. Never let that match another mapping's tunnel port.
            "disconnect" => () => RemoveMappingAsync(RenamedClient(request.Tunnel), host: false),
            // A v3 CLI's "stop" wire request removes a named mapping; never reinterpret it as shutdown.
            "stop" => () => RemoveMappingAsync(RenamedClient(request.Tunnel), host: null),
            "shutdown" => () => EndSessionAsync(logout: false),
            "shutdown-for-update" => () => request.ServicePid == Environment.ProcessId ? EndSessionAsync(logout: false)
                : throw new InvalidOperationException("The selected service instance has changed. Check for updates again."),
            _ => throw new ArgumentException("Unknown service command."),
        };
    }

    private ITunnelBackend Authenticated()
    {
        if (!credential.IsSignedIn) throw new InvalidOperationException("Not signed in or saved sign-in expired. Run 'login' first.");
        return backend;
    }

    private async Task<string> LoginAsync(GitHubCredential? signIn, CancellationToken ct)
    {
        if (sessions.Count != 0)
            throw new InvalidOperationException("Use 'unhost' or 'disconnect' to remove active mappings before changing accounts.");
        if (signIn is null) throw new ArgumentException("Missing sign-in credential.");
        // A failed logout must not carry a previous account's saved routes into a new grant.
        mappings.Save([]);
        await credential.ReplaceAsync(signIn, ct);
        return "Signed in. Credential saved.";
    }

    private async Task<string> EnrollAsync(Request request, CancellationToken ct)
    {
        if (!mappings.ImportPending || request.Import is null) throw new InvalidOperationException("Mapping enrollment is not pending.");
        var routes = MappingFile.Imported(request.Import);
        var message = await LoginAsync(request.SignIn, ct);
        mappings.Save(routes);
        Restore(routes);
        mappings.FinishImport();
        return $"{message} Imported {routes.Length} saved mappings.";
    }

    private string Status() => string.Join(Environment.NewLine,
        sessions.Values.Select(s => $"{s.Map.Name}  {s.State}  {s.Map.Route}")
            .Prepend(credential.IsSignedIn ? "Service running; signed in." : "Service running; signed out."));

    internal Task<IReadOnlyList<TunnelSummary>> ListTunnelsAsync(CancellationToken ct) => Authenticated().ListAsync(ct);

    private async Task<string> ListAsync(CancellationToken ct) => TunnelSummary.FormatTable(await ListTunnelsAsync(ct));

    private async Task<string> RegionsAsync(CancellationToken ct) => TunnelRegion.FormatTable(await Authenticated().ListRegionsAsync(ct));

    private async Task<string> OpenAsync(Request request, CancellationToken ct)
    {
        if (request is { Command: "host-with-protocol", PortProtocol: null }) throw new ArgumentException("Missing port protocol.");
        var map = Mapping.Create(request.Command != "connect", request.Tunnel, request.TunnelPort, request.LocalPort, request.PortProtocol);
        if (sessions.ContainsKey(map.Name))
            throw new InvalidOperationException($"Mapping {map.Name} already exists.");
        // With relay protocol v2, a tunnel's ports share one SSH session, which forwards to each local port only once.
        if (map.Host && sessions.Values.Any(s => s.Map.Host && s.Map.Tunnel == map.Tunnel && s.Map.LocalPort == map.LocalPort))
            throw new InvalidOperationException($"Tunnel {map.Tunnel} already forwards a port to localhost:{map.LocalPort}.");
        var relay = await Authenticated().OpenAsync(map, ct);
        try { mappings.Save(SavedMappings.Append(map)); }
        catch { await relay.DisposeAsync(); throw; }
        sessions.Add(map.Name, Track(map, relay));
        return $"{map.Name}  {map.Route}";
    }

    private MappingSession Track(Mapping map, ILiveTunnel? connected = null) =>
        new(map, ct => Authenticated().OpenAsync(map, ct), Task.Delay, writeEvent, connected);

    private string? RenamedClient(string? legacyName) => sessions.Values.FirstOrDefault(s => s.Map.WasNamed(legacyName))?.Map.Name;

    private async Task<string> RemoveMappingAsync(string? name, bool? host)
    {
        if (name is null || !sessions.TryGetValue(name, out var item))
            throw new ArgumentException("Mapping not found. Use 'status' to see mapping names.");
        if (host is not null && item.Map.Host != host)
            throw new ArgumentException(item.Map.Host ? "This is a host mapping. Use 'unhost'." : "This is a client mapping. Use 'disconnect'.");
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
        return await Authenticated().DeleteAsync(key, ct) ? $"Deleted {key}." : throw new InvalidOperationException($"Tunnel {key} was not found.");
    }

    private async Task<string> EndSessionAsync(bool logout)
    {
        try { await DisposeAsync(); }
        finally
        {
            if (logout)
            {
                try { mappings.FinishImport(); mappings.Save([]); }
                finally { await credential.ReplaceAsync(null, CancellationToken.None); }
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
