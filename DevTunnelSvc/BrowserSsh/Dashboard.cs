using System.Runtime.InteropServices.JavaScript;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.BrowserSsh;

internal sealed partial class BrowserPortal
{
    private readonly Portal portal;
    private Dashboard? dashboard;

    [JSImport("screen", "portal")]
    private static partial string Screen();

    [JSImport("request", "portal")]
    private static partial void Request(string json);

    [JSImport("bindClipboard", "portal")]
    private static partial void BindClipboard([JSMarshalAs<JSType.Function<JSType.String>>] Func<string> selection,
        [JSMarshalAs<JSType.Function<JSType.String>>] Action<string> replace);

    [JSImport("copySelection", "portal")]
    private static partial bool CopySelection(string text);

    [JSImport("pasteSelection", "portal")]
    private static partial Task<string> PasteSelection();

    internal static void Send(PortalRequest action) => Request(JsonSerializer.Serialize(action, PortalJson.Default.PortalRequest));

    internal static UserControl Create() => new BrowserPortal().portal.Root;

    private BrowserPortal()
    {
        var page = Read(Screen());
        portal = new Portal(page);
        portal.Requested += Send;
        Show(page);
        BindClipboard(() => Selection(Focused), text => ReplaceSelection(Focused, text));
        portal.Root.AddHandler(TextBox.CopyingToClipboardEvent, Copy);
        portal.Root.AddHandler(TextBox.CuttingToClipboardEvent, Copy);
        portal.Root.AddHandler(SelectableTextBlock.CopyingToClipboardEvent, Copy);
        portal.Root.AddHandler(TextBox.PastingFromClipboardEvent, Paste);
        BrowserApp.Subscribe(Update);
    }

    private IInputElement? Focused => TopLevel.GetTopLevel(portal.Root)?.FocusManager?.GetFocusedElement();

    private static string Selection(object? source) => source switch
    {
        TextBox { CanCopy: true } field => field.SelectedText ?? "",
        SelectableTextBlock text => text.SelectedText ?? "",
        _ => ""
    };

    private static void ReplaceSelection(object? source, string text)
    {
        if (source is TextBox { IsReadOnly: false, IsEffectivelyEnabled: true } field)
            field.SelectedText = text;
    }

    private void Copy(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var text = Selection(e.Source);
        if (text.Length == 0) return;
        if (!CopySelection(text)) portal.Fail("Could not copy the selection. Use Ctrl+C or Command+C.");
        else if (e.RoutedEvent == TextBox.CuttingToClipboardEvent) ReplaceSelection(e.Source, "");
    }

    private async void Paste(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (e.Source is not TextBox { CanPaste: true } field) return;
        var selection = (field, field.Text, field.SelectionStart, field.SelectionEnd);
        var text = await PasteSelection();
        if (text.Length > 0 && selection == (Focused, field.Text, field.SelectionStart, field.SelectionEnd))
            ReplaceSelection(field, text);
    }

    private static PortalPage Read(string json) =>
        JsonSerializer.Deserialize(json, PortalJson.Default.PortalPage) ?? throw new InvalidDataException();

    private void Show(PortalPage page)
    {
        if (page.Page == "welcome")
        {
            dashboard = null;
            var welcome = Ui.Load<ScrollViewer>("Welcome");
            var login = welcome.GetControl<Button>("Login");
            if (page.Demo) login.Content = "Return to demo";
            login.Click += (_, _) => Send(new("login"));
            portal.Show(welcome);
        }
        else if (page.Page == "dashboard")
        {
            dashboard ??= new(page);
            portal.Show(dashboard.Root);
        }
        else portal.ShowAccount(page);
    }

    private void Update(string kind, string value)
    {
        switch (kind)
        {
            case "screen":
                var page = Read(value);
                portal.Navigate(page);
                Show(page);
                break;
            case "error": portal.Fail(value); break;
            case "status": portal.Status(value); break;
            default: dashboard?.Update(kind, value); break;
        }
    }
}

internal sealed class Dashboard
{
    internal Grid Root { get; } = Ui.Load<Grid>("Dashboard");
    private readonly Workspace workspace = new(desktop: false);
    private readonly Grid dialog;
    private readonly TextBox name;
    private readonly FormField tunnelName;
    private string? deleting;

    internal Dashboard(PortalPage page)
    {
        dialog = Root.GetControl<Grid>("Dialog");
        name = Root.GetControl<TextBox>("Name");
        tunnelName = new(name, "", PortalFields.NameError);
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
        Root.GetControl<ContentControl>("SetupCommand").Content = page.Command;
        Root.GetControl<TextBlock>("Expiry").IsVisible = !page.Demo;
        Root.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is Button { Name: "CopyCommand", CommandParameter: string text } button)
            {
                button.Content = "Copy";
                BrowserPortal.Send(new("copy-command", text));
            }
        });
    }

    internal void Update(string kind, string value)
    {
        if (kind == "rows") Show(value);
        else if (kind == "copied") Copied(value);
    }

    private void Copied(string text)
    {
        foreach (var button in Root.GetVisualDescendants().OfType<Button>())
            if (button.Name == "CopyCommand" && Equals(button.CommandParameter, text)) button.Content = "Copied";
    }

    private void Show(string json)
    {
        var snapshot = JsonSerializer.Deserialize(json, WorkspaceJson.Default.DashboardSnapshot) ?? throw new InvalidDataException();
        var open = workspace.Tunnels.Items.OfType<TunnelRow>().Where(row => row.CommandsExpanded).Select(row => row.Name).ToHashSet();
        foreach (var row in snapshot.Rows) row.CommandsExpanded = open.Contains(row.Name);
        workspace.ShowRows(snapshot.Rows, "Create a tunnel to get started.");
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
        tunnelName.ClearError();
        name.IsVisible = tunnel is null;
        workspace.Root.IsEnabled = false;
        Root.GetControl<Expander>("Setup").IsEnabled = false;
        dialog.IsVisible = true;
        if (tunnel is null) name.Focus();
        else Root.GetControl<Button>("Cancel").Focus();
    }

    private void Submit()
    {
        if (deleting is not null) BrowserPortal.Send(new("delete", deleting));
        else if (tunnelName.Validate()) BrowserPortal.Send(new("create", tunnelName.Text));
        else return;
        Close();
    }

    private void Close()
    {
        dialog.IsVisible = false;
        workspace.Root.IsEnabled = true;
        Root.GetControl<Expander>("Setup").IsEnabled = true;
    }
}

internal sealed record DashboardSnapshot(TunnelRow[] Rows);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DashboardSnapshot))]
internal sealed partial class WorkspaceJson : JsonSerializerContext;
