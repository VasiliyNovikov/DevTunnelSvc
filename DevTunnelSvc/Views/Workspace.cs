using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent2;

namespace DevTunnelSvc.Views;

internal sealed record PortChoice(string Tunnel, int Number, string Label, bool Enabled, bool ShowViewer, string? Traffic = null)
    : INotifyPropertyChanged
{
    public string ViewerLabel => $"View {Tunnel}:{Number}";
    public string? Traffic { get; private set; } = Traffic;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal bool SameLink(PortChoice next) => (Tunnel, Number, Label, Enabled, ShowViewer) ==
        (next.Tunnel, next.Number, next.Label, next.Enabled, next.ShowViewer);

    internal void ShowTraffic(string? traffic)
    {
        if (Traffic == traffic) return;
        Traffic = traffic;
        PropertyChanged?.Invoke(this, new(nameof(Traffic)));
    }
}

internal sealed record TunnelRow(string Name, string Status, string Details, bool Online, bool CanHost, bool CanDelete, PortChoice[] Ports,
    string? Clients = null, string? Expires = null, string? Traffic = null, string[]? Commands = null) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Details { get; private set; } = Details;
    public string? Clients { get; private set; } = Clients;
    public string? Traffic { get; private set; } = Traffic;
    public bool HasCommands => Commands is { Length: > 0 };
    public bool CommandsExpanded { get; set; }
    public string HostLabel => $"Host a port on {Name}";
    public string DeleteLabel => $"Delete tunnel {Name}";
    public string State => !Online && Ports.Length > 0 ? $"{Status} - last known ports" : Status;

    internal bool SameControls(TunnelRow next) =>
        (Name, Status, Online, CanHost, CanDelete, Expires) == (next.Name, next.Status, next.Online, next.CanHost, next.CanDelete, next.Expires) &&
        (Commands ?? []).SequenceEqual(next.Commands ?? []) &&
        Ports.Length == next.Ports.Length && Ports.Zip(next.Ports).All(pair => pair.First.SameLink(pair.Second));

    internal void ShowCounts(TunnelRow next)
    {
        foreach (var (port, update) in Ports.Zip(next.Ports)) port.ShowTraffic(update.Traffic);
        if ((Details, Clients, Traffic) == (next.Details, next.Clients, next.Traffic)) return;
        (Details, Clients, Traffic) = (next.Details, next.Clients, next.Traffic);
        PropertyChanged?.Invoke(this, new(nameof(Details)));
        PropertyChanged?.Invoke(this, new(nameof(Clients)));
        PropertyChanged?.Invoke(this, new(nameof(Traffic)));
    }
}

internal static class Ui
{
    internal static AppBuilder Build() => AppBuilder.Configure<WorkspaceApplication>();

    private sealed class WorkspaceApplication : Application
    {
        public override void Initialize()
        {
            // The browser creates its root and popup overlay before AfterSetup runs.
            Styles.Add(new Fluent2Theme());
            Styles.Add(Load<Styles>("Views/WorkspaceStyles"));
        }
    }

    internal static T Load<T>(string name) where T : class
    {
        var resource = (T)AvaloniaXamlLoader.Load(new Uri($"avares://{typeof(Ui).Assembly.GetName().Name}/{name}.axaml"));
        // Align static UI text to device pixels without assuming an RGB subpixel layout.
        if (resource is Control root)
        {
            root.UseLayoutRounding = true;
            TextOptions.SetTextOptions(root, new()
            {
                TextRenderingMode = TextRenderingMode.Antialias,
                TextHintingMode = TextHintingMode.Strong,
                BaselinePixelAlignment = BaselinePixelAlignment.Aligned
            });
        }
        return resource;
    }
}

internal sealed class Workspace
{
    internal UserControl Root { get; } = Ui.Load<UserControl>("Views/Workspace");
    internal Button Reload => Root.GetControl<Button>("Reload");
    internal Button CreateTunnel => Root.GetControl<Button>("CreateTunnel");
    internal ItemsControl Tunnels => Root.GetControl<ItemsControl>("Tunnels");
    internal event Action<PortChoice>? Connect;
    internal event Action<PortChoice>? View;
    internal event Action<string>? Host;
    internal event Action<string>? Delete;

    internal Workspace(bool desktop)
    {
        Root.DataContext = this;
        Root.Classes.Set("desktop", desktop);
        Root.SizeChanged += (_, e) =>
        {
            Root.Classes.Set("table", e.NewSize.Width >= 800);
            Root.Classes.Set("compact", e.NewSize.Width < 560);
        };
    }

    internal void ShowRows(TunnelRow[] rows, string empty, string? error = null)
    {
        // Replacing the controls on every traffic poll discards keyboard focus and selected command text.
        if (Tunnels.ItemsSource is TunnelRow[] current && SameControls(current, rows))
        {
            foreach (var (row, update) in current.Zip(rows)) row.ShowCounts(update);
        }
        else Tunnels.ItemsSource = rows;
        var message = Root.GetControl<TextBlock>("Empty");
        message.IsVisible = rows.Length == 0;
        message.Text = empty;
        Root.GetControl<SelectableTextBlock>("Warning").Text = error;
        Root.GetControl<ScrollViewer>("Warnings").IsVisible = !string.IsNullOrEmpty(error);
        Root.GetControl<TextBlock>("Total").Text = $"({rows.Length})";
        Root.GetControl<TextBlock>("Summary").Text = $"{rows.Count(row => row.Online)} online";
    }

    private static bool SameControls(TunnelRow[] current, TunnelRow[] next) =>
        current.Length == next.Length && current.Zip(next).All(pair => pair.First.SameControls(pair.Second));

    public void ConnectPort(PortChoice port) => Connect?.Invoke(port);
    public void OpenViewer(PortChoice port) => View?.Invoke(port);
    public void HostTunnel(TunnelRow row) => Host?.Invoke(row.Name);
    public void DeleteTunnel(TunnelRow row) => Delete?.Invoke(row.Name);
}
