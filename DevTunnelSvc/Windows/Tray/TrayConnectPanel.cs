using System.Globalization;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Microsoft.UI.Xaml.Controls;

namespace DevTunnelSvc.Platform;

internal sealed class TrayConnectPanel
{
    private readonly ComboBox ports;
    private readonly TextBox listener;
    private readonly Button connect;
    private IReadOnlyList<LocalMappingStatus> mappings = [];
    private TunnelSummary? selected;

    internal TrayConnectPanel(ComboBox ports, TextBox listener, Button connect, Func<Request, Task> submit)
    {
        (this.ports, this.listener, this.connect) = (ports, listener, connect);
        ports.SelectionChanged += (_, _) => SetDefaultListener();
        listener.TextChanging += (_, _) => connect.IsEnabled = Selection is not null;
        connect.Click += async (_, _) => { if (Selection is { } request) await submit(request); };
        SelectTunnel(null);
    }

    internal void SelectTunnel(TunnelSummary? tunnel)
    {
        selected = tunnel;
        Populate(null);
    }

    internal void SetLocalMappings(IReadOnlyList<LocalMappingStatus> local)
    {
        mappings = local;
        if (selected is not null) Populate((int?)ports.SelectedItem);
    }

    private int[] Available() => selected is not { } tunnel ? [] : tunnel.TunnelPorts.Except(mappings
        .Where(m => !m.Host && m.Tunnel == tunnel.Tunnel).Select(m => m.TunnelPort)).Order().ToArray();

    private void Populate(int? previous)
    {
        var priorText = listener.Text;
        var available = Available();
        var index = Array.IndexOf(available, previous.GetValueOrDefault(-1));
        ports.ItemsSource = available;
        ports.IsEnabled = available.Length > 0;
        ports.SelectedIndex = index >= 0 ? index : available.Length == 1 ? 0 : -1;
        SetDefaultListener();
        if (index >= 0) listener.Text = priorText;
    }

    private void SetDefaultListener()
    {
        var port = (int?)ports.SelectedItem;
        listener.IsEnabled = port.HasValue;
        listener.Text = port?.ToString(CultureInfo.InvariantCulture) ?? "";
        connect.IsEnabled = Selection is not null;
    }

    private bool TryGetListenPort(out ushort port) =>
        ushort.TryParse(listener.Text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port != 0;

    internal Request? Selection => selected is not null && ports.SelectedItem is int tunnelPort && TryGetListenPort(out var clientListenPort)
        ? new("connect", selected.Tunnel, tunnelPort, LocalPort: clientListenPort) : null;
}
