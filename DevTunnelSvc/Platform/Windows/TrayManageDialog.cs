using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Platform;

internal sealed class TrayManageDialog : ThemedTrayForm
{
    private const string Cloud = "Available tunnels and ports", Local = "Local hosts and connections";
    private readonly CancellationTokenSource closed = new();
    private readonly Label signIn = Heading(), cloudHeading = Heading(), localHeading = Heading();
    private readonly ListView tunnels = Details(Cloud, ("Tunnel", 250), ("Hosts", 65), ("Clients", 65), ("Expires (UTC)", 155), ("Ports", 180));
    private readonly ListView mappings = Details(Local, ("Role", 65), ("Tunnel", 215), ("Tunnel port", 95), ("Local target", 120), ("Local listener", 120), ("State", 150));
    private readonly TrayConnectPanel connection;
    private readonly Button disconnect = new() { Text = "&Disconnect", AutoSize = true, Enabled = false, UseVisualStyleBackColor = true };
    private readonly TrayMappingChange changeMapping;
    private bool changingMapping;

    private TrayManageDialog(Icon icon, TrayMappingChange changeMapping) : base(icon, "DevTunnelSvc Manage")
    {
        this.changeMapping = changeMapping;
        ClientSize = new Size(840, 520);
        MinimumSize = new Size(600, 360);
        MaximizeBox = true;
        connection = new(ConnectAsync);
        tunnels.SelectedIndexChanged += (_, _) => connection.SelectTunnel(SelectedRow(tunnels) as TunnelSummary);
        mappings.SelectedIndexChanged += (_, _) => UpdateActions();
        mappings.Enter += (_, _) => AcceptButton = disconnect;
        mappings.Leave += (_, _) => AcceptButton = connection.ConnectButton;
        disconnect.Click += async (_, _) => await DisconnectAsync();
        BuildLayout();
    }

    private void BuildLayout()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 7 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        foreach (var style in new[] { SizeType.AutoSize, SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize, SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize })
            layout.RowStyles.Add(new RowStyle(style, 50));
        layout.Controls.Add(signIn, 0, 0);
        layout.Controls.Add(cloudHeading, 0, 1);
        layout.Controls.Add(tunnels, 0, 2);
        layout.Controls.Add(connection, 0, 3);
        layout.Controls.Add(localHeading, 0, 4);
        layout.Controls.Add(mappings, 0, 5);
        var close = new Button { Text = "Close", AutoSize = true, Anchor = AnchorStyles.Right, UseVisualStyleBackColor = true };
        close.Click += (_, _) => Close();
        var footer = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Right, WrapContents = false };
        footer.Controls.AddRange([disconnect, close]);
        layout.Controls.Add(footer, 0, 6);
        Controls.Add(layout);
        AcceptButton = connection.ConnectButton;
        CancelButton = close;
    }

    internal static TrayStatusTarget Open(Form owner, Icon icon, LocalStatus local, TrayMappingChange changeMapping)
    {
        var dialog = GetOrCreate(owner, icon, local, changeMapping);
        dialog.Present();
        return new(dialog.SetTunnels, dialog.closed.Token);
    }

    internal static TrayManageDialog GetOrCreate(Form owner, Icon icon, LocalStatus local, TrayMappingChange changeMapping)
    {
        var dialog = owner.OwnedForms.OfType<TrayManageDialog>().SingleOrDefault() ?? new TrayManageDialog(icon, changeMapping) { Owner = owner };
        dialog.SetLocal(local, reloadTunnels: true);
        return dialog;
    }

    private void SetLocal(LocalStatus local, bool reloadTunnels)
    {
        signIn.Text = local.SignedIn ? "Service running; signed in." : "Service running; signed out.";
        RefreshCloudStatus(local.SignedIn, reloadTunnels);
        connection.SetLocalMappings(local.Mappings);
        localHeading.Text = local.Mappings.Length == 0 ? $"{Local} (none)" : Local;
        Fill(mappings, local.Mappings.Select(m => new ListViewItem(MappingCells(m)) { Tag = m }));
        UpdateActions();
    }

    private void RefreshCloudStatus(bool signedIn, bool reloadTunnels)
    {
        if (signedIn && !reloadTunnels) return;
        SetTunnels([], null);
        cloudHeading.Text = signedIn ? $"{Cloud} (loading...)" : $"{Cloud} (sign in to view)";
    }

    private static object? SelectedRow(ListView list) => list.SelectedItems.Count == 1 ? list.SelectedItems[0].Tag : null;

    private LocalMappingStatus? SelectedClient => SelectedRow(mappings) is LocalMappingStatus { Host: false } client ? client : null;

    private void UpdateActions()
    {
        connection.Enabled = !changingMapping;
        disconnect.Enabled = !changingMapping && SelectedClient is not null;
    }

    private Task ConnectAsync(Request request) => ApplyAsync(request, connection.ConnectButton, "Connecting...");

    private Task DisconnectAsync() => SelectedClient is { } client
        ? ApplyAsync(Request.RemoveMapping(host: false, $"{client.Tunnel}:{client.TunnelPort}"), disconnect, "Disconnecting...")
        : Task.CompletedTask;

    private async Task ApplyAsync(Request request, Button button, string pendingText)
    {
        if (changingMapping) return;
        var caption = button.Text;
        changingMapping = true;
        UpdateActions();
        button.Text = pendingText;
        try { await changeMapping(request, local => SetLocal(local, reloadTunnels: false), closed.Token); }
        finally
        {
            changingMapping = false;
            if (!IsDisposed) { button.Text = caption; UpdateActions(); }
        }
    }

    internal void SetTunnels(IReadOnlyList<TunnelSummary> rows, string? error)
    {
        connection.SelectTunnel(null);
        cloudHeading.Text = error is not null ? $"{Cloud}: {error}" : rows.Count == 0 ? $"{Cloud} (none)" : Cloud;
        Fill(tunnels, TunnelSummary.Ordered(rows).Select(t => new ListViewItem(t.Cells()) { Tag = t }));
    }

    private static string[] MappingCells(LocalMappingStatus mapping)
    {
        var local = $"localhost:{mapping.LocalPort}";
        return [mapping.Host ? "Host" : "Client", mapping.Tunnel, mapping.TunnelPort.ToString(CultureInfo.InvariantCulture),
            mapping.Host ? local : "-", mapping.Host ? "-" : local, mapping.State];
    }

    private static Label Heading() => new() { Dock = DockStyle.Fill, AutoEllipsis = true, UseMnemonic = false, Margin = new Padding(3, 5, 3, 3) };

    private static ListView Details(string name, params (string Title, int Width)[] columns)
    {
        var list = new ListView { View = View.Details, Dock = DockStyle.Fill, FullRowSelect = true, MultiSelect = false, HideSelection = false, AccessibleName = name };
        foreach (var (title, width) in columns) list.Columns.Add(title, width);
        return list;
    }

    private static void Fill(ListView list, IEnumerable<ListViewItem> rows)
    {
        list.BeginUpdate();
        try { list.Items.Clear(); list.Items.AddRange(rows.ToArray()); }
        finally { list.EndUpdate(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !closed.IsCancellationRequested) { closed.Cancel(); closed.Dispose(); }
        base.Dispose(disposing);
    }
}
