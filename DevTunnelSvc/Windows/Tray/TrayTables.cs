using System.Globalization;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DevTunnelSvc.Platform;

internal sealed class TrayTables(ListView tunnels, ListView mappings, bool allowApps, Func<TrayEditor, Task> edit, Func<LocalMappingStatus, Task> disconnect)
{
    private readonly TrayTable cloudTable = new(tunnels, ("Tunnel", 4), ("Hosted by", 2), ("Clients", 1), ("Expires (UTC)", 3), ("Published ports", 4));
    private readonly TrayTable localTable = new(mappings, ("Role", 2), ("Tunnel", 4), ("Tunnel port", 2), ("Local endpoint", 4), ("State", 3), ("", 0));
    private IReadOnlyList<TunnelSummary> catalog = [];
    private Dictionary<(string Tunnel, int Port), int> listeners = [];
    private HashSet<(string Tunnel, int Port)> hosted = [];
    internal LocalStatus Local { get; private set; } = new(SignedIn: false, []);
    internal string[] Servers { get; private set; } = [];

    internal void SetLocal(LocalStatus local)
    {
        Local = local;
        Servers = [.. local.Servers.Where(s => s.SignedIn).Select(s => s.Name)];
        listeners = local.Mappings.Where(m => !m.Host).ToDictionary(m => (m.Tunnel, m.TunnelPort), m => m.LocalPort);
        hosted = [.. local.Mappings.Where(m => m is { Host: true, State: "Connected" }).Select(m => (m.Tunnel, m.TunnelPort))];
        localTable.Fill(local.Mappings, MappingCells, DisconnectButton);
    }

    internal void SetTunnels(IReadOnlyList<TunnelSummary> rows)
    {
        catalog = rows;
        RefreshLinks();
    }

    internal void RefreshLinks() => cloudTable.Fill(TunnelSummary.Ordered(catalog), TunnelCells, PortLinks);

    private string[] TunnelCells(TunnelSummary tunnel)
    {
        var cells = tunnel.Cells();
        cells[1] = tunnel.HostConnections switch
        {
            null => "Unknown",
            0 => "Offline",
            _ => tunnel.TunnelPorts.Any(port => hosted.Contains((tunnel.Tunnel, port))) ? "This PC" : "Remote"
        };
        return cells;
    }

    internal Task HostAsync(TunnelKey? existing) => edit(new TrayHostForm(Servers, allowApps, existing).Editor);

    private FrameworkElement PortLinks(TunnelSummary tunnel)
    {
        var ports = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 68, ItemHeight = 36 };
        foreach (var port in tunnel.TunnelPorts.Order())
            ports.Children.Add(PortLink(tunnel, port));
        var add = TrayTable.IconButton("\uE710", $"Host a port on {tunnel.Tunnel}");
        add.IsEnabled = Servers.Length != 0;
        add.Click += async (_, _) => await HostAsync(TunnelKey.Parse(tunnel.Tunnel));
        ports.Children.Add(add);
        return ports;
    }

    private Button PortLink(TunnelSummary tunnel, int port)
    {
        var mapped = listeners.TryGetValue((tunnel.Tunnel, port), out var listener);
        var link = new Button
        {
            Content = port.ToString(CultureInfo.InvariantCulture),
            Tag = port,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(10, 3, 10, 3),
            IsEnabled = !mapped && tunnel.HostConnections > 0
        };
        var label = mapped ? $"Already listening on localhost:{listener}" : $"Connect to {tunnel.Tunnel}:{port}";
        AutomationProperties.SetName(link, label);
        ToolTipService.SetToolTip(link, label);
        link.Click += async (_, _) => await edit(TrayEditor.Connect(tunnel.Tunnel, port));
        return link;
    }

    private static string Role(LocalMappingStatus m) => m.Kind switch
    {
        "host-app" or "host-elevated-app" => "Host (app)",
        "host-ssh" or "host-elevated-ssh" => "Host (SSH)",
        _ => m.Host ? "Host" : "Client"
    };

    private static string[] MappingCells(LocalMappingStatus m)
    {
        var endpoint = $"localhost:{m.LocalPort} ({(m.Host ? "target" : "listener")})";
        return [Role(m), m.Tunnel, m.TunnelPort.ToString(CultureInfo.InvariantCulture), endpoint, m.State];
    }

    private Button DisconnectButton(LocalMappingStatus mapping)
    {
        var button = TrayTable.IconButton("\uE711", $"Disconnect {Role(mapping)} {mapping.Tunnel}:{mapping.TunnelPort}");
        button.Click += async (_, _) => await disconnect(mapping);
        return button;
    }
}
