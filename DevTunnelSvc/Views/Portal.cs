using Avalonia.Controls;
using Avalonia.Input;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Views;

internal sealed class Portal
{
    internal UserControl Root { get; } = Ui.Load<UserControl>("Views/Portal");
    private SelectableTextBlock Error => Root.GetControl<SelectableTextBlock>("Error");
    internal event Action<PortalRequest>? Requested;

    internal Portal(PortalPage page)
    {
        Header(page);
        var dashboard = page.Page == "dashboard";
        Action("Keys", dashboard && page.Terminal, "keys");
        Action("Logout", dashboard && !page.Demo, "logout");
        if (!string.IsNullOrEmpty(page.Error)) Fail(page.Error);
    }

    private void Header(PortalPage page)
    {
        var brand = Root.GetControl<TextBlock>("Brand");
        brand.Text = page.Demo ? "DevTunnelSvc Demo" : "DevTunnelSvc Relay";
        brand.IsVisible = page.Page is "dashboard" or "welcome";
        Root.GetControl<TextBlock>("Account").Text = page.Demo ? "Demo only" : page.User;
        Action("Tunnels", !brand.IsVisible, "home");
    }

    private void Action(string name, bool visible, string operation)
    {
        var button = Root.GetControl<Button>(name);
        button.IsVisible = visible;
        button.Click += (_, _) => Submit(new(operation));
    }

    private void Submit(PortalRequest request) => Requested?.Invoke(request);

    internal static void BindSubmit(Control form, Button button, Action submit)
    {
        button.Click += (_, _) => submit();
        form.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || e.Source is not TextBox || !button.IsEffectivelyEnabled) return;
            e.Handled = true;
            submit();
        };
    }

    internal void Show(Control content) => Root.GetControl<ContentControl>("Content").Content = content;

    internal void Fail(string text)
    {
        Error.Text = text;
        Error.IsVisible = true;
    }

    internal void Status(string text)
    {
        var status = Root.GetControl<TextBlock>("Status");
        status.Text = text;
        status.IsVisible = text.Length > 0;
    }

    internal void ShowAccount(PortalPage page)
    {
        if (page.Demo) Status("Use sample values only. No real keys or connections.");
        Show(page.Page switch
        {
            "connect" => new Connection(page, Submit, Fail).Root,
            "keys" => KeyManager.Create(page, Submit),
            _ => throw new InvalidDataException("Unknown account screen.")
        });
    }
}

internal sealed class Connection
{
    internal ScrollViewer Root { get; } = Ui.Load<ScrollViewer>("Views/Connection");
    private readonly ComboBox protocol;
    private readonly ComboBox key;
    private readonly TextBox address;
    private readonly TextBox username;
    private readonly Button connect;
    private readonly List<string> names;
    private string Selected => names[protocol.SelectedIndex];

    internal Connection(PortalPage page, Action<PortalRequest> submit, Action<string> fail)
    {
        Root.GetControl<TextBlock>("Title").Text = $"Connect to {page.Name}:{page.Port}";
        protocol = Root.GetControl<ComboBox>("Protocol");
        key = Root.GetControl<ComboBox>("Key");
        address = Root.GetControl<TextBox>("Address");
        username = Root.GetControl<TextBox>("Username");
        connect = Root.GetControl<Button>("Connect");
        address.Text = page.Address;
        username.Text = page.Username;
        key.ItemsSource = page.Keys.Select(k => k.Label).ToArray();
        if (page.Keys.Length > 0) key.SelectedIndex = page.SelectedKey;
        names = EnabledProtocols(page);
        protocol.ItemsSource = names.Select(p => p == "ssh" ? "SSH terminal" : $"Web browser ({p.ToUpperInvariant()})").ToArray();
        protocol.SelectedIndex = Math.Max(0, names.IndexOf(page.SelectedProtocol));
        protocol.SelectionChanged += (_, _) => SelectProtocol();
        SelectProtocol();
        Root.GetControl<Button>("ManageKeys").Click += (_, _) => submit(new("keys"));
        Portal.BindSubmit(Root, connect, () => Connect(submit, fail));
    }

    private static List<string> EnabledProtocols(PortalPage page)
    {
        var names = new List<string>();
        if (page.Preview) names.AddRange(["http", "https"]);
        if (page.Terminal) names.Add("ssh");
        if (names.Count == 0) throw new InvalidDataException("No viewer enabled.");
        return names;
    }

    private void SelectProtocol()
    {
        var ssh = Selected == "ssh";
        Root.GetControl<StackPanel>("Web").IsVisible = !ssh;
        Root.GetControl<StackPanel>("Ssh").IsVisible = ssh;
        connect.IsEnabled = !ssh || key.SelectedIndex >= 0;
    }

    private void Connect(Action<PortalRequest> submit, Action<string> fail)
    {
        var ssh = Selected == "ssh";
        var field = ssh ? username : address;
        if (string.IsNullOrWhiteSpace(field.Text))
        {
            fail(ssh ? "Enter an SSH username." : "Enter the application hostname.");
            field.Focus();
            return;
        }
        submit(new("connect", field.Text, key.SelectedIndex, Selected));
    }
}

internal static class KeyManager
{
    internal static ScrollViewer Create(PortalPage page, Action<PortalRequest> submit)
    {
        var root = Ui.Load<ScrollViewer>("Views/KeyManager");
        root.GetControl<ItemsControl>("Keys").ItemsSource = page.Keys;
        root.GetControl<ItemsControl>("Hosts").ItemsSource = page.Hosts;
        root.GetControl<StackPanel>("Trusted").IsVisible = page.Hosts.Length > 0;
        var source = root.GetControl<ComboBox>("Source");
        source.ItemsSource = page.Imports.Select(name => $"Link provisioned key: {name}").Prepend("Generate RSA-3072").ToArray();
        source.SelectedIndex = 0;
        if (page.Demo) ShowDemo(root, source);
        var label = root.GetControl<TextBox>("Label");
        var add = root.GetControl<Button>("Add");
        add.IsEnabled = false;
        label.TextChanging += (_, _) => add.IsEnabled = !string.IsNullOrWhiteSpace(label.Text);
        Portal.BindSubmit(root, add, () => submit(new("add", label.Text, source.SelectedIndex - 1)));
        root.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is Button button) RowAction(page, button, submit);
        });
        return root;
    }

    private static void ShowDemo(ScrollViewer root, ComboBox source)
    {
        source.IsVisible = false;
        root.GetControl<TextBlock>("NoticeTitle").Text = "Demo keys";
        root.GetControl<TextBlock>("Notice").Text = "These are sample names only. No keys are generated or used. Changes last until the demo stops.";
        root.GetControl<TextBlock>("Instructions").IsVisible = false;
        root.GetControl<TextBlock>("Revocation").IsVisible = false;
    }

    private static void RowAction(PortalPage page, Button button, Action<PortalRequest> submit)
    {
        if (button.DataContext is PortalKey key)
            submit(new(button.Name == "Copy" ? "copy" : "revoke", Index: Array.IndexOf(page.Keys, key)));
        else if (button.DataContext is PortalHost pin)
            submit(new("forget", Index: Array.IndexOf(page.Hosts, pin)));
    }
}
