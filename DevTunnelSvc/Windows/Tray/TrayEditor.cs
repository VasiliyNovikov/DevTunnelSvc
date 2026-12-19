using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Views;
using Control = Avalonia.Controls.Control;

namespace DevTunnelSvc.Platform;

internal sealed class TrayEditor
{
    internal Window Dialog { get; } = Ui.Load<Window>("Tray/TrayEditor");
    internal Button Primary => Dialog.GetControl<Button>("PrimaryButton");

    internal TrayEditor(string title, string submit, Func<Request> build, params Control[] fields)
    {
        Dialog.Title = title;
        var content = Dialog.GetControl<StackPanel>("Fields");
        foreach (var field in fields) content.Children.Add(field);
        var error = Dialog.GetControl<TextBlock>("Error");
        Primary.Content = submit;
        Primary.Click += (_, _) =>
        {
            try { Dialog.Close(build()); }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                error.Text = AppLog.Detail(ex);
                error.IsVisible = true;
            }
        };
        Dialog.GetControl<Button>("Cancel").Click += (_, _) => Dialog.Close();
    }

    internal async Task<Request?> PromptAsync(Window owner, CancellationToken closed)
    {
        Dialog.Icon = owner.Icon;
        var request = await Dialog.ShowDialog<Request?>(owner);
        return closed.IsCancellationRequested ? null : request;
    }

    internal static TrayEditor Connect(string tunnel, int tunnelPort)
    {
        var listener = Port("LocalPort");
        listener.Text = tunnelPort.ToString(CultureInfo.InvariantCulture);
        var form = new TrayEditor("Connect", "Connect", () => new("connect", tunnel, tunnelPort, LocalPort: ReadPort(listener)),
            Hint($"Forward {tunnel}:{tunnelPort} to a port on this computer."), Field("Local listen port", listener));
        form.Primary.IsDefault = true;
        listener.TextChanging += (_, _) => form.Primary.IsEnabled = ValidPort(listener);
        form.Dialog.Opened += (_, _) => { listener.Focus(); listener.SelectAll(); };
        return form;
    }

    internal static TrayEditor Create(string[] servers)
    {
        var server = ServerPicker(servers);
        var name = new TextBox { Name = "TunnelName", PlaceholderText = "Leave blank to generate a name" };
        var form = new TrayEditor("Create tunnel", "Create", () => new("relay-create",
            string.IsNullOrWhiteSpace(name.Text) ? null : TunnelKey.RequireName(name.Text.Trim()), Server: SelectedServer(server)),
            Hint("Reserve a name without publishing a port. Use lowercase letters, digits or hyphens."),
            Field("Server", server), Field("Tunnel name", name));
        form.Primary.IsDefault = true;
        return form;
    }

    internal static TextBlock Hint(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    internal static StackPanel Field(string title, Control control)
    {
        AutomationProperties.SetName(control, title);
        return new() { Spacing = 4, Children = { Hint(title), control } };
    }

    internal static ComboBox ServerPicker(string[] servers) => new()
    {
        Name = "Server",
        HorizontalAlignment = HorizontalAlignment.Stretch,
        ItemsSource = servers,
        SelectedIndex = 0
    };

    internal static string SelectedServer(ComboBox server) =>
        server.SelectedItem as string ?? throw new ArgumentException("Select a signed-in server.");

    internal static TextBox Port(string name) => new() { Name = name, PlaceholderText = "1-65535" };

    private static int? PortNumber(TextBox box) =>
        ushort.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port != 0 ? port : null;
    internal static bool ValidPort(TextBox box) => PortNumber(box).HasValue;
    internal static int ReadPort(TextBox box) => PortNumber(box) ?? throw new ArgumentException("Enter a port from 1 to 65535.");
}
