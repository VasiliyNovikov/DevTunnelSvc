using System.Drawing;
using System.Runtime.InteropServices;
using H.NotifyIcon.Core;
using Microsoft.UI.Xaml.Controls;
using ShellIcon = H.NotifyIcon.Core.TrayIcon;

namespace DevTunnelSvc.Platform;

internal sealed partial class NotificationArea : IDisposable
{
    private readonly ShellIcon shell;
    private readonly Icon artwork;
    internal nint MessageHandle => shell.WindowHandle;
    internal TrayFlyout Flyout { get; } = new();

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    internal NotificationArea(string name, Func<MenuFlyout> menu, CancellationToken ct)
    {
        artwork = TrayWindowHost.LoadIcon(GetSystemMetrics(49)); // SM_CXSMICON
        shell = new(ShellIcon.CreateUniqueGuidForProcessPath(name)) { Icon = artwork.Handle, ToolTip = name };
        var thread = SynchronizationContext.Current ?? throw new InvalidOperationException("The tray requires a UI dispatcher.");
        SubscribeActivation(thread, menu, ct);
        shell.MessageWindow.TaskbarCreated += (_, _) => thread.Post(_ =>
        {
            if (ct.IsCancellationRequested) return;
            shell.TryRemove();
            shell.Create();
        }, null);
    }

    private void SubscribeActivation(SynchronizationContext thread, Func<MenuFlyout> menu, CancellationToken ct)
    {
        void Open(Point point) => thread.Post(_ => { if (!ct.IsCancellationRequested) Flyout.Show(point, menu); }, null);
        shell.MessageWindow.MouseEventReceived += (_, e) =>
        {
            if (e.MouseEvent == MouseEvent.IconRightMouseUp) Open(e.Point);
        };
        shell.MessageWindow.KeyboardEventReceived += (_, e) =>
        {
            if (e.KeyboardEvent is KeyboardEvent.ContextMenu or KeyboardEvent.KeySelect or KeyboardEvent.Select) Open(e.Point);
        };
    }

    internal void Show() => shell.Create();

    public void Dispose()
    {
        Flyout.Dispose();
        shell.Dispose();
        artwork.Dispose();
    }
}
