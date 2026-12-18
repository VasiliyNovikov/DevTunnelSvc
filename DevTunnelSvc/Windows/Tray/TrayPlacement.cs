using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace DevTunnelSvc.Platform;

internal sealed class TrayPlacement(TrayLayoutFile file, RowDefinition cloud, RowDefinition local)
{
    private double fraction = 0.5;

    internal void Attach(Window window, Thumb splitter)
    {
        var app = window.AppWindow;
        var presenter = (OverlappedPresenter)app.Presenter;
        var previous = file.Read();
        if (previous is not null) Restore(app, previous);
        var normal = Bounds(app);
        if (previous?.Maximized == true) presenter.Maximize();
        var maximized = previous?.Maximized == true;
        void Changed(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (presenter.State == OverlappedPresenterState.Restored) normal = Bounds(sender);
            maximized = presenter.State == OverlappedPresenterState.Maximized;
        }
        void Save()
        {
            var current = normal with { Maximized = maximized, Split = fraction };
            if (current == previous) return;
            file.Save(current);
            previous = current;
        }
        app.Changed += Changed;
        window.Activated += (_, e) => { if (e.WindowActivationState == WindowActivationState.Deactivated) Save(); };
        window.Closed += (_, _) => { app.Changed -= Changed; Save(); };
        splitter.DragDelta += (_, e) => Resize(e.VerticalChange);
        splitter.KeyDown += OnKey;
    }

    private TrayLayout Bounds(AppWindow app) => new(app.Position.X, app.Position.Y, app.Size.Width, app.Size.Height, Maximized: false, fraction);

    private void Restore(AppWindow app, TrayLayout saved)
    {
        var display = DisplayArea.GetFromRect(new(saved.X, saved.Y, saved.Width, saved.Height), DisplayAreaFallback.Nearest);
        app.MoveAndResize(saved.Fit(display.OuterBounds, display.WorkArea));
        SetSplit(saved.Split);
    }

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Up or VirtualKey.Down)) return;
        Resize(e.Key == VirtualKey.Up ? -20 : 20);
        e.Handled = true;
    }

    private void Resize(double delta)
    {
        var height = cloud.ActualHeight + local.ActualHeight;
        if (height <= cloud.MinHeight + local.MinHeight) return;
        SetSplit(Math.Clamp(cloud.ActualHeight + delta, cloud.MinHeight, height - local.MinHeight) / height);
    }

    private void SetSplit(double value)
    {
        fraction = value;
        cloud.Height = new GridLength(value, GridUnitType.Star);
        local.Height = new GridLength(1 - value, GridUnitType.Star);
    }
}
