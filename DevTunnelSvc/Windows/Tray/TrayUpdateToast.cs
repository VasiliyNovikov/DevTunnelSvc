using System.Runtime.InteropServices;

namespace DevTunnelSvc.Platform;

internal static partial class TrayUpdateToast
{
    internal static uint Message { get; } = NotificationArea.RegisterMessage("DevTunnelSvc.UpdateCurrent");
    internal static string WindowTitle(int pid) => FormattableString.Invariant($"DevTunnelSvc tray ({pid})");

    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindow(nint className, string title);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static partial nint SendMessageTimeout(nint hwnd, uint message, nuint wParam, nint lParam, uint flags, uint timeout, out nuint result);

    // The updater may run from a private copy. Only the pinned service owns the registered tray icon.
    internal static void Request(int servicePid)
    {
        var hwnd = RequireServiceWindow(servicePid);
        const uint abortIfHung = 2;
        if (SendMessageTimeout(hwnd, Message, 0, 0, abortIfHung, 5000, out var delivered) == 0 || delivered == 0)
            throw new InvalidOperationException("Could not send the tray update notification.");
    }

    private static nint RequireServiceWindow(int servicePid)
    {
        var hwnd = FindWindow(0, WindowTitle(servicePid));
        if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out var pid) == 0 || pid != servicePid)
            throw new InvalidOperationException("The selected service's tray is no longer available.");
        return hwnd;
    }
}
