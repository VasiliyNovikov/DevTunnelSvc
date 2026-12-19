using System.Drawing;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.Platform;

internal sealed partial class TrayFlyout : IDisposable
{
    private readonly Border anchor = new();
    private readonly Window window;
    internal ContextMenu Menu { get; } = Ui.Load<ContextMenu>("Tray/TrayMenu");
    internal ContextMenu? Current { get; private set; }
    internal nint Handle => TrayWindowHost.Handle(window);

    [LibraryImport("user32.dll")]
    private static partial int SetForegroundWindow(nint hwnd);

    internal TrayFlyout()
    {
        window = new Window
        {
            Content = anchor,
            Title = TrayUpdateToast.WindowTitle(Environment.ProcessId),
            WindowDecorations = WindowDecorations.None,
            ShowInTaskbar = false,
            Width = 1,
            Height = 1
        };
        anchor.ContextMenu = Menu;
        Menu.Closed += (_, _) =>
        {
            Current = null;
            window.Hide();
        };
    }

    internal void Show(Point point)
    {
        if (Current is not null) return;
        Current = Menu;
        window.Position = new(point.X, point.Y);
        window.Show();
        _ = SetForegroundWindow(Handle);
        Menu.Open(anchor);
    }

    internal void Dismiss() => Current?.Close();

    public void Dispose()
    {
        Dismiss();
        window.Close();
    }
}
