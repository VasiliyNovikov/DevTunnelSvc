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
    internal static TrayEditor Add(bool first)
    {
        var alias = new TextBox { Name = "Alias", PlaceholderText = first ? RelayServers.InitialAlias + " (optional)" : "work" };
        var address = new TextBox { Name = "Origin", PlaceholderText = "https://relay.example.net" };
        return new TrayEditor("Add server", "Add and sign in", () => Add(alias.Text, address.Text, first),
            TrayEditor.Hint("Only add a relay you trust. It will receive a GitHub access token after you approve sign-in."),
            TrayEditor.Field("Server name", alias), TrayEditor.Field("HTTPS address", address));
    }

    internal static TrayEditor SignOut() => new("Sign out of all servers?", "Sign out", () => new("logout"),
        TrayEditor.Hint("This stops all local hosts and connections and removes saved mappings, sign-ins and elevated approvals for every relay on this PC."),
        TrayEditor.Hint("Desktop viewers disconnect. Server registrations, tunnels on the relay and browser dashboard sign-ins are kept."));

    internal static void Show(StackPanel registered, LocalStatus local, IReadOnlyDictionary<string, string> accounts, Func<Request, Task> submit)
    {
        registered.Children.Clear();
        if (local.Servers.Length == 0) registered.Children.Add(TrayEditor.Hint("Add a server to get started."));
        foreach (var server in local.Servers)
        {
            var inUse = local.Mappings.Any(m => m.Tunnel.StartsWith(server.Name + "/", StringComparison.Ordinal));
            var status = server.SignedIn ? SignedIn(server, accounts) : "Signed out";
            registered.Children.Add(Row(server, status, isDefault: server == local.Servers[0], inUse, submit));
        }
    }

    internal static string Summary(LocalStatus local, IReadOnlyDictionary<string, string> accounts)
    {
        if (!local.SignedIn) return "Signed out";
        var identities = local.Servers.Where(s => s.SignedIn).Select(s => SignedIn(s, accounts)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return identities is [var status] ? status : "Signed in (see Servers)";
    }

    private static string SignedIn(LocalServerStatus server, IReadOnlyDictionary<string, string> accounts) =>
        accounts.TryGetValue(server.Name, out var login) ? $"Signed in as {login}" : "Signed in";

    private static Request Add(string? name, string? address, bool first) =>
        new("relay-add", Server: first && string.IsNullOrWhiteSpace(name) ? null : TunnelKey.RequireName(name?.Trim()))
        { RelayOrigin = RelayServer.RequireOrigin(address?.Trim()).AbsoluteUri };

    private static TextBlock Heading(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold };

    private static Grid Row(LocalServerStatus server, string status, bool isDefault, bool inUse, Func<Request, Task> submit)
    {
        var name = isDefault ? $"{server.Name} (default)" : server.Name;
        var details = new StackPanel { Children = { Heading($"{name} - {status}"), TrayEditor.Hint(server.Origin) } };
        if (!server.SignedIn)
        {
            var login = new Button { Content = "Sign in", Margin = new Thickness(0, 6, 0, 0) };
            login.Click += async (_, _) => await submit(new Request("relay-add", Server: server.Name) { RelayOrigin = server.Origin });
            details.Children.Add(login);
        }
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
        else remove.Flyout = ConfirmRemoval(server, submit);
        Grid.SetColumn(remove, 1);
        return new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12, Children = { details, remove } };
    }

    private static Flyout ConfirmRemoval(LocalServerStatus server, Func<Request, Task> submit)
    {
        var button = new Button { Content = "Remove server", HorizontalAlignment = HorizontalAlignment.Right };
        var question = TrayEditor.Hint($"Remove {server.Name} and forget its sign-in on this PC? Its desktop viewers will disconnect. Tunnels on the relay will not be deleted.");
        var flyout = new Flyout { Content = new StackPanel { MaxWidth = 290, Spacing = 12, Children = { question, button } } };
        button.Click += async (_, _) =>
        {
            flyout.Hide();
            await submit(new Request("server-remove", Server: server.Name) { RelayOrigin = server.Origin });
        };
        return flyout;
    }
}
