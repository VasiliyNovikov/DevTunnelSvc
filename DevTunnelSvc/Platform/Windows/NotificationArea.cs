using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;

namespace DevTunnelSvc.Platform;

internal sealed partial class NotificationArea : IDisposable
{
    private delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    private readonly SubclassProc procedure;
    private readonly ShellIconData shell;
    private readonly Icon artwork;
    private readonly SynchronizationContext thread;
    private readonly Func<MenuFlyout> menu;
    private readonly CancellationToken shutdown;
    private readonly uint taskbarCreated = RegisterMessage("TaskbarCreated");
    private bool shown, disposed;
    internal uint CallbackMessage { get; } = RegisterMessage("DevTunnelSvc.NotificationArea");
    internal TrayFlyout Flyout { get; }

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial uint RegisterWindowMessage(string name);

    [LibraryImport("comctl32.dll")]
    private static partial int SetWindowSubclass(nint hwnd, SubclassProc procedure, nuint id, nuint data);

    [LibraryImport("comctl32.dll")]
    private static partial int RemoveWindowSubclass(nint hwnd, SubclassProc procedure, nuint id);

    [LibraryImport("comctl32.dll")]
    private static partial nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);

    internal NotificationArea(TrayFlyout flyout, string name, Func<MenuFlyout> menu, CancellationToken ct)
    {
        Flyout = flyout;
        this.menu = menu;
        shutdown = ct;
        thread = SynchronizationContext.Current ?? throw new InvalidOperationException("The tray requires a UI dispatcher.");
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

    private static uint RegisterMessage(string name)
    {
        var message = RegisterWindowMessage(name);
        return message != 0 ? message : throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    private nint ReceiveMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == CallbackMessage)
        {
            HandleIconNotification(unchecked((ushort)lParam), wParam);
            return 0;
        }
        if (message == taskbarCreated && shown) Post(shell.Register);
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private void HandleIconNotification(ushort notification, nuint position)
    {
        const ushort rightButtonUp = 0x0205, contextMenu = 0x007B, select = 0x0400, keySelect = 0x0401;
        if (notification is not (rightButtonUp or contextMenu or select or keySelect)) return;
        var point = new Point(unchecked((short)position), unchecked((short)(position >> 16)));
        Post(() => Flyout.Show(point, menu));
    }

    private void Post(Action action) => thread.Post(_ => { if (!disposed && !shutdown.IsCancellationRequested) action(); }, null);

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
        if (shown) shell.Remove();
        try
        {
            if (RemoveWindowSubclass(Flyout.Handle, procedure, 0) == 0)
                throw new InvalidOperationException("Could not detach the notification-area callback.");
        }
        finally { artwork.Dispose(); }
    }
}
