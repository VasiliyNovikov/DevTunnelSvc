using System.Text;
using Avalonia.Input;
using Ghostty.Vt;
using Ghostty.Vt.Enums;
using GhosttyKeyAction = Ghostty.Vt.Raw.GhosttyKeyAction;
using static Ghostty.Vt.Raw.GhosttyVtNative;

namespace DevTunnelSvc.Platform;

internal sealed class GhosttyInput(Terminal vt) : IDisposable
{
    private readonly KeyEncoder encoder = new();
    private Action<byte[]>? send;
    internal Action<int, int>? Resize { get; set; }

    internal void Ready(Action<byte[]> write, Action<int, int> resize)
    {
        send = write;
        Resize = resize;
    }

    internal void Disconnect()
    {
        send = null;
        Resize = null;
    }

    internal void Reply(ReadOnlySpan<byte> bytes) => send?.Invoke(bytes.ToArray());

    internal void Text(string value) => Send(Encoding.UTF8.GetBytes(value));
    internal void PasteText(string value) => Send(Paste.Encode(Encoding.UTF8.GetBytes(value), vt.ModeGet(TerminalMode.BracketedPaste)));

    internal bool KeyDown(KeyEventArgs e)
    {
        if (!Enum.TryParse<GhosttyKey>(e.PhysicalKey.ToString(), out var key)) return false;
        if (IsText(e)) return false;
        using var input = new KeyEvent
        {
            Key = (int)key,
            Action = (int)GhosttyKeyAction.GHOSTTY_KEY_ACTION_PRESS,
            Modifiers = Modifiers(e.KeyModifiers)
        };
        encoder.ConfigureFromTerminal(vt);
        var data = encoder.Encode(input);
        if (data.Length == 0) return false;
        Send(data);
        return true;
    }

    private static bool IsText(KeyEventArgs e) => (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt)) == 0 &&
        e.KeySymbol is { Length: > 0 } value && !char.IsControl(value[0]);

    private static ushort Modifiers(KeyModifiers value)
    {
        var result = value.HasFlag(KeyModifiers.Shift) ? GHOSTTY_MODS_SHIFT : 0;
        if (value.HasFlag(KeyModifiers.Control)) result |= GHOSTTY_MODS_CTRL;
        if (value.HasFlag(KeyModifiers.Alt)) result |= GHOSTTY_MODS_ALT;
        return (ushort)result;
    }

    private void Send(byte[] bytes)
    {
        vt.ScrollViewportToBottom();
        send?.Invoke(bytes);
    }

    public void Dispose() => encoder.Dispose();
}
