using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

namespace DevTunnelSvc.Platform;

internal static partial class TrayFrame
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int GetWindowRect(nint window, out NativeRect bounds);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static partial uint GetWindowLong(nint window, int index);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int AdjustWindowRectExForDpi(ref NativeRect bounds, uint style, int menu, uint extendedStyle, uint dpi);

    internal static PixelRect Bounds(Window window)
    {
        if (GetWindowRect(TrayWindowHost.Handle(window), out var frame) == 0) throw new Win32Exception();
        return new(frame.Left, frame.Top, frame.Right - frame.Left, frame.Bottom - frame.Top);
    }

    internal static Size ClientArea(Window window, PixelSize bounds, double scaling)
    {
        // Measure the decorations at the destination DPI, even if the hidden window
        // was created on another monitor. Keep the saved outer frame in whole pixels.
        var hwnd = TrayWindowHost.Handle(window);
        const int style = -16, extended = -20;
        var chrome = new NativeRect();
        var dpi = (uint)Math.Round(scaling * 96);
        if (AdjustWindowRectExForDpi(ref chrome, Style(hwnd, style), 0, Style(hwnd, extended), dpi) == 0)
            throw new Win32Exception();
        return ClientSize(bounds, new(chrome.Right - chrome.Left, chrome.Bottom - chrome.Top), scaling);
    }

    private static uint Style(nint window, int index)
    {
        var value = GetWindowLong(window, index);
        if (value == 0 && Marshal.GetLastPInvokeError() != 0) throw new Win32Exception();
        return value;
    }

    internal static Size ClientSize(PixelSize bounds, PixelSize chrome, double scaling) =>
        new(Logical(Math.Max(1, bounds.Width - chrome.Width), scaling), Logical(Math.Max(1, bounds.Height - chrome.Height), scaling));

    private static double Logical(int pixels, double scaling)
    {
        // Avalonia.Win32 truncates Width * RenderScaling. Avoid losing a pixel
        // when the inverse conversion lands just below the original whole number.
        var logical = pixels / scaling;
        return logical * scaling < pixels ? Math.BitIncrement(logical) : logical;
    }
}
