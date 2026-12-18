using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;

namespace DevTunnelSvc.Platform;

internal static partial class TrayWindowHost
{
    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, int attribute, in int value, int size);

    internal static Icon LoadIcon(int pixels) => Icon.ExtractIcon(ServiceLifetime.ApplicationExecutable(), 0, pixels)
        ?? throw new InvalidOperationException("Could not load the embedded DevTunnelSvc icon.");

    internal static void Prepare(Window window, int width, int height, bool resizable)
    {
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window)) / 96d;
        var app = window.AppWindow;
        var display = DisplayArea.GetFromWindowId(app.Id, DisplayAreaFallback.Primary);
        var area = display.WorkArea;
        var w = Math.Min(area.Width, (int)Math.Round(width * scale));
        var h = Math.Min(area.Height, (int)Math.Round(height * scale));
        app.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h), display);
        var presenter = (OverlappedPresenter)app.Presenter;
        presenter.IsResizable = presenter.IsMaximizable = resizable;
        presenter.IsMinimizable = false;
        if (resizable)
        {
            presenter.PreferredMinimumWidth = Math.Min(area.Width, (int)(600 * scale));
            presenter.PreferredMinimumHeight = Math.Min(area.Height, (int)(440 * scale));
        }
        app.IsShownInSwitchers = false;
        FollowCaptionTheme(window);
        var icon = LoadIcon((int)Math.Round(16 * scale));
        window.Closed += (_, _) => icon.Dispose();
        app.SetIcon(Win32Interop.GetIconIdFromIcon(icon.Handle));
    }

    private static void FollowCaptionTheme(Window window)
    {
        var root = (FrameworkElement)window.Content;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var settings = ThemeSettings.CreateForWindowId(window.AppWindow.Id);
        var queue = window.DispatcherQueue;
        var closed = false;
        void Apply()
        {
            if (closed) return;
            var dark = !settings.HighContrast && root.ActualTheme == ElementTheme.Dark ? 1 : 0;
            const int immersiveDarkMode = 20;
            _ = CheckCaptionResult(DwmSetWindowAttribute(hwnd, immersiveDarkMode, in dark, sizeof(int)));
        }
        void OnTheme(FrameworkElement sender, object args) => Apply();
        void OnContrast(ThemeSettings sender, object args) => queue.TryEnqueue(Apply);
        root.ActualThemeChanged += OnTheme;
        settings.Changed += OnContrast;
        window.Closed += (_, _) => { closed = true; settings.Changed -= OnContrast; root.ActualThemeChanged -= OnTheme; };
        Apply();
    }

    internal static bool CheckCaptionResult(int hr)
    {
        const int noCompositor = unchecked((int)0x80263001), invalidAttribute = unchecked((int)0x80070057);
        if (hr == noCompositor || (hr == invalidAttribute && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))) return false;
        Marshal.ThrowExceptionForHR(hr);
        return true;
    }

    internal static void Present(Window window)
    {
        if (window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } minimized)
            minimized.Restore();
        window.Activate();
    }

    internal static void SetArtwork(Microsoft.UI.Xaml.Controls.Image image)
    {
        var pixels = (int)Math.Round(image.Width * image.XamlRoot.RasterizationScale);
        if (image.Source is BitmapImage current && current.PixelWidth == pixels) return;
        using var icon = LoadIcon(pixels);
        using var bitmap = icon.ToBitmap();
        using var png = new MemoryStream();
        bitmap.Save(png, ImageFormat.Png);
        png.Position = 0;
        using var stream = png.AsRandomAccessStream();
        var source = new BitmapImage();
        source.SetSource(stream);
        image.Source = source;
    }
}
