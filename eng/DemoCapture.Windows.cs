using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using DevTunnelSvc.Platform;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

internal static partial class DemoCapture
{
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int GetWindowRect(nint window, out NativeRect bounds);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int PrintWindow(nint window, nint dc, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    private static partial int PostMessage(nint hwnd, uint message, nuint wParam, nint lParam);

    internal static async Task SaveAsync(Window window, string output)
    {
        // Include this window's real DWM caption; never copy pixels from the desktop.
        await SettleAsync();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (GetWindowRect(hwnd, out var rect) == 0) throw new Win32Exception();
        using var bitmap = new Bitmap(rect.Right - rect.Left, rect.Bottom - rect.Top, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var dc = graphics.GetHdc();
            try { if (PrintWindow(hwnd, dc, 2) == 0) throw new Win32Exception(); }
            finally { graphics.ReleaseHdc(dc); }
        }
        bitmap.Save(output, ImageFormat.Png);
        Console.WriteLine($"Captured {bitmap.Width}x{bitmap.Height}: {output}");
    }

    internal static async Task SaveTrayAsync(NotificationArea tray, Window window, string output)
    {
        var corner = window.AppWindow.Position;
        ActivateTray(tray, corner.X + 280, corner.Y + 350, keyboard: false);
        try
        {
            var presenter = await PresenterAsync(tray.Flyout);
            await SettleAsync();
            var target = Path.ChangeExtension(Path.GetFullPath(output), "tray.png");
            await SaveVisualAsync(presenter, target);
            Console.WriteLine($"Captured notification-area menu: {target}");
        }
        finally { tray.Flyout.Dismiss(); }
    }

    internal static void ActivateTray(NotificationArea tray, int x, int y, bool keyboard)
    {
        const int rightButtonUp = 0x0205, keySelect = 0x0401;
        var point = (uint)((ushort)x | ((ushort)y << 16));
        Notify(tray, point, keyboard ? keySelect : rightButtonUp);
    }

    internal static void DoubleClick(NotificationArea tray)
    {
        const int select = 0x0400, doubleClick = 0x0203;
        Notify(tray, 0, select);
        Notify(tray, 0, doubleClick);
        Notify(tray, 0, select);
    }

    private static void Notify(NotificationArea tray, uint point, int notification)
    {
        if (PostMessage(tray.Flyout.Handle, tray.CallbackMessage, point, notification) == 0)
            throw new Win32Exception();
    }

    internal static async Task<MenuFlyoutPresenter> PresenterAsync(TrayFlyout flyout)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!limit.IsCancellationRequested)
        {
            if (flyout.Current is { IsOpen: true } menu)
                for (DependencyObject? node = menu.Items[0]; node is not null; node = VisualTreeHelper.GetParent(node))
                    if (node is MenuFlyoutPresenter { IsLoaded: true, ActualWidth: > 1, ActualHeight: > 1 } presenter) return presenter;
            await Task.Delay(20);
        }
        throw new TimeoutException($"The tray menu had no visible presenter (open: {flyout.Current?.IsOpen}, items: {flyout.Current?.Items.Count}).");
    }

    private static async Task SettleAsync()
    {
        await CompositionTarget.GetCompositorForCurrentThread().RequestCommitAsync();
        await Task.Delay(500); // Capture the final frame, not list or popup entrance animations.
    }

    private static async Task SaveVisualAsync(UIElement visual, string path)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(visual);
        var buffer = await bitmap.GetPixelsAsync();
        using var reader = DataReader.FromBuffer(buffer);
        var pixels = new byte[reader.UnconsumedBufferLength];
        reader.ReadBytes(pixels);
        using var file = File.Create(path);
        using var stream = file.AsRandomAccessStream();
        var png = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        png.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await png.FlushAsync();
    }
}
