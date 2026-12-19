using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Bitmap = Avalonia.Media.Imaging.Bitmap;

namespace DevTunnelSvc.Platform;

internal static partial class TrayWindowHost
{
    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, int attribute, in int value, int size);

    internal static nint Handle(Window window) => window.TryGetPlatformHandle()?.Handle
        ?? throw new InvalidOperationException("The desktop window is not available.");

    internal static Icon LoadIcon(int pixels) => Icon.ExtractIcon(ServiceLifetime.ApplicationExecutable(), 0, pixels)
        ?? throw new InvalidOperationException("Could not load the embedded DevTunnelSvc icon.");

    internal static void Prepare(Window window, int width, int height, bool resizable)
    {
        window.CanResize = window.CanMaximize = resizable;
        window.CanMinimize = window.ShowInTaskbar = false;
        var area = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
        var max = area is null ? new Avalonia.Size(width, height) : ClientArea(window, area.WorkingArea.Size, area.Scaling);
        window.Width = Math.Min(width, max.Width);
        window.Height = Math.Min(height, max.Height);
        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (resizable)
        {
            window.MinWidth = Math.Min(600, max.Width);
            window.MinHeight = Math.Min(440, max.Height);
        }
        using var icon = LoadIcon((int)Math.Round(16 * window.RenderScaling));
        using var bytes = new MemoryStream();
        icon.Save(bytes);
        bytes.Position = 0;
        window.Icon = new WindowIcon(bytes);
        FollowCaptionTheme(window);
    }

    internal static Avalonia.Size FrameSize(Window window) => window.FrameSize
        ?? throw new InvalidOperationException("The desktop window has no frame.");

    internal static Avalonia.Size ClientArea(Window window, PixelSize bounds, double scaling)
    {
        // Windows positions and saved bounds include the frame. Avalonia's Width and
        // Height describe only the client area, in device-independent units.
        var chrome = PixelSize.FromSize(FrameSize(window) - window.ClientSize, scaling);
        return new PixelSize(Math.Max(1, bounds.Width - chrome.Width), Math.Max(1, bounds.Height - chrome.Height)).ToSize(scaling);
    }

    private static void FollowCaptionTheme(Window window)
    {
        var settings = Application.Current!.PlatformSettings!;
        var closed = false;
        void Apply(object? sender, EventArgs args)
        {
            if (closed) return;
            var contrast = settings.GetColorValues().ContrastPreference == ColorContrastPreference.High;
            SetContrast(window, contrast);
            var dark = !contrast && window.ActualThemeVariant == ThemeVariant.Dark ? 1 : 0;
            const int immersiveDarkMode = 20;
            _ = CheckCaptionResult(DwmSetWindowAttribute(Handle(window), immersiveDarkMode, in dark, sizeof(int)));
        }
        void ContrastChanged(object? sender, PlatformColorValues args) => Dispatcher.UIThread.Post(() => Apply(window, EventArgs.Empty));
        window.Opened += Apply;
        window.ActualThemeVariantChanged += Apply;
        settings.ColorValuesChanged += ContrastChanged;
        window.Closed += (_, _) => { closed = true; settings.ColorValuesChanged -= ContrastChanged; };
    }

    private static void SetContrast(Window window, bool contrast)
    {
        void Set(string name, Color color)
        {
            if (contrast) window.Resources[name] = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromUInt32((uint)color.ToArgb()));
            else window.Resources.Remove(name);
        }
        Set("Paper", SystemColors.Window);
        Set("Panel", SystemColors.Window);
        Set("Edge", SystemColors.WindowText);
        Set("Live", SystemColors.HotTrack);
        Set("Accent", SystemColors.HighlightText);
        Set("Tint", SystemColors.Highlight);
        if (contrast) window.Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromUInt32((uint)SystemColors.WindowText.ToArgb()));
        else window.ClearValue(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty);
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
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        if (!window.IsVisible) window.Show();
        window.Activate();
    }

    internal static Bitmap Artwork(int pixels)
    {
        using var icon = LoadIcon(pixels);
        using var bitmap = icon.ToBitmap();
        using var png = new MemoryStream();
        bitmap.Save(png, ImageFormat.Png);
        png.Position = 0;
        return new Bitmap(png);
    }
}
