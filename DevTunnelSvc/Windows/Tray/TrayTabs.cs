using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.Platform;

internal sealed class TrayTabs
{
    private readonly TabStrip tabs;
    private readonly Grid pages;
    private readonly Button dismiss;
    private readonly Window window;
    private readonly Button fullscreen;
    private WindowState restore;
    internal bool HasViewers => pages.Children.Count != 0;

    internal Action<Task> Track { get; }
    internal ViewerClipboard? Clipboard => window.Clipboard is { } clipboard
        ? new(clipboard.SetTextAsync, clipboard.TryGetTextAsync) : null;

    internal TrayTabs(Window window, Action<Task> track)
    {
        this.window = window;
        Track = track;
        tabs = window.GetControl<TabStrip>("Tabs");
        pages = window.GetControl<Grid>("ViewerPages");
        dismiss = window.GetControl<Button>("Dismiss");
        fullscreen = window.GetControl<Button>("Fullscreen");
        fullscreen.Click += (_, _) => ToggleFullscreen();
        // Restore the pre-fullscreen state before TrayPlacement saves the window.
        window.Closing += (_, _) => ExitFullscreen();
        window.Closed += (_, _) => pages.Children.Clear();
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty) UpdateFullscreenButton();
        };
        tabs.SelectionChanged += (_, _) => SelectPage();
    }

    private void ToggleFullscreen()
    {
        if (window.WindowState == WindowState.FullScreen) ExitFullscreen();
        else
        {
            restore = window.WindowState;
            window.WindowState = WindowState.FullScreen;
        }
    }

    private void ExitFullscreen()
    {
        if (window.WindowState == WindowState.FullScreen) window.WindowState = restore;
    }

    private void UpdateFullscreenButton()
    {
        var expanded = window.WindowState == WindowState.FullScreen;
        var label = expanded ? "Exit full screen" : "Full screen";
        ToolTip.SetTip(fullscreen, label);
        AutomationProperties.SetName(fullscreen, label);
        window.GetControl<TextBlock>("FullscreenIcon").Text = expanded ? "\uE73F" : "\uE740";
    }

    private void SelectPage()
    {
        // Detaching a NativeWebView destroys its adapter and its single-use viewer session.
        // Keep all pages mounted until the individual tab or the tray is closed.
        var active = (tabs.SelectedItem as TabStripItem)?.Tag as Control;
        if (active is null) ExitFullscreen();
        pages.IsVisible = active is not null;
        foreach (var page in pages.Children) page.IsVisible = page == active;
    }

    internal void Add(string title, Control page)
    {
        var tab = Ui.Load<TabStripItem>("Tray/TrayViewerTab");
        tab.Tag = page;
        tab.GetControl<TextBlock>("Caption").Text = title;
        AutomationProperties.SetName(tab, title);
        ToolTip.SetTip(tab, title);
        var close = tab.GetControl<Button>("CloseTab");
        var label = $"Close {title}";
        AutomationProperties.SetName(close, label);
        ToolTip.SetTip(close, label);
        close.Click += (_, _) => Close(tab, page);
        try
        {
            pages.Children.Add(page);
            tabs.Items.Add(tab);
            tabs.SelectedItem = tab;
            dismiss.Content = "Hide";
        }
        catch
        {
            Close(tab, page);
            throw;
        }
    }

    private void Close(TabStripItem tab, Control page)
    {
        if (tab.IsSelected) tabs.SelectedIndex = Neighbor();
        tabs.Items.Remove(tab);
        pages.Children.Remove(page);
        if (!HasViewers) dismiss.Content = "Close";
    }

    private int Neighbor()
    {
        if (pages.Children.Count == 1) return 0;
        var next = tabs.SelectedIndex + 1;
        return next < tabs.ItemCount ? next : tabs.SelectedIndex - 1;
    }
}
