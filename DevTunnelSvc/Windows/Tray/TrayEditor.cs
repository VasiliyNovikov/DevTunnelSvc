using System.Globalization;
using DevTunnelSvc.RelayClient;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace DevTunnelSvc.Platform;

internal sealed class TrayEditor
{
    internal ContentDialog Dialog { get; }
    private Request? request;

    internal TrayEditor(string title, string submit, Func<Request> build, params UIElement[] fields)
    {
        var content = new StackPanel { Spacing = 12 };
        foreach (var field in fields) content.Children.Add(field);
        var error = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        content.Children.Add(error);
        Dialog = new() { Title = title, PrimaryButtonText = submit, CloseButtonText = "Cancel", Content = content };
        Dialog.PrimaryButtonClick += (_, e) =>
        {
            try { request = build(); }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                e.Cancel = true;
                error.Message = AppLog.Detail(ex);
                error.IsOpen = true;
            }
        };
    }

    internal async Task<Request?> PromptAsync(XamlRoot root, CancellationToken closed)
    {
        Dialog.XamlRoot = root;
        if (await Dialog.ShowAsync() != ContentDialogResult.Primary || closed.IsCancellationRequested) return null;
        return request ?? throw new InvalidOperationException("Missing tunnel action.");
    }

    internal static TrayEditor Connect(string tunnel, int tunnelPort)
    {
        var listener = Port("LocalPort", "Local listen port");
        listener.Text = tunnelPort.ToString(CultureInfo.InvariantCulture);
        var form = new TrayEditor("Connect", "Connect", () => new("connect", tunnel, tunnelPort, LocalPort: ReadPort(listener)),
            Hint($"Forward {tunnel}:{tunnelPort} to a port on this computer."), listener);
        form.Dialog.DefaultButton = ContentDialogButton.Primary;
        listener.TextChanging += (_, _) => form.Dialog.IsPrimaryButtonEnabled = ValidPort(listener);
        form.Dialog.Opened += (_, _) => listener.SelectAll();
        return form;
    }

    internal static TrayEditor AddServer(bool first)
    {
        var alias = new TextBox { Name = "Alias", Header = "Server name", PlaceholderText = first ? RelayServers.InitialAlias + " (optional)" : "work" };
        var address = new TextBox { Name = "Origin", Header = "HTTPS address", PlaceholderText = "https://relay.example.net" };
        return new("Add server", "Add and sign in", () => new("relay-add",
            Server: first && string.IsNullOrWhiteSpace(alias.Text) ? null : TunnelKey.RequireName(alias.Text.Trim()))
        { RelayOrigin = RelayServer.RequireOrigin(address.Text.Trim()).AbsoluteUri },
            Hint("Only add a relay you trust. It will receive a GitHub access token after you approve sign-in."), alias, address);
    }

    internal static TrayEditor Create(string[] servers)
    {
        var server = ServerPicker(servers);
        var name = TunnelName();
        name.PlaceholderText = "Leave blank to generate a name";
        var form = new TrayEditor("Create tunnel", "Create", () => new("relay-create",
            string.IsNullOrWhiteSpace(name.Text) ? null : TunnelKey.RequireName(name.Text.Trim()), Server: SelectedServer(server)),
            Hint("Reserve a name without publishing a port. Use lowercase letters, digits or hyphens."), server, name);
        form.Dialog.DefaultButton = ContentDialogButton.Primary;
        return form;
    }

    internal static TextBlock Hint(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    internal static TextBox TunnelName() => new() { Name = "TunnelName", Header = "Tunnel name", PlaceholderText = "web" };
    internal static ComboBox ServerPicker(string[] servers) => new()
    {
        Name = "Server",
        Header = "Server",
        HorizontalAlignment = HorizontalAlignment.Stretch,
        ItemsSource = servers,
        SelectedIndex = 0
    };

    internal static string SelectedServer(ComboBox server) =>
        server.SelectedItem as string ?? throw new ArgumentException("Select a signed-in server.");

    internal static TextBox Port(string name, string header) => new()
    {
        Name = name,
        Header = header,
        PlaceholderText = "1-65535",
        InputScope = new InputScope { Names = { new InputScopeName { NameValue = InputScopeNameValue.Number } } }
    };

    private static int? PortNumber(TextBox box) =>
        ushort.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port != 0 ? port : null;
    internal static bool ValidPort(TextBox box) => PortNumber(box).HasValue;
    internal static int ReadPort(TextBox box) => PortNumber(box) ?? throw new ArgumentException("Enter a port from 1 to 65535.");
}
