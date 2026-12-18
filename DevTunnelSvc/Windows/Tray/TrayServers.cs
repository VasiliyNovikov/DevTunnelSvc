using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DevTunnelSvc.Platform;

internal static class TrayServers
{
    internal static TrayEditor Manage(LocalStatus local)
    {
        var registered = new StackPanel { Spacing = 12 };
        var list = new ScrollViewer { Content = registered, MaxHeight = 180 };
        var alias = new TextBox { Name = "Alias", Header = "Server name", PlaceholderText = local.CanList ? "work" : RelayServers.InitialAlias + " (optional)" };
        var address = new TextBox { Name = "Origin", Header = "HTTPS address", PlaceholderText = "https://relay.example.net" };
        var editor = new TrayEditor("Servers", "Add and sign in", () => Add(alias.Text, address.Text, first: !local.CanList),
            list, Heading("Add server"), TrayEditor.Hint("Only add a relay you trust. It will receive a GitHub access token after you approve sign-in."), alias, address);
        editor.Dialog.CloseButtonText = "Close";
        foreach (var server in local.Servers)
        {
            var inUse = local.Mappings.Any(m => m.Tunnel.StartsWith(server.Name + "/", StringComparison.Ordinal));
            registered.Children.Add(Row(server, server == local.Servers[0], inUse, editor));
        }
        return editor;
    }

    private static Request Add(string name, string address, bool first) =>
        new("relay-add", Server: first && string.IsNullOrWhiteSpace(name) ? null : TunnelKey.RequireName(name.Trim()))
        { RelayOrigin = RelayServer.RequireOrigin(address.Trim()).AbsoluteUri };

    private static TextBlock Heading(string text) =>
        new() { Text = text, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] };

    private static Grid Row(LocalServerStatus server, bool isDefault, bool inUse, TrayEditor editor)
    {
        var status = server.SignedIn ? "Signed in" : "Signed out";
        var name = isDefault ? $"{server.Name} (default)" : server.Name;
        var details = new StackPanel { Children = { Heading($"{name} - {status}"), TrayEditor.Hint(server.Origin) } };
        var remove = TrayTable.IconButton("\uE74D", $"Remove server {server.Name}");
        remove.Tag = server.Name;
        remove.IsEnabled = !inUse;
        if (inUse) details.Children.Add(TrayEditor.Hint("Disconnect local mappings before removing this server."));
        else remove.Flyout = ConfirmRemoval(server, editor);
        Grid.SetColumn(remove, 1);
        return new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
            Children = { details, remove }
        };
    }

    private static Flyout ConfirmRemoval(LocalServerStatus server, TrayEditor editor)
    {
        var button = new Button { Content = "Remove server", HorizontalAlignment = HorizontalAlignment.Right };
        var question = TrayEditor.Hint($"Remove {server.Name} and forget its sign-in on this PC? Tunnels on the relay will not be deleted.");
        var flyout = new Flyout { Content = new StackPanel { MaxWidth = 290, Spacing = 12, Children = { question, button } } };
        button.Click += (_, _) =>
        {
            flyout.Hide();
            editor.Complete(new("server-remove", Server: server.Name) { RelayOrigin = server.Origin });
        };
        return flyout;
    }
}
