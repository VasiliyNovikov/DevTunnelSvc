using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Platform;

internal static class TrayServers
{
    internal static TrayEditor Manage(LocalStatus local)
    {
        var registered = new StackPanel { Spacing = 12 };
        var list = new ScrollViewer { Content = registered, MaxHeight = 180 };
        var alias = new TextBox { Name = "Alias", PlaceholderText = local.CanList ? "work" : RelayServers.InitialAlias + " (optional)" };
        var address = new TextBox { Name = "Origin", PlaceholderText = "https://relay.example.net" };
        var editor = new TrayEditor("Servers", "Add and sign in", () => Add(alias.Text, address.Text, first: !local.CanList),
            list, Heading("Add server"), TrayEditor.Hint("Only add a relay you trust. It will receive a GitHub access token after you approve sign-in."),
            TrayEditor.Field("Server name", alias), TrayEditor.Field("HTTPS address", address));
        editor.Dialog.GetControl<Button>("Cancel").Content = "Close";
        foreach (var server in local.Servers)
        {
            var inUse = local.Mappings.Any(m => m.Tunnel.StartsWith(server.Name + "/", StringComparison.Ordinal));
            registered.Children.Add(Row(server, isDefault: server == local.Servers[0], inUse, editor.Dialog));
        }
        return editor;
    }

    private static Request Add(string? name, string? address, bool first) =>
        new("relay-add", Server: first && string.IsNullOrWhiteSpace(name) ? null : TunnelKey.RequireName(name?.Trim()))
        { RelayOrigin = RelayServer.RequireOrigin(address?.Trim()).AbsoluteUri };

    private static TextBlock Heading(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold };

    private static Grid Row(LocalServerStatus server, bool isDefault, bool inUse, Window dialog)
    {
        var status = server.SignedIn ? "Signed in" : "Signed out";
        var name = isDefault ? $"{server.Name} (default)" : server.Name;
        var details = new StackPanel { Children = { Heading($"{name} - {status}"), TrayEditor.Hint(server.Origin) } };
        var remove = new Button
        {
            Classes = { "icon" },
            Content = new PathIcon { Data = (Geometry)Application.Current!.FindResource("Remove")!, Width = 14, Height = 14 },
            Tag = server.Name,
            IsEnabled = !inUse
        };
        var label = $"Remove server {server.Name}";
        AutomationProperties.SetName(remove, label);
        ToolTip.SetTip(remove, label);
        if (inUse) details.Children.Add(TrayEditor.Hint("Disconnect local mappings before removing this server."));
        else remove.Flyout = ConfirmRemoval(server, dialog);
        Grid.SetColumn(remove, 1);
        return new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12, Children = { details, remove } };
    }

    private static Flyout ConfirmRemoval(LocalServerStatus server, Window dialog)
    {
        var button = new Button { Content = "Remove server", HorizontalAlignment = HorizontalAlignment.Right };
        var question = TrayEditor.Hint($"Remove {server.Name} and forget its sign-in on this PC? Tunnels on the relay will not be deleted.");
        var flyout = new Flyout { Content = new StackPanel { MaxWidth = 290, Spacing = 12, Children = { question, button } } };
        button.Click += (_, _) =>
        {
            flyout.Hide();
            dialog.Close(new Request("server-remove", Server: server.Name) { RelayOrigin = server.Origin });
        };
        return flyout;
    }
}
