using Avalonia.Automation;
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
        Root.SizeChanged += (_, e) => Root.Classes.Set("compact", e.NewSize.Width < 480);
        Root.GetControl<Button>("Tunnels").Click += (_, _) => Submit(new("home"));
        Root.GetControl<Button>("Keys").Click += (_, _) => Submit(new("keys"));
        Root.GetControl<Button>("Logout").Click += (_, _) => Submit(new("logout"));
        Navigate(page);
    }

    internal void Navigate(PortalPage page)
    {
        Header(page);
        Status("");
        Error.Text = null;
        Error.IsVisible = false;
        if (page is { Page: not ("connect" or "keys"), Error: { Length: > 0 } error }) Fail(error);
    }

    private void Header(PortalPage page)
    {
        var dashboard = page.Page == "dashboard";
        var backToTunnels = page.Page is "keys" or "connect";
        var brand = Root.GetControl<TextBlock>("Brand");
        var title = page.Demo ? "DevTunnelSvc Demo" : "DevTunnelSvc Relay";
        brand.Text = backToTunnels ? null : title;
        brand.Classes.Set("catalogTitle", dashboard);
        Root.GetControl<TextBlock>("Account").Text = page.User;
        Root.GetControl<Button>("Tunnels").IsVisible = backToTunnels;
        Root.GetControl<Button>("Keys").IsVisible = dashboard && page.Terminal;
        Root.GetControl<Button>("Logout").IsVisible = !string.IsNullOrEmpty(page.User);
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
            "keys" => KeyManager.Create(page, Submit, Fail),
            _ => throw new InvalidDataException("Unknown account screen.")
        });
    }
}

internal sealed class Connection
{
    internal ScrollViewer Root { get; } = Ui.Load<ScrollViewer>("Views/Connection");
    private readonly ComboBox protocol;
    private readonly ComboBox key;
    private readonly FormField address;
    private readonly FormField username;
    private readonly Button connect;
    private readonly List<string> names;
    private string Selected => names[protocol.SelectedIndex];
    private FormField ActiveField => Selected == "ssh" ? username : address;

    internal Connection(PortalPage page, Action<PortalRequest> submit, Action<string> fail)
    {
        Root.GetControl<TextBlock>("Title").Text = $"Connect to {page.Name}:{page.Port}";
        protocol = Root.GetControl<ComboBox>("Protocol");
        key = Root.GetControl<ComboBox>("Key");
        address = new(Root.GetControl<TextBox>("Address"), page.Address, PortalFields.HostnameError);
        username = new(Root.GetControl<TextBox>("Username"), page.Username, PortalFields.UsernameError);
        connect = Root.GetControl<Button>("Connect");
        names = EnabledProtocols(page);
        PopulateFields(page);
        Root.GetControl<Button>("ManageKeys").Click += (_, _) => submit(new("keys"));
        Portal.BindSubmit(Root, connect, () => Connect(submit));
        if (page.Error is { Length: > 0 } error && ActiveField.Validate()) fail(error);
    }

    private void PopulateFields(PortalPage page)
    {
        key.ItemsSource = page.Keys.Select(k => k.Label).ToArray();
        if (page.Keys.Length > 0) key.SelectedIndex = page.SelectedKey;
        protocol.ItemsSource = names.Select(p => p == "ssh" ? "SSH terminal" : $"Web browser ({p.ToUpperInvariant()})").ToArray();
        protocol.SelectedIndex = Math.Max(0, names.IndexOf(page.SelectedProtocol));
        protocol.SelectionChanged += (_, _) => SelectProtocol();
        SelectProtocol();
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
        (ssh ? address : username).ClearError();
        connect.IsEnabled = !ssh || key.SelectedIndex >= 0;
    }

    private void Connect(Action<PortalRequest> submit)
    {
        if (ActiveField.Validate()) submit(new("connect", ActiveField.Text, key.SelectedIndex, Selected));
    }
}

internal sealed class FormField
{
    private readonly TextBox editor;
    private readonly Func<string?, string?> validate;
    internal string? Text => editor.Text;

    internal FormField(TextBox editor, string? text, Func<string?, string?> validate)
    {
        this.editor = editor;
        this.validate = validate;
        editor.Text = text;
        editor.TextChanging += (_, _) =>
        {
            if (DataValidationErrors.GetHasErrors(editor) && validate(editor.Text) is null) ClearError();
        };
    }

    internal void ClearError()
    {
        DataValidationErrors.ClearErrors(editor);
        ToolTip.SetTip(editor, null);
        AutomationProperties.SetHelpText(editor, null);
    }

    internal bool Validate()
    {
        var error = validate(editor.Text);
        if (error is null) return true;
        DataValidationErrors.SetErrors(editor, [error]);
        ToolTip.SetTip(editor, error);
        AutomationProperties.SetHelpText(editor, error);
        editor.Focus();
        return false;
    }
}

internal static class KeyManager
{
    internal static ScrollViewer Create(PortalPage page, Action<PortalRequest> submit, Action<string> fail)
    {
        var root = Ui.Load<ScrollViewer>("Views/KeyManager");
        root.GetControl<ItemsControl>("Keys").ItemsSource = page.Keys;
        root.GetControl<ItemsControl>("Hosts").ItemsSource = page.Hosts;
        root.GetControl<StackPanel>("Trusted").IsVisible = page.Hosts.Length > 0;
        var source = root.GetControl<ComboBox>("Source");
        source.ItemsSource = page.Imports.Select(name => $"Link provisioned key: {name}").Prepend("Generate RSA-3072").ToArray();
        source.SelectedIndex = SelectedSource(page);
        BindAdd(root, source, page, submit, fail);
        root.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is Button button) RowAction(page, button, submit);
        });
        return root;
    }

    private static int SelectedSource(PortalPage page)
    {
        if (string.IsNullOrEmpty(page.SelectedImport)) return 0;
        var index = Array.IndexOf(page.Imports, page.SelectedImport);
        // A missing import must not turn the next attempt into a key generation request.
        return index < 0 ? -1 : index + 1;
    }

    private static void BindAdd(ScrollViewer root, ComboBox source, PortalPage page, Action<PortalRequest> submit, Action<string> fail)
    {
        var label = root.GetControl<TextBox>("Label");
        var field = KeyName(label, page, fail);
        var add = root.GetControl<Button>("Add");
        void Update() => add.IsEnabled = source.SelectedIndex >= 0 && !string.IsNullOrWhiteSpace(field.Text);
        label.TextChanging += (_, _) => Update();
        source.SelectionChanged += (_, _) => Update();
        Update();
        Portal.BindSubmit(root, add, () =>
        {
            if (field.Validate()) submit(new("add", field.Text, source.SelectedIndex - 1));
        });
    }

    private static FormField KeyName(TextBox label, PortalPage page, Action<string> fail)
    {
        var field = new FormField(label, page.KeyLabel, value => PortalFields.NameError(value) ?? Duplicate(page, value));
        if (page.Error is { } error && (page.KeyLabel is null || field.Validate())) fail(error);
        return field;
    }

    private static string? Duplicate(PortalPage page, string? value) =>
        page.Keys.Any(key => key.Label == value) ? PortalFields.DuplicateKeyName : null;

    private static void RowAction(PortalPage page, Button button, Action<PortalRequest> submit)
    {
        if (button is { Name: "Copy" or "Revoke", DataContext: PortalKey key })
            submit(new(button.Name == "Copy" ? "copy" : "revoke", Index: Array.IndexOf(page.Keys, key)));
        else if (button is { Name: "Forget", DataContext: PortalHost pin })
            submit(new("forget", Index: Array.IndexOf(page.Hosts, pin)));
    }
}
