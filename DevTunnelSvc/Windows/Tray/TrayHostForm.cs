using System.CommandLine.Parsing;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DevTunnelSvc.Platform;

internal sealed class TrayHostForm
{
    private readonly SelectorBarItem port = Mode("Port", "\uE839"), app = Mode("App", "\uE71D"), ssh = Mode("SSH", "\uE756");
    private readonly SelectorBar selector;
    private readonly TextBlock hint = TrayEditor.Hint("");
    private readonly ComboBox server;
    private readonly TextBox tunnel = TrayEditor.TunnelName();
    private readonly TextBox published = TrayEditor.Port("TunnelPort", "Tunnel port");
    private readonly TextBox local = TrayEditor.Port("LocalPort", "Local target port");
    private readonly TextBox executable = new() { Name = "Executable", Header = "Executable", PlaceholderText = @"C:\Tools\monitor.exe" };
    private readonly TextBox arguments = new() { Name = "Arguments", Header = "Arguments (optional)", PlaceholderText = "Use double quotes around spaces" };
    private readonly TextBox folder = new() { Name = "Folder", Header = "Working folder (optional)", PlaceholderText = "Folder containing the executable" };
    internal TrayEditor Editor { get; }

    internal TrayHostForm(string[] servers, bool allowApps, TunnelKey? existing)
    {
        server = TrayEditor.ServerPicker(servers);
        if (existing is not null)
        {
            server.SelectedItem = existing.Server;
            tunnel.Text = existing.Id;
        }
        app.IsEnabled = ssh.IsEnabled = allowApps;
        selector = new() { Name = "HostType", Items = { port, app, ssh }, SelectedItem = port };
        AutomationProperties.SetName(selector, "Host type");
        local.PlaceholderText = "Same as tunnel port";
        Editor = new("New host", "Start host", HostRequest, selector, hint, Pair(server, tunnel), Pair(published, local), executable, arguments, folder);
        selector.SelectionChanged += (_, _) => SelectMode();
        foreach (var box in new[] { tunnel, published, local, executable })
            box.TextChanging += (_, _) => CheckInput();
        SelectMode();
    }

    private static SelectorBarItem Mode(string text, string glyph) => new() { Text = text, Icon = new FontIcon { Glyph = glyph } };

    private static Grid Pair(FrameworkElement left, FrameworkElement right)
    {
        Grid.SetColumn(right, 1);
        return new Grid { ColumnSpacing = 12, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition() }, Children = { left, right } };
    }

    private void SelectMode()
    {
        // Individual IsSelected flags can still reflect the previous tab during SelectionChanged.
        executable.Visibility = arguments.Visibility = folder.Visibility = selector.SelectedItem == app ? Visibility.Visible : Visibility.Collapsed;
        local.Header = selector.SelectedItem == port ? "Local target port" : "Local SSH port";
        hint.Text = HostHint();
        CheckInput();
    }

    private string HostHint()
    {
        if (!app.IsEnabled) return "Forward to a local TCP port. App and SSH hosting require the per-user service.";
        if (selector.SelectedItem == app) return @"Each key in .ssh\authorized_keys can run this app as you. Arguments are saved; don't include secrets.";
        if (selector.SelectedItem == ssh) return @"Every accepted key in .ssh\authorized_keys grants full shell, command and file access as you.";
        return "Forward traffic to a local TCP port. Enter a new or existing tunnel name.";
    }

    private void CheckInput() => Editor.Dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(tunnel.Text) &&
        ValidPorts() && (selector.SelectedItem != app || !string.IsNullOrWhiteSpace(executable.Text));

    private bool ValidPorts() => TrayEditor.ValidPort(published) && (local.Text.Length == 0 || TrayEditor.ValidPort(local));

    private Request HostRequest()
    {
        var key = TunnelKey.Relay(TrayEditor.SelectedServer(server), tunnel.Text.Trim());
        var tunnelPort = TrayEditor.ReadPort(published);
        var localPort = local.Text.Length == 0 ? tunnelPort : TrayEditor.ReadPort(local);
        var map = Configure(new(Host: true, key, TunnelPort: tunnelPort, LocalPort: localPort));
        return new(map.Kind, Service.Control.TunnelId(key), tunnelPort, localPort) { App = map.App };
    }

    private Mapping Configure(Mapping map)
    {
        if (selector.SelectedItem is not { IsEnabled: true } mode) throw new ArgumentException("Select an available host type.");
        if (mode == port) return map;
        if (mode == ssh) return map.WithSshServer();
        return map.WithApp(ResolveProgram(executable.Text.Trim(), arguments.Text, folder.Text.Trim()));
    }

    internal static HostedApp ResolveProgram(string name, string args, string workingDirectory)
    {
        // The tray inherits the worker's startup directory, not a folder chosen by the user.
        if (Path.GetFileName(name) != name && !Path.IsPathFullyQualified(name))
            throw new ArgumentException("Enter a full executable path or a program name on PATH.");
        var path = HostedApp.ResolveExecutable(name);
        if (workingDirectory.Length == 0)
            workingDirectory = Path.GetDirectoryName(path) ?? throw new ArgumentException("Select an executable file.");
        var program = new HostedApp(path, [.. CommandLineParser.SplitCommandLine(args)], workingDirectory);
        program.Validate();
        return program;
    }
}
