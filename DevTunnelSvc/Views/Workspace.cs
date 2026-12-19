using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Themes.Fluent;

namespace DevTunnelSvc.Views;

internal sealed record PortChoice(string Tunnel, int Number, string Label, bool Enabled, bool ShowViewer, string? Traffic = null)
{
    public string ViewerLabel => $"View {Tunnel}:{Number}";
}

internal sealed record TunnelRow(string Name, string Status, string Details, bool Online, bool CanHost, bool CanDelete, PortChoice[] Ports)
{
    public string HostLabel => $"Host a port on {Name}";
}

internal static class Ui
{
    internal static AppBuilder Build() => AppBuilder.Configure<Application>().WithInterFont().AfterSetup(builder =>
    {
        var app = builder.Instance!;
        app.Styles.Add(new FluentTheme());
        app.Resources.MergedDictionaries.Add(Load<ResourceDictionary>("Views/Palette"));
    });

    internal static T Load<T>(string name) where T : class =>
        (T)AvaloniaXamlLoader.Load(new Uri($"avares://{typeof(Ui).Assembly.GetName().Name}/{name}.axaml"));
}

internal sealed class Workspace
{
    internal UserControl Root { get; } = Ui.Load<UserControl>("Views/Workspace");
    internal Button Servers => Root.GetControl<Button>("Servers");
    internal Button Reload => Root.GetControl<Button>("Reload");
    internal Button CreateTunnel => Root.GetControl<Button>("CreateTunnel");
    internal ItemsControl Tunnels => Root.GetControl<ItemsControl>("Tunnels");
    internal event Action<PortChoice>? Connect;
    internal event Action<PortChoice>? View;
    internal event Action<string>? Host;
    internal event Action<string>? Delete;

    internal Workspace()
    {
        Root.SizeChanged += (_, e) => Root.Classes.Set("compact", e.NewSize.Width < 460);
        Tunnels.AddHandler(Button.ClickEvent, OnClick);
    }

    internal void ShowRows(TunnelRow[] rows, string empty, string? error = null)
    {
        Tunnels.ItemsSource = rows;
        var message = Root.GetControl<TextBlock>("Empty");
        message.IsVisible = rows.Length == 0;
        message.Text = empty;
        var warning = Root.GetControl<SelectableTextBlock>("Warning");
        warning.Text = error;
        warning.IsVisible = !string.IsNullOrEmpty(error);
        Root.GetControl<TextBlock>("Summary").Text = $"{rows.Count(row => row.Online)} online   /   {rows.Length} total";
    }

    private void OnClick(object? sender, RoutedEventArgs e)
    {
        switch (e.Source)
        {
            case Button { Name: "Port", DataContext: PortChoice port }: Connect?.Invoke(port); break;
            case Button { Name: "View", DataContext: PortChoice port }: View?.Invoke(port); break;
            case Button { Name: "Host", DataContext: TunnelRow row }: Host?.Invoke(row.Name); break;
            case Button { Name: "Delete", DataContext: TunnelRow row }: Delete?.Invoke(row.Name); break;
        }
    }
}
