using System.Globalization;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace DevTunnelSvc.Platform;

public sealed partial class TrayManageDialog : Window
{
    private const string Cloud = "Available tunnels and ports", Local = "Local hosts and connections";
    private readonly CancellationToken closed;
    private readonly TrayConnectPanel picker;
    private readonly TrayTable cloudTable, localTable;
    private readonly TrayMappingChange change;
    private bool busy;

    internal TrayManageDialog(TrayMappingChange change)
    {
        this.change = change;
        InitializeComponent();
        TrayWindowHost.Prepare(this, 960, 680, resizable: true);
        cloudTable = new(Tunnels, ("Tunnel", 3), ("Hosts", 1), ("Clients", 1), ("Expires (UTC)", 2), ("Ports", 2));
        localTable = new(Mappings, ("Role", 1), ("Tunnel", 2), ("Tunnel port", 1), ("Local target", 2), ("Local listener", 2), ("State", 2));
        picker = new(Ports, Listener, ConnectButton, r => ApplyAsync(r, ConnectButton, "Connecting..."));
        Tunnels.SelectionChanged += (_, _) => picker.SelectTunnel((Tunnels.SelectedItem as ListViewItem)?.Tag as TunnelSummary);
        Mappings.SelectionChanged += (_, _) => UpdateActions();
        Disconnect.Click += async (_, _) => await DisconnectAsync();
        Dismiss.Click += (_, _) => Close();
        var lifetime = new CancellationTokenSource();
        closed = lifetime.Token;
        Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
        var key = new KeyboardAccelerator { Key = VirtualKey.Escape };
        key.Invoked += (_, e) => { e.Handled = true; Close(); };
        ((FrameworkElement)Content).KeyboardAccelerators.Add(key);
        Listener.KeyDown += OnListenerKeyDown;
        Mappings.KeyDown += OnMappingKeyDown;
    }

    private bool CanSubmit(KeyRoutedEventArgs e) => !busy && e.Key == VirtualKey.Enter;

    private async void OnListenerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!CanSubmit(e) || picker.Selection is not { } request) return;
        e.Handled = true;
        await ApplyAsync(request, ConnectButton, "Connecting...");
    }

    private async void OnMappingKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!CanSubmit(e) || !ReferenceEquals(e.OriginalSource, Mappings.SelectedItem)) return;
        e.Handled = true;
        await DisconnectAsync();
    }

    internal TrayStatusTarget Refresh(LocalStatus local)
    {
        SetLocal(local, reload: true);
        return new(SetTunnels, closed);
    }

    private void SetLocal(LocalStatus local, bool reload)
    {
        SignIn.Text = local.SignedIn ? "Service running; signed in to a relay." : "Service running; signed out.";
        RefreshCloudStatus(local.CanList, reload);
        picker.SetLocalMappings(local.Mappings);
        LocalHeading.Text = local.Mappings.Length == 0 ? $"{Local} (none)" : Local;
        localTable.Fill(local.Mappings, MappingCells);
        UpdateActions();
    }

    private void RefreshCloudStatus(bool canList, bool reload)
    {
        if (canList && !reload) return;
        SetTunnels([], null);
        CloudHeading.Text = canList ? $"{Cloud} (loading...)" : $"{Cloud} (register a relay with 'server add')";
    }

    internal void SetTunnels(IReadOnlyList<TunnelSummary> rows, string? error)
    {
        picker.SelectTunnel(null);
        CloudHeading.Text = error is not null ? $"{Cloud}: {error}" : rows.Count == 0 ? $"{Cloud} (none)" : Cloud;
        cloudTable.Fill(TunnelSummary.Ordered(rows), t => t.Cells());
    }

    private static string[] MappingCells(LocalMappingStatus m)
    {
        var address = $"localhost:{m.LocalPort}";
        return [m.Host ? "Host" : "Client", m.Tunnel, m.TunnelPort.ToString(CultureInfo.InvariantCulture),
            m.Host ? address : "-", m.Host ? "-" : address, m.State];
    }

    private LocalMappingStatus? Client => (Mappings.SelectedItem as ListViewItem)?.Tag is LocalMappingStatus { Host: false } c ? c : null;

    private void UpdateActions()
    {
        Connection.IsHitTestVisible = !busy;
        Ports.IsTabStop = Listener.IsTabStop = !busy;
        ConnectButton.IsEnabled = !busy && picker.Selection is not null;
        Disconnect.IsEnabled = !busy && Client is not null;
    }

    private Task DisconnectAsync() => Client is { } m
        ? ApplyAsync(Request.RemoveMapping(host: false, Mapping.NameOf(m.Host, m.Tunnel, m.TunnelPort)), Disconnect, "Disconnecting...") : Task.CompletedTask;

    private async Task ApplyAsync(Request request, Button button, string pending)
    {
        if (busy) return;
        var text = button.Content;
        busy = true;
        UpdateActions();
        button.Content = pending;
        try { await change(request, local => SetLocal(local, reload: false), closed); }
        finally
        {
            busy = false;
            if (!closed.IsCancellationRequested) { button.Content = text; UpdateActions(); }
        }
    }
}
