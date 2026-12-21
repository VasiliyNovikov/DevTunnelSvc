using System.Text;
using Avalonia.Input;
using Ghostty.Vt;
using Ghostty.Vt.Enums;
using GhosttyKeyAction = Ghostty.Vt.Raw.GhosttyKeyAction;
using static Ghostty.Vt.Raw.GhosttyVtNative;

namespace DevTunnelSvc.Platform;

internal sealed class GhosttyInput(Terminal vt) : IDisposable
{
    private static readonly Dictionary<Key, GhosttyKey> KeypadNavigation = new()
    {
        [Key.Up] = GhosttyKey.NumpadUp,
        [Key.Down] = GhosttyKey.NumpadDown,
        [Key.Left] = GhosttyKey.NumpadLeft,
        [Key.Right] = GhosttyKey.NumpadRight,
        [Key.Home] = GhosttyKey.NumpadHome,
        [Key.End] = GhosttyKey.NumpadEnd,
        [Key.PageUp] = GhosttyKey.NumpadPageUp,
        [Key.PageDown] = GhosttyKey.NumpadPageDown,
        [Key.Insert] = GhosttyKey.NumpadInsert,
        [Key.Delete] = GhosttyKey.NumpadDelete,
        [Key.Clear] = GhosttyKey.NumpadBegin
    };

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
        if (IsText(e) || !TryKey(e, out var key)) return false;
        var data = Encode(e, key);
        if (data.Length == 0) return false;
        Send(data);
        return true;
    }

    private static bool TryKey(KeyEventArgs e, out GhosttyKey key)
    {
        // With Num Lock off, the physical digit still identifies a keypad key.
        if (e.PhysicalKey is >= PhysicalKey.NumPad0 and <= PhysicalKey.NumPadSubtract &&
            KeypadNavigation.TryGetValue(e.Key, out key)) return true;
        return Enum.TryParse(e.PhysicalKey.ToString(), ignoreCase: true, out key);
    }

    private byte[] Encode(KeyEventArgs e, GhosttyKey key)
    {
        using var input = new KeyEvent
        {
            Key = (int)key,
            Action = (int)GhosttyKeyAction.GHOSTTY_KEY_ACTION_PRESS,
            Modifiers = Modifiers(e.KeyModifiers)
        };
        var text = e.AlternateKeyText ?? e.KeyText ?? e.KeySymbol;
        if (Printable(text)) input.Text = text;
        encoder.ConfigureFromTerminal(vt);
        return encoder.Encode(input);
    }

    private static bool Printable(string? text) => !string.IsNullOrEmpty(text) && !char.IsControl(text[0]);

    private static bool IsText(KeyEventArgs e) =>
        ShortcutModifiers(e) == KeyModifiers.None && Printable(e.KeyText ?? e.KeySymbol);

    private static KeyModifiers ShortcutModifiers(KeyEventArgs e)
    {
        // Windows reports AltGr as Ctrl+Alt. Let TextInput commit the layout's character once.
        const KeyModifiers shortcuts = KeyModifiers.Control | KeyModifiers.Alt;
        var pressed = e.KeyModifiers & shortcuts;
        if (e.ConsumedModifiers is { } consumed) return pressed & ~consumed;
        return pressed == shortcuts && Printable(e.KeyText) ? KeyModifiers.None : pressed;
    }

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
