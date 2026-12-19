using System.CommandLine.Parsing;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using DevTunnelSvc.Apps;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Control = Avalonia.Controls.Control;

namespace DevTunnelSvc.Platform;

internal sealed class TrayHostForm
{
    private readonly ComboBoxItem port = new() { Content = "Port" }, app = new() { Content = "App" }, ssh = new() { Content = "SSH" };
    private readonly ComboBox selector;
    private readonly TextBlock hint = TrayEditor.Hint("");
    private readonly ComboBox server;
    private readonly TextBox tunnel = new() { Name = "TunnelName", PlaceholderText = "web" };
    private readonly TextBox published = TrayEditor.Port("TunnelPort");
    private readonly TextBox local = TrayEditor.Port("LocalPort");
    private readonly TextBox executable = new() { Name = "Executable", PlaceholderText = @"C:\Tools\monitor.exe" };
    private readonly TextBox arguments = new() { Name = "Arguments", PlaceholderText = "Use double quotes around spaces" };
    private readonly TextBox folder = new() { Name = "Folder", PlaceholderText = "Folder containing the executable" };
    private readonly StackPanel program = new() { Spacing = 12 };
    private readonly TextBlock localLabel = new();
    internal TrayEditor Editor { get; }

    internal TrayHostForm(string[] servers, bool allowApps, TunnelKey existing)
    {
        server = TrayEditor.ServerPicker(servers);
        server.SelectedItem = existing.Server;
        tunnel.Text = existing.Id;
        app.IsEnabled = ssh.IsEnabled = allowApps;
        selector = new() { Name = "HostType", Items = { port, app, ssh }, SelectedItem = port, HorizontalAlignment = HorizontalAlignment.Stretch };
        local.PlaceholderText = "Same as tunnel port";
        program.Children.Add(TrayEditor.Field("Executable", executable));
        program.Children.Add(TrayEditor.Field("Arguments (optional)", arguments));
        program.Children.Add(TrayEditor.Field("Working folder (optional)", folder));
        Editor = new("New host", "Start host", HostRequest, TrayEditor.Field("Host type", selector), hint,
            Pair(TrayEditor.Field("Server", server), TrayEditor.Field("Tunnel name", tunnel)),
            Pair(TrayEditor.Field("Tunnel port", published), new StackPanel { Spacing = 4, Children = { localLabel, local } }), program);
        selector.SelectionChanged += (_, _) => SelectMode();
        foreach (var box in new[] { tunnel, published, local, executable })
            box.TextChanging += (_, _) => CheckInput();
        SelectMode();
    }

    private static Grid Pair(Control left, Control right)
    {
        Grid.SetColumn(right, 1);
        return new Grid { ColumnSpacing = 12, ColumnDefinitions = new("*,*"), Children = { left, right } };
    }

    private void SelectMode()
    {
        program.IsVisible = selector.SelectedItem == app;
        localLabel.Text = selector.SelectedItem == port ? "Local target port" : "Local SSH port";
        AutomationProperties.SetName(local, localLabel.Text);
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

    private void CheckInput() => Editor.Primary.IsEnabled = !string.IsNullOrWhiteSpace(tunnel.Text) &&
        ValidPorts() && (selector.SelectedItem != app || !string.IsNullOrWhiteSpace(executable.Text));

    private bool ValidPorts() => TrayEditor.ValidPort(published) && (string.IsNullOrEmpty(local.Text) || TrayEditor.ValidPort(local));

    private Request HostRequest()
    {
        var key = TunnelKey.Relay(TrayEditor.SelectedServer(server), tunnel.Text?.Trim() ?? "");
        var tunnelPort = TrayEditor.ReadPort(published);
        var localPort = string.IsNullOrEmpty(local.Text) ? tunnelPort : TrayEditor.ReadPort(local);
        var map = Configure(new(Host: true, key, TunnelPort: tunnelPort, LocalPort: localPort));
        return Request.Open(map);
    }

    private Mapping Configure(Mapping map)
    {
        if (selector.SelectedItem is not ComboBoxItem { IsEnabled: true } mode) throw new ArgumentException("Select an available host type.");
        if (mode == port) return map;
        if (mode == ssh) return map.WithSshServer();
        return map.WithApp(ResolveProgram(executable.Text?.Trim() ?? "", arguments.Text ?? "", folder.Text?.Trim() ?? ""));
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
