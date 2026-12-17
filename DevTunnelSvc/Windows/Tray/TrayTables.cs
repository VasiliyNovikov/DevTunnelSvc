using System.Globalization;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DevTunnelSvc.Platform;

internal sealed class TrayTables(ListView tunnels, ListView mappings, bool allowApps, Func<TrayEditor, Task> edit, Func<LocalMappingStatus, Task> disconnect)
{
    private readonly TrayTable cloudTable = new(tunnels, ("Tunnel", 4), ("Hosts", 1), ("Clients", 1), ("Expires (UTC)", 3), ("Published ports", 4));
    private readonly TrayTable localTable = new(mappings, ("Role", 2), ("Tunnel", 4), ("Tunnel port", 2), ("Local endpoint", 4), ("State", 3), ("", 0));
    private IReadOnlyList<TunnelSummary> catalog = [];
    internal LocalStatus Local { get; private set; } = new(SignedIn: false, []);
    internal string[] Servers { get; private set; } = [];

    internal void SetLocal(LocalStatus local)
    {
        Local = local;
        Servers = [.. local.Servers.Where(s => s.SignedIn).Select(s => s.Name)];
        localTable.Fill(local.Mappings, MappingCells, DisconnectButton);
    }

    internal void SetTunnels(IReadOnlyList<TunnelSummary> rows)
    {
        catalog = rows;
        RefreshLinks();
    }

    internal void RefreshLinks() => cloudTable.Fill(TunnelSummary.Ordered(catalog), t => t.Cells(), PortLinks);

    internal Task HostAsync(TunnelKey? existing) => edit(new TrayHostForm(Servers, allowApps, existing).Editor);

    private FrameworkElement PortLinks(TunnelSummary tunnel)
    {
        if (tunnel.TunnelPorts.Count == 0) return HostLink(tunnel.Tunnel);
        var ports = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 72, ItemHeight = 36 };
        foreach (var port in tunnel.TunnelPorts.Order())
            ports.Children.Add(PortLink(tunnel, port));
        return ports;
    }

    private HyperlinkButton HostLink(string tunnel)
    {
        var link = new HyperlinkButton { Content = "Host a port", IsEnabled = Servers.Length != 0 };
        AutomationProperties.SetName(link, $"Host a port on {tunnel}");
        link.Click += async (_, _) => await HostAsync(TunnelKey.Parse(tunnel));
        return link;
    }

    private Button PortLink(TunnelSummary tunnel, int port)
    {
        var mapped = Local.Mappings.FirstOrDefault(m => !m.Host && m.Tunnel == tunnel.Tunnel && m.TunnelPort == port);
        var link = new Button
        {
            Content = port.ToString(CultureInfo.InvariantCulture),
            Tag = port,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(10, 3, 10, 3),
            IsEnabled = mapped is null && tunnel.HostConnections > 0
        };
        var label = mapped is null ? $"Connect to {tunnel.Tunnel}:{port}" : $"Already listening on localhost:{mapped.LocalPort}";
        Describe(link, label);
        link.Click += async (_, _) => await edit(TrayEditor.Connect(tunnel.Tunnel, port));
        return link;
    }

    private static string[] MappingCells(LocalMappingStatus m)
    {
        var role = m.Kind switch
        {
            "host-app" or "host-elevated-app" => "Host (app)",
            "host-ssh" or "host-elevated-ssh" => "Host (SSH)",
            _ => m.Host ? "Host" : "Client"
        };
        var endpoint = $"localhost:{m.LocalPort} ({(m.Host ? "target" : "listener")})";
        return [role, m.Tunnel, m.TunnelPort.ToString(CultureInfo.InvariantCulture), endpoint, m.State];
    }

    private Button DisconnectButton(LocalMappingStatus mapping)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 14 },
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
        };
        Describe(button, $"Disconnect {(mapping.Host ? "host" : "client")} {mapping.Tunnel}:{mapping.TunnelPort}");
        button.Click += async (_, _) => await disconnect(mapping);
        return button;
    }

    private static void Describe(Button button, string label)
    {
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
    }
}
