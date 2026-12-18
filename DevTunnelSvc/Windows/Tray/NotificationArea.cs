using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using DevTunnelSvc.Updates;
using Microsoft.UI.Dispatching;

namespace DevTunnelSvc.Platform;

internal sealed partial class NotificationArea : IDisposable
{
    private delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    private readonly SubclassProc procedure;
    private readonly ShellIconData shell;
    private readonly Icon artwork;
    private readonly SynchronizationContext thread;
    private readonly Func<ShellIconData, string, string, bool> tryShowToast;
    private readonly CancellationToken shutdown;
    private readonly DispatcherQueueTimer clickTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
    private Point? pendingMenu;
    private readonly uint taskbarCreated = RegisterMessage("TaskbarCreated");
    private bool shown, disposed;
    internal uint CallbackMessage { get; } = RegisterMessage("DevTunnelSvc.NotificationArea");
    internal TrayFlyout Flyout { get; }
    internal event Action<Point>? MenuRequested;
    internal event Action? ManageRequested;

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    private static partial uint GetDoubleClickTime();

    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial uint RegisterWindowMessage(string name);

    [LibraryImport("comctl32.dll")]
    private static partial int SetWindowSubclass(nint hwnd, SubclassProc procedure, nuint id, nuint data);

    [LibraryImport("comctl32.dll")]
    private static partial int RemoveWindowSubclass(nint hwnd, SubclassProc procedure, nuint id);

    [LibraryImport("comctl32.dll")]
    private static partial nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);

    internal NotificationArea(TrayFlyout flyout, string name, Func<ShellIconData, string, string, bool> tryShowToast, CancellationToken ct)
    {
        Flyout = flyout;
        this.tryShowToast = tryShowToast;
        shutdown = ct;
        thread = SynchronizationContext.Current ?? throw new InvalidOperationException("The tray requires a UI dispatcher.");
        clickTimer.Interval = TimeSpan.FromMilliseconds(GetDoubleClickTime());
        clickTimer.IsRepeating = false;
        clickTimer.Tick += OnClickTimeout;
        procedure = ReceiveMessage;
        artwork = TrayWindowHost.LoadIcon(GetSystemMetrics(49)); // SM_CXSMICON
        try
        {
            shell = ShellIconData.Create(flyout.Handle, CallbackMessage, artwork.Handle, name);
            if (SetWindowSubclass(flyout.Handle, procedure, 0, 0) == 0)
                throw new InvalidOperationException("Could not receive notification-area messages.");
        }
        catch { artwork.Dispose(); throw; }
    }

    internal static uint RegisterMessage(string name)
    {
        var message = RegisterWindowMessage(name);
        return message != 0 ? message : throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    private nint ReceiveMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == TrayUpdateToast.Message)
            return TryNotifyUpToDate() ? 1 : 0;
        if (message == CallbackMessage)
        {
            HandleIconNotification(unchecked((ushort)lParam), wParam);
            return 0;
        }
        return ForwardWindowMessage(hwnd, message, wParam, lParam);
    }

    private nint ForwardWindowMessage(nint hwnd, uint message, nuint wParam, nint lParam)
    {
        if (message == taskbarCreated && shown) Post(shell.Register);
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private void HandleIconNotification(ushort notification, nuint position)
    {
        const ushort doubleClick = 0x0203, rightButtonUp = 0x0205, contextMenu = 0x007B, select = 0x0400, keySelect = 0x0401;
        if (notification == doubleClick) { Post(OpenManage); return; }
        if (notification is not (rightButtonUp or contextMenu or select or keySelect)) return;
        var point = new Point(unchecked((short)position), unchecked((short)(position >> 16)));
        Post(() => RequestMenu(point, defer: notification == select));
    }

    private void RequestMenu(Point point, bool defer)
    {
        if (defer)
        {
            if (clickTimer.IsRunning) return;
            pendingMenu = point;
            clickTimer.Start();
            return;
        }
        clickTimer.Stop();
        pendingMenu = null;
        MenuRequested?.Invoke(point);
    }

    private void OpenManage()
    {
        // Explorer can send NIN_SELECT on both sides of WM_LBUTTONDBLCLK.
        pendingMenu = null;
        clickTimer.Start();
        ManageRequested?.Invoke();
    }

    private void OnClickTimeout(DispatcherQueueTimer sender, object args)
    {
        if (IsActive && pendingMenu is { } point) MenuRequested?.Invoke(point);
        pendingMenu = null;
    }

    private bool IsActive => !disposed && !shutdown.IsCancellationRequested;

    private void Post(Action action) => thread.Post(_ => { if (IsActive) action(); }, null);

    private bool TryNotifyUpToDate() => IsActive && tryShowToast(shell, TrayUpdate.Caption, ReleaseUpdate.UpToDate(CliApplication.Version));

    internal void NotifyUpToDate()
    {
        if (!TryNotifyUpToDate()) throw new InvalidOperationException("Could not show the tray update notification.");
    }

    internal void Show()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (shown) return;
        shell.Register();
        shown = true;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        clickTimer.Stop();
        clickTimer.Tick -= OnClickTimeout;
        if (shown) shell.Remove();
        try
        {
            if (RemoveWindowSubclass(Flyout.Handle, procedure, 0) == 0)
                throw new InvalidOperationException("Could not detach the notification-area callback.");
        }
        finally { artwork.Dispose(); }
    }
}
