using System.Runtime.InteropServices.JavaScript;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Input;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.BrowserSsh;

internal static partial class BrowserPortal
{
    [JSImport("screen", "portal")]
    private static partial string Screen();

    [JSImport("request", "portal")]
    private static partial void Request(string json);

    internal static void Send(PortalRequest action) => Request(JsonSerializer.Serialize(action, PortalJson.Default.PortalRequest));

    internal static UserControl Create()
    {
        var page = JsonSerializer.Deserialize(Screen(), PortalJson.Default.PortalPage) ?? throw new InvalidDataException();
        var portal = new Portal(page);
        portal.Requested += Send;
        Dashboard? dashboard = null;
        if (page.Page == "welcome")
        {
            var welcome = Ui.Load<ScrollViewer>("Welcome");
            welcome.GetControl<Button>("Login").Click += (_, _) => Send(new("login"));
            portal.Show(welcome);
        }
        else if (page.Page == "dashboard")
        {
            dashboard = new(page);
            portal.Show(dashboard.Root);
        }
        else portal.ShowAccount(page);
        BrowserApp.Subscribe((kind, value) => Update(portal, dashboard, kind, value));
        return portal.Root;
    }

    private static void Update(Portal portal, Dashboard? dashboard, string kind, string value)
    {
        if (kind == "rows") dashboard?.Show(value);
        else if (kind == "error") portal.Fail(value);
        else portal.Status(value);
    }
}

internal sealed class Dashboard
{
    internal Grid Root { get; } = Ui.Load<Grid>("Dashboard");
    private readonly Workspace workspace = new(desktop: false);
    private readonly Grid dialog;
    private readonly TextBox name;
    private string? deleting;

    internal Dashboard(PortalPage page)
    {
        dialog = Root.GetControl<Grid>("Dialog");
        name = Root.GetControl<TextBox>("Name");
        Root.GetControl<ContentControl>("Workspace").Content = workspace.Root;
        workspace.ShowRows([], "Loading tunnels...");
        workspace.CreateTunnel.Click += (_, _) => Prompt(null);
        workspace.Reload.Click += (_, _) => BrowserPortal.Send(new("refresh"));
        workspace.Delete += Prompt;
        workspace.Connect += port => BrowserPortal.Send(new("open", port.Tunnel, port.Number));
        Root.GetControl<Button>("Cancel").Click += (_, _) => Close();
        Root.GetControl<Button>("Accept").Click += (_, _) => Submit();
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            if (e.Key == Key.Enter && e.Source == name) Submit();
        };
        ConfigureCommands(page);
    }

    private void ConfigureCommands(PortalPage page)
    {
        var toggle = Root.GetControl<Button>("Commands");
        var commands = Root.GetControl<ScrollViewer>("Setup");
        toggle.IsVisible = Root.GetControl<TextBlock>("Expiry").IsVisible = !page.Demo;
        toggle.Click += (_, _) =>
        {
            commands.IsVisible = !commands.IsVisible;
            Root.GetControl<ContentControl>("Workspace").IsVisible = !commands.IsVisible;
            toggle.Content = commands.IsVisible ? "Tunnel workspace" : "CLI commands";
        };
        commands.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is Button { DataContext: string text }) BrowserPortal.Send(new("copy-command", text));
        });
    }

    internal void Show(string json)
    {
        var snapshot = JsonSerializer.Deserialize(json, WorkspaceJson.Default.DashboardSnapshot) ?? throw new InvalidDataException();
        workspace.ShowRows(snapshot.Rows, "Create a tunnel to get started.");
        Root.GetControl<ItemsControl>("Examples").ItemsSource = snapshot.Commands;
    }

    private void Prompt(string? tunnel)
    {
        deleting = tunnel;
        var (question, hint, action) = tunnel is null
            ? ("Create tunnel", "Use 1-32 lowercase letters, digits or hyphens.", "Create")
            : ($"Delete {tunnel}?", "This also deletes the tunnel's traffic history.", "Delete");
        Root.GetControl<TextBlock>("Question").Text = question;
        Root.GetControl<TextBlock>("Hint").Text = hint;
        Root.GetControl<Button>("Accept").Content = action;
        name.Text = "";
        name.IsVisible = tunnel is null;
        workspace.Root.IsEnabled = false;
        Root.GetControl<Button>("Commands").IsEnabled = false;
        dialog.IsVisible = true;
        if (tunnel is null) name.Focus();
        else Root.GetControl<Button>("Cancel").Focus();
    }

    private void Submit()
    {
        if (deleting is not null) BrowserPortal.Send(new("delete", deleting));
        else if (RelayApi.IsName(name.Text)) BrowserPortal.Send(new("create", name.Text));
        else
        {
            Root.GetControl<TextBlock>("Hint").Text = "Enter a valid name starting with a lowercase letter or digit.";
            name.Focus();
            return;
        }
        Close();
    }

    private void Close()
    {
        dialog.IsVisible = false;
        workspace.Root.IsEnabled = true;
        Root.GetControl<Button>("Commands").IsEnabled = true;
    }
}

internal sealed record DashboardSnapshot(TunnelRow[] Rows, string[] Commands);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DashboardSnapshot))]
internal sealed partial class WorkspaceJson : JsonSerializerContext;
