using Avalonia.Controls;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.Platform;

internal sealed class TrayManageDialog
{
    internal Window Window { get; } = Ui.Load<Window>("Tray/TrayManageDialog");
    internal Workspace Catalog { get; } = new(desktop: true);
    internal ItemsControl Mappings => Window.GetControl<ItemsControl>("Mappings");
    private SelectableTextBlock Activity => Window.GetControl<SelectableTextBlock>("Activity");
    private readonly CancellationToken closed;
    private readonly TrayTables tables;
    private readonly TrayChange change;
    private readonly TrayRegistration registration;
    private readonly TrayTabs tabs;
    internal Window? Editor { get; private set; }
    private bool busy;

    internal TrayManageDialog(TrayChange change, TrayLogin login, ViewerFactory createViewer, bool allowApps, TrayLayoutFile layout, Action<Task> track)
    {
        this.change = change;
        Window.GetControl<ContentControl>("Catalog").Content = Catalog.Root;
        TrayWindowHost.Prepare(Window, 1080, 800, resizable: true);
        Window.ShowInTaskbar = Window.CanMinimize = true;
        tabs = new(Window, track);
        new TrayPlacement(layout, Window).Attach();
        registration = new(login, Activity, Window.GetControl<Button>("CancelLogin"), ApplyAsync);
        tables = new(Catalog, Window, SubmitAsync);
        var lifetime = new CancellationTokenSource();
        closed = lifetime.Token;
        Window.Closing += HideWithViewers;
        Window.Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
        BindActions(createViewer, allowApps);
    }

    private void HideWithViewers(object? sender, WindowClosingEventArgs e)
    {
        if (!tabs.HasViewers || e.CloseReason != WindowCloseReason.WindowClosing) return;
        e.Cancel = true;
        Window.Hide();
    }

    internal void CloseForExit()
    {
        Window.Closing -= HideWithViewers;
        Window.Close();
    }

    private void BindActions(ViewerFactory createViewer, bool allowApps)
    {
        Window.GetControl<Button>("AddServer").Click += async (_, _) => await EditAsync(TrayServers.Add(first: !tables.Local.CanList));
        Window.GetControl<Button>("Logout").Click += async (_, _) => await EditAsync(TrayServers.SignOut());
        Catalog.CreateTunnel.Click += async (_, _) => await EditAsync(TrayEditor.Create(tables.Servers));
        Catalog.Reload.Click += async (_, _) => await ApplyAsync(null, "Refreshing...", reload: true, closed);
        Catalog.Connect += async port => await EditAsync(TrayEditor.Connect(port.Tunnel, port.Number));
        Catalog.View += port => OpenViewer(createViewer, port);
        Catalog.Host += async name => await EditAsync(new TrayHostForm(tables.Servers, allowApps, TunnelKey.Parse(name)).Editor);
        Mappings.AddHandler(Button.ClickEvent, async (_, e) =>
        {
            if (e.Source is Button { DataContext: MappingRow { Mapping: var mapping } })
                await SendAsync(Request.RemoveMapping(mapping.Host, mapping.Name), "Disconnecting...", reload: mapping.Host);
        });
        Window.GetControl<Button>("Dismiss").Click += (_, _) => Window.Close();
    }

    private void OpenViewer(ViewerFactory createViewer, PortChoice port)
    {
        try
        {
            var page = createViewer(TrayViewer.Address(tables.Local, port), tabs);
            tabs.Add($"{port.Tunnel}:{port.Number}", page);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Activity.Text = $"Could not open the viewer. Refresh the relay list and check WebView2. ({AppLog.ErrorCode(ex)})";
        }
    }

    internal TrayStatusTarget Refresh(LocalStatus local)
    {
        tables.Loading(local);
        UpdateActions();
        Activity.Text = "";
        return new(tables.SetTunnels, closed);
    }

    private void UpdateActions()
    {
        Window.GetControl<Border>("ServerPanel").IsEnabled = Catalog.Root.IsEnabled = Mappings.IsEnabled = !busy;
        Window.GetControl<Button>("Logout").IsEnabled = !busy;
        Catalog.CreateTunnel.IsEnabled = tables.Servers.Length != 0;
    }

    private async Task EditAsync(TrayEditor form)
    {
        if (Editor is not null || busy) return;
        Editor = form.Dialog;
        Request? request;
        try { request = await form.PromptAsync(Window, closed); }
        finally { Editor = null; }
        if (request is not null) await SubmitAsync(request);
    }

    private Task SubmitAsync(Request request) => request.Command switch
    {
        "relay-add" or "server-remove" or "logout" => registration.ChangeAsync(request, tables.Local, closed),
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
        if (busy) return false;
        busy = true;
        Activity.Text = pending;
        UpdateActions();
        try { return await change(operation, local => AfterChange(local, reload), ct); }
        finally
        {
            if (!closed.IsCancellationRequested)
            {
                busy = false;
                Activity.Text = "";
                UpdateActions();
            }
        }
    }

    private TrayStatusTarget? AfterChange(LocalStatus local, bool reload)
    {
        if (reload || !local.CanList) return Refresh(local);
        tables.SetLocal(local);
        tables.RefreshLinks();
        return null;
    }
}
