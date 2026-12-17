using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace DevTunnelSvc.Platform;

public sealed partial class TrayManageDialog : Window
{
    private readonly CancellationToken closed;
    private readonly TrayTables tables;
    private readonly TrayChange change;
    private readonly TrayRegistration registration;
    internal ContentDialog? Editor { get; private set; }

    internal TrayManageDialog(TrayChange change, TrayLogin login, bool allowApps)
    {
        this.change = change;
        InitializeComponent();
        TrayWindowHost.Prepare(this, 960, 720, resizable: true);
        registration = new(login, Activity, CancelLogin, ApplyAsync);
        tables = new(Tunnels, Mappings, allowApps, EditAsync, mapping =>
            SendAsync(Request.RemoveMapping(mapping.Host, mapping.Name), "Disconnecting...", reload: mapping.Host));
        AddServer.Click += async (_, _) => await EditAsync(TrayEditor.AddServer(first: !tables.Local.CanList));
        CreateTunnel.Click += async (_, _) => await EditAsync(TrayEditor.Create(tables.Servers));
        NewHost.Click += async (_, _) => await tables.HostAsync(null);
        Reload.Click += async (_, _) => await ApplyAsync(null, "Refreshing...", reload: true, closed);
        Dismiss.Click += (_, _) => Close();
        var lifetime = new CancellationTokenSource();
        closed = lifetime.Token;
        Closed += (_, _) => { lifetime.Cancel(); Editor?.Hide(); lifetime.Dispose(); };
        var key = new KeyboardAccelerator { Key = VirtualKey.Escape };
        key.Invoked += (_, e) => { e.Handled = true; if (Editor is not null) Editor.Hide(); else Close(); };
        ((FrameworkElement)Content).KeyboardAccelerators.Add(key);
    }

    internal TrayStatusTarget Refresh(LocalStatus local)
    {
        SetLocal(local);
        SetTunnels([], null);
        CloudEmpty.Text = local.CanList ? "Loading tunnels..." : "Add a server to get started.";
        Activity.Text = "";
        return new(SetTunnels, closed);
    }

    private void SetLocal(LocalStatus local)
    {
        tables.SetLocal(local);
        SignIn.Text = local.SignedIn ? "Signed in" : "Signed out";
        LocalHeading.Text = $"Local hosts and connections ({local.Mappings.Length})";
        LocalEmpty.Visibility = local.Mappings.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateActions();
    }

    private void SetTunnels(IReadOnlyList<TunnelSummary> rows, string? error)
    {
        CloudHeading.Text = $"Available tunnels ({rows.Count})";
        Warning.Text = error ?? "";
        Warning.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        CloudEmpty.Text = error is null ? "Create a tunnel or start a new host." : "No tunnels available.";
        CloudEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        tables.SetTunnels(rows);
    }

    private void UpdateActions()
    {
        Tunnels.IsEnabled = Mappings.IsEnabled = Reload.IsEnabled = AddServer.IsEnabled = !Progress.IsActive;
        CreateTunnel.IsEnabled = NewHost.IsEnabled = !Progress.IsActive && tables.Servers.Length != 0;
    }

    private async Task EditAsync(TrayEditor form)
    {
        if (Editor is not null || Progress.IsActive) return;
        Editor = form.Dialog;
        Editor.XamlRoot = ((FrameworkElement)Content).XamlRoot;
        ContentDialogResult result;
        try { result = await Editor.ShowAsync(); }
        finally { Editor = null; }
        if (closed.IsCancellationRequested || result != ContentDialogResult.Primary) return;
        await SubmitAsync(form.Result ?? throw new InvalidOperationException("Missing tunnel action."));
    }

    private Task SubmitAsync(Request request) => request.Command switch
    {
        "relay-add" => registration.AddAsync(request, tables.Local, closed),
        "relay-create" => CreateAsync(request),
        "connect" => SendAsync(request, "Connecting...", reload: false),
        _ => SendAsync(request, "Starting host...", reload: true)
    };

    private async Task CreateAsync(Request request)
    {
        string? name = null;
        if (await ApplyAsync(async (send, _) => name = await send(request), "Creating tunnel...", reload: true, closed))
            Activity.Text = $"Created {name}.";
    }

    private Task<bool> SendAsync(Request request, string pending, bool reload) =>
        ApplyAsync((send, _) => send(request), pending, reload, closed);

    private async Task<bool> ApplyAsync(TrayOperation? operation, string pending, bool reload, CancellationToken ct)
    {
        if (Progress.IsActive) return false;
        Progress.IsActive = true;
        Activity.Text = pending;
        UpdateActions();
        try { return await change(operation, local => AfterChange(local, reload), ct); }
        finally
        {
            if (!closed.IsCancellationRequested)
            {
                Progress.IsActive = false;
                Activity.Text = "";
                UpdateActions();
            }
        }
    }

    private TrayStatusTarget? AfterChange(LocalStatus local, bool reload)
    {
        if (reload || !local.CanList) return Refresh(local);
        SetLocal(local);
        tables.RefreshLinks();
        return null;
    }
}
