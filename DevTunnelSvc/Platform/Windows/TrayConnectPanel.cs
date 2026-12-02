using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Platform;

internal sealed class TrayConnectPanel : FlowLayoutPanel
{
    private readonly ComboBox tunnelPorts = new() { AccessibleName = "Tunnel port", DropDownStyle = ComboBoxStyle.DropDownList, Width = 90 };
    private readonly TextBox listenPort = new() { AccessibleName = "Local listen port", PlaceholderText = "1-65535", Width = 90 };
    internal Button ConnectButton { get; } = new() { Text = "&Connect", AutoSize = true, FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = true };
    private IReadOnlyList<LocalMappingStatus> localMappings = [];
    private TunnelSummary? selected;

    internal TrayConnectPanel(Func<Request, Task> submit)
    {
        AutoSize = true;
        Dock = DockStyle.Fill;
        Controls.AddRange([Caption("&Tunnel port:"), tunnelPorts, Caption("&Local listen port (1-65535):"), listenPort, ConnectButton]);
        listenPort.SizeChanged += (_, _) => MatchFieldHeight();
        MatchFieldHeight();
        tunnelPorts.SelectedIndexChanged += (_, _) => SetDefaultListener();
        listenPort.TextChanged += (_, _) => ConnectButton.Enabled = Selection is not null;
        ConnectButton.Click += async (_, _) =>
        {
            if (Selection is { } request) await submit(request);
        };
        SelectTunnel(null);
    }

    // Keep the button's border level with the native input without constraining its caption width.
    private void MatchFieldHeight() => ConnectButton.MaximumSize = new Size(0, listenPort.Height);

    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, TextAlign = ContentAlignment.MiddleLeft };

    internal void SelectTunnel(TunnelSummary? tunnel)
    {
        selected = tunnel;
        PopulatePorts(null);
    }

    internal void SetLocalMappings(IReadOnlyList<LocalMappingStatus> mappings)
    {
        localMappings = mappings;
        if (selected is not null) PopulatePorts((int?)tunnelPorts.SelectedItem);
    }

    private IEnumerable<int> AvailablePorts(TunnelSummary tunnel) => tunnel.TunnelPorts.Except(localMappings
        .Where(m => !m.Host && m.Tunnel == tunnel.Tunnel).Select(m => m.TunnelPort)).Order();

    private void PopulatePorts(int? previousPort)
    {
        var previousListener = listenPort.Text;
        tunnelPorts.Items.Clear();
        if (selected is not null)
            foreach (var port in AvailablePorts(selected)) tunnelPorts.Items.Add(port);
        tunnelPorts.Enabled = tunnelPorts.Items.Count != 0;
        RestorePortSelection(previousPort, previousListener);
    }

    private void RestorePortSelection(int? previousPort, string previousListener)
    {
        if (previousPort is int port && tunnelPorts.Items.Contains(port))
        {
            tunnelPorts.SelectedItem = port;
            listenPort.Text = previousListener;
            return;
        }

        tunnelPorts.SelectedIndex = tunnelPorts.Items.Count == 1 ? 0 : -1;
        SetDefaultListener();
    }

    private void SetDefaultListener()
    {
        var port = (int?)tunnelPorts.SelectedItem;
        listenPort.Enabled = port.HasValue;
        listenPort.Text = port?.ToString(CultureInfo.InvariantCulture) ?? "";
        ConnectButton.Enabled = Selection is not null;
    }

    private bool TryGetListenPort(out ushort port) =>
        ushort.TryParse(listenPort.Text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port != 0;

    private Request? Selection => selected is not null && tunnelPorts.SelectedItem is int port && TryGetListenPort(out var local)
        ? new("connect", selected.Tunnel, port, local) : null;
}
