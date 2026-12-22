using System.Globalization;
using Avalonia.Controls;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.Platform;

internal sealed record MappingRow(LocalMappingStatus Mapping)
{
    public string Source => $"{Mapping.Tunnel}:{Mapping.TunnelPort}";
    public string State => Mapping.State;
    public string Endpoint => $"{Mapping.LocalEndpoint} ({(Mapping.Host ? "target" : "listener")})";
    public string Action => $"Disconnect {Role} {Source}";
    public string Role => Mapping.Kind switch
    {
        "host-app" or "host-elevated-app" => "Host (app)",
        "host-ssh" or "host-elevated-ssh" => "Host (SSH)",
        _ => Mapping.Host ? "Host" : "Client"
    };
}

internal sealed class TrayTables(Workspace workspace, Window window, Func<Request, Task> submit)
{
    private IReadOnlyList<TunnelSummary> catalog = [];
    private Dictionary<string, string> accounts = [];
    private Dictionary<(string Tunnel, int Port), int> listeners = [];
    private HashSet<(string Tunnel, int Port)> hosted = [];
    private string? warning;
    internal LocalStatus Local { get; private set; } = new(SignedIn: false, []);
    internal string[] Servers { get; private set; } = [];

    internal void SetLocal(LocalStatus local)
    {
        Local = local;
        Servers = [.. local.Servers.Where(s => s.SignedIn).Select(s => s.Name)];
        listeners = local.Mappings.Where(m => !m.Host).ToDictionary(m => (m.Tunnel, m.TunnelPort), m => m.LocalPort);
        hosted = [.. local.Mappings.Where(m => m is { Host: true, State: "Connected" }).Select(m => (m.Tunnel, m.TunnelPort))];
        window.GetControl<ItemsControl>("Mappings").ItemsSource = local.Mappings.Select(m => new MappingRow(m)).ToArray();
        window.GetControl<TextBlock>("LocalHeading").Text = $"Local hosts and connections ({local.Mappings.Length})";
        window.GetControl<TextBlock>("LocalEmpty").IsVisible = local.Mappings.Length == 0;
        window.GetControl<Button>("Logout").IsVisible = local.SignedIn || local.Mappings.Length != 0;
        ShowAccounts();
    }

    private void ShowAccounts()
    {
        TrayServers.Show(window.GetControl<StackPanel>("Registered"), Local, accounts, submit);
        window.GetControl<TextBlock>("SignIn").Text = TrayServers.Summary(Local, accounts);
    }

    internal void Loading(LocalStatus local)
    {
        catalog = [];
        accounts = [];
        warning = null;
        SetLocal(local);
        workspace.ShowRows([], Local.CanList ? "Loading tunnels..." : "Choose Servers to add a relay and get started.");
    }

    internal void SetTunnels(TunnelListing listing)
    {
        catalog = listing.Tunnels;
        accounts = listing.Accounts;
        warning = listing.Error;
        ShowAccounts();
        RefreshLinks();
    }

    internal void RefreshLinks()
    {
        var empty = warning is null ? "Create a tunnel to host your first port." : "No tunnels available.";
        if (!Local.SignedIn && Local.HasRelays) empty = "Choose Servers to sign in.";
        workspace.ShowRows([.. TunnelSummary.Ordered(catalog).Select(Row)], empty, warning);
    }

    private TunnelRow Row(TunnelSummary tunnel)
    {
        var clients = tunnel.ClientConnections is ulong count ? count.ToString(CultureInfo.CurrentCulture) : "-";
        var expires = tunnel.Expiration?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var traffic = tunnel.Bytes is long bytes ? FormatTraffic(bytes) : "-";
        return new(tunnel.Tunnel, Owner(tunnel), Details(clients, traffic, expires), Online: tunnel.HostConnections > 0,
            CanHost: Servers.Length > 0, CanDelete: false, Ports(tunnel), clients, expires, traffic);
    }

    private static string Details(string clients, string traffic, string? expires)
    {
        var info = $"TCP connections: {clients}   /   {traffic}";
        return expires is null ? info : $"{info}   /   Expires {expires} UTC";
    }

    private PortChoice[] Ports(TunnelSummary tunnel)
    {
        // Offline counters describe history, not ports the service can connect to.
        var ports = tunnel.HostConnections == 0 && tunnel.PortTraffic is { } history ? history.Keys : tunnel.TunnelPorts;
        return [.. ports.Order().Select(port => Choice(tunnel, port))];
    }

    private static string FormatTraffic(long count)
    {
        decimal amount = count;
        var unit = count == 1 ? "byte" : "bytes";
        foreach (var next in new[] { "KB", "MB", "GB" })
        {
            if (amount < 1000) break;
            amount /= 1000;
            unit = next;
        }
        return $"{amount:#,0.##} {unit}";
    }

    private string Owner(TunnelSummary tunnel) => tunnel.HostConnections switch
    {
        null => "Unknown",
        0 => "Offline",
        _ => tunnel.TunnelPorts.Any(port => hosted.Contains((tunnel.Tunnel, port))) ? "This PC" : "Remote"
    };

    private PortChoice Choice(TunnelSummary tunnel, int port)
    {
        var traffic = PortTraffic(tunnel, port);
        if (tunnel.HostConnections is not > 0)
            return new(tunnel.Tunnel, port, $"Last known port {port} (offline)", Enabled: false, ShowViewer: false, Traffic: traffic);
        var mapped = listeners.TryGetValue((tunnel.Tunnel, port), out var listener);
        var label = mapped ? $"Already listening on localhost:{listener}" : $"Connect to {tunnel.Tunnel}:{port}";
        return new(tunnel.Tunnel, port, label, Enabled: !mapped, ShowViewer: true, Traffic: traffic);
    }

    private static string? PortTraffic(TunnelSummary tunnel, int port) =>
        tunnel.PortTraffic?.TryGetValue(port, out var bytes) == true ? FormatTraffic(bytes) : null;
}
