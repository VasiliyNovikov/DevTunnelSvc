using Avalonia;
using Avalonia.Controls;

namespace DevTunnelSvc.Platform;

internal sealed class TrayPlacement(TrayLayoutFile file, Window window)
{
    private const double InitialSplit = 0.68;
    private TrayLayout? normal;

    internal void Attach()
    {
        var rows = window.GetControl<Grid>("Panels").RowDefinitions;
        var cloud = rows[0];
        var local = rows[2];
        cloud.MinHeight = local.MinHeight = 128;
        var previous = file.Read();
        var fraction = previous?.Split ?? InitialSplit;
        cloud.Height = new(fraction, GridUnitType.Star);
        local.Height = new(1 - fraction, GridUnitType.Star);
        if (previous is not null) Restore(previous);
        normal = previous;
        void Save(object? sender, EventArgs e)
        {
            if (normal is null) return;
            var total = cloud.ActualHeight + local.ActualHeight;
            if (total > 0) fraction = cloud.ActualHeight / total;
            var current = normal with { Maximized = window.WindowState == WindowState.Maximized, Split = fraction };
            if (current == previous) return;
            file.Save(current);
            previous = current;
        }
        window.Opened += RememberBounds;
        window.PositionChanged += RememberBounds;
        window.Resized += RememberBounds;
        window.Deactivated += Save;
        window.Closing += Save;
    }

    private void RememberBounds(object? sender, EventArgs e)
    {
        if (window.WindowState != WindowState.Normal || !window.IsVisible) return;
        var size = PixelSize.FromSize(TrayWindowHost.FrameSize(window), window.RenderScaling);
        if (size is { Width: > 0, Height: > 0 })
            normal = new(window.Position.X, window.Position.Y, size.Width, size.Height, Maximized: false, Split: InitialSplit);
    }

    private void Restore(TrayLayout saved)
    {
        var screen = window.Screens.ScreenFromBounds(new(saved.X, saved.Y, saved.Width, saved.Height)) ?? window.Screens.Primary;
        if (screen is null) return;
        var area = screen.WorkingArea;
        var display = screen.Bounds;
        var fitted = saved.Fit(display, new(area.X - display.X, area.Y - display.Y, area.Width, area.Height));
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Position = fitted.Position;
        var client = TrayWindowHost.ClientArea(window, fitted.Size, screen.Scaling);
        window.Width = client.Width;
        window.Height = client.Height;
        if (saved.Maximized) window.WindowState = WindowState.Maximized;
    }
}
