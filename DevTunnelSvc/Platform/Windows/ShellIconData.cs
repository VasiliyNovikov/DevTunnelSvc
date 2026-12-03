using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace DevTunnelSvc.Platform;

// NOTIFYICONDATAW: keep the field order and fixed buffer sizes in sync with the Shell ABI.
[StructLayout(LayoutKind.Sequential)]
internal unsafe partial struct ShellIconData
{
    private enum Operation : uint { Add = 0, Modify = 1, Delete = 2, SetVersion = 4 }

    private uint size;
    private nint window;
    private uint id, flags, callbackMessage;
    private nint icon;
    private fixed char tip[128];
    private uint state, stateMask;
    private fixed char info[256];
    private uint version;
    private fixed char infoTitle[64];
    private uint infoFlags;
    private Guid guid;
    private nint balloonIcon;

    [LibraryImport("shell32.dll")]
    private static partial int Shell_NotifyIconW(Operation operation, ShellIconData* data);

    internal static ShellIconData Create(nint window, uint callback, nint icon, string title)
    {
        var data = new ShellIconData
        {
            size = (uint)sizeof(ShellIconData),
            window = window,
            flags = 0x01 | 0x02 | 0x04 | 0x20 | 0x80, // NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_GUID | NIF_SHOWTIP
            callbackMessage = callback,
            icon = icon,
            version = 4,
            guid = Identity(ServiceLifetime.ApplicationExecutable(), title)
        };
        title.AsSpan().CopyTo(new Span<char>(data.tip, 127));
        return data;
    }

    // Explorer stores the user's visibility preference against this path-and-title GUID.
    internal static Guid Identity(string executable, string title) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{executable}_{title}")).AsSpan(0, 16));

    internal static bool TryShowToast(ShellIconData registered, string title, string text)
    {
        var notice = new ShellIconData
        {
            size = registered.size,
            window = registered.window,
            guid = registered.guid,
            balloonIcon = registered.icon,
            flags = 0x10 | 0x20, // NIF_INFO | NIF_GUID
            infoFlags = 0x04 | 0x10 | 0x80 // NIIF_USER | NIIF_NOSOUND | NIIF_RESPECT_QUIET_TIME
        };
        title.AsSpan(0, Math.Min(title.Length, 63)).CopyTo(new Span<char>(notice.infoTitle, 63));
        text.AsSpan(0, Math.Min(text.Length, 255)).CopyTo(new Span<char>(notice.info, 255));
        return notice.Send(Operation.Modify);
    }

    internal readonly void Register()
    {
        Remove(); // Discard any stale registration for this GUID, including after TaskbarCreated.
        if (!Send(Operation.Add)) throw new InvalidOperationException("Could not add the notification-area icon.");
        if (Send(Operation.SetVersion)) return;
        Remove();
        throw new InvalidOperationException("Could not set the notification-area icon version.");
    }

    // Explorer may already have discarded the icon during restart or logoff.
    internal readonly void Remove() => _ = Send(Operation.Delete);

    private readonly bool Send(Operation operation)
    {
        fixed (ShellIconData* data = &this) return Shell_NotifyIconW(operation, data) != 0;
    }
}
