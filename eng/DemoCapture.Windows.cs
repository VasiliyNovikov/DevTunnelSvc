using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DevTunnelSvc.Platform;
using Bitmap = System.Drawing.Bitmap;

internal static partial class DemoCapture
{
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int PrintWindow(nint window, nint dc, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    private static partial int PostMessage(nint hwnd, uint message, nuint wParam, nint lParam);

    internal static async Task SaveManageAsync(Window window, NotificationArea icon, string output)
    {
        await SaveAsync(window, output);
        await SaveTrayAsync(icon, window, output);
        var tabs = window.GetControl<TabStrip>("Tabs");
        tabs.SelectedIndex = 1;
        await SaveAsync(window, Path.ChangeExtension(output, "servers.png"));
        tabs.SelectedIndex = 0;
    }

    internal static async Task SaveAsync(Window window, string output)
    {
        // Include this window's real DWM caption; never copy pixels from the desktop.
        await SettleAsync();
        var hwnd = TrayWindowHost.Handle(window);
        var rect = TrayFrame.Bounds(window);
        using var bitmap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var dc = graphics.GetHdc();
            try { if (PrintWindow(hwnd, dc, 2) == 0) throw new Win32Exception(); }
            finally { graphics.ReleaseHdc(dc); }
        }
        bitmap.Save(output, ImageFormat.Png);
        Console.WriteLine($"Captured {bitmap.Width}x{bitmap.Height}: {output}");
    }

    private static async Task SaveTrayAsync(NotificationArea tray, Window window, string output)
    {
        var corner = window.Position;
        ActivateTray(tray, corner.X + 280, corner.Y + 350, keyboard: false);
        try
        {
            var presenter = await PresenterAsync(tray.Flyout);
            await SettleAsync();
            var target = Path.ChangeExtension(Path.GetFullPath(output), "tray.png");
            using var bitmap = new RenderTargetBitmap(Avalonia.PixelSize.FromSize(presenter.Bounds.Size, 1));
            bitmap.Render(presenter);
            bitmap.Save(target, PngBitmapEncoderOptions.Default);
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

    internal static async Task<ContextMenu> PresenterAsync(TrayFlyout flyout)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!limit.IsCancellationRequested)
        {
            if (flyout.Current is { IsOpen: true, Bounds.Width: > 1, Bounds.Height: > 1 } menu) return menu;
            await Task.Delay(20);
        }
        throw new TimeoutException($"The tray menu had no visible presenter (open: {flyout.Current?.IsOpen}, items: {flyout.Current?.Items.Count}).");
    }

    private static async Task SettleAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await Task.Delay(500); // Capture the final frame, not list or popup entrance animations.
    }
}

internal static class DemoViewerCapture
{
    internal static async Task<Control> SaveViewerAsync(Window window, UserControl page, string output)
    {
        var native = page.GetControl<ContentControl>("Native");
        var web = (NativeWebView)page.GetControl<ContentControl>("Page").Content!;
        await DemoUI.WaitFor(() => native.IsEffectivelyVisible && native.Content is UserControl, "No native connection form.");
        var form = native.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "Protocol");
        var ssh = output.EndsWith(".terminal.png", StringComparison.Ordinal);
        var expected = ssh ? "SSH terminal" : "Web browser (HTTP)";
        DemoUI.Require(!web.IsEffectivelyVisible && Equals(form.SelectedItem, expected),
            "The viewer did not offer the expected protocol.");
        if (ssh) native.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "Username").Text = "demo";
        await DemoCapture.SaveAsync(window, Path.ChangeExtension(output, "connect.png"));
        var destroyed = false;
        web.AdapterDestroyed += (_, _) => destroyed = true;
        DemoUI.Invoke(native.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "Connect"));
        if (ssh)
        {
            await DemoUI.WaitFor(() => destroyed && native.GetVisualDescendants().OfType<Avalonia.Controls.Image>()
                .Any(image => image.Name == "Display" && image.Source is not null), "No native Ghostty display after sign-in.");
        }
        else await WaitForPageAsync(web, "document.body?.hasAttribute('data-ready') === true");
        await DemoCapture.SaveAsync(window, output);
        return ssh ? (UserControl)native.Content! : web;
    }

    private static async Task WaitForPageAsync(NativeWebView page, string ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        while (!timeout.IsCancellationRequested)
        {
            if (page.TryGetPlatformHandle() is not null &&
                await page.InvokeScript(ready).WaitAsync(timeout.Token) == "true") return;
            await Task.Delay(100, timeout.Token);
        }
        throw new TimeoutException("The loopback viewer did not render.");
    }
}
