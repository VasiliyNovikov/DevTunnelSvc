using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Win32.Input;
using DevTunnelSvc.Views;
using Ghostty.Vt;
using Ghostty.Vt.Enums;
using Raw = Ghostty.Vt.Raw;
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

    internal void PasteText(string value)
    {
        var text = value.Replace("\r\n", "\n", StringComparison.Ordinal);
        Send(Paste.Encode(Encoding.UTF8.GetBytes(text), vt.ModeGet(TerminalMode.BracketedPaste)));
    }

    internal void Scroll(int lines)
    {
        var key = Encode(new(), lines > 0 ? GhosttyKey.ArrowUp : GhosttyKey.ArrowDown);
        if (key.Length == 0) return;
        // As on the web, cap each wheel event. Queue it as one input packet.
        var data = new byte[key.Length * Math.Min(5, Math.Abs(lines))];
        for (var offset = 0; offset < data.Length; offset += key.Length) key.CopyTo(data, offset);
        Send(data);
    }

    internal TerminalInputMethod BindKeyboard(Control surface, Action? paste)
    {
        // Only the native terminal takes grid focus. The web terminal needs its textarea to keep it.
        surface.Focusable = true;
        var composition = new TerminalInputMethod(surface);
        surface.TextInputMethodClientRequested += (_, e) => e.Client = composition;
        surface.TextInput += (_, e) =>
        {
            if (e.Text is not { Length: > 0 } value) return;
            Text(value);
            e.Handled = true;
        };
        surface.KeyDown += (_, e) => e.Handled = DispatchKey(e, paste);
        return composition;
    }

    private bool DispatchKey(KeyEventArgs e, Action? paste)
    {
        const KeyModifiers shifted = KeyModifiers.Control | KeyModifiers.Shift;
        if (paste is null || e is not { Key: Key.V, KeyModifiers: KeyModifiers.Control or shifted }) return KeyDown(e);
        if (send is not null) paste();
        return true;
    }

    internal bool KeyDown(KeyEventArgs e)
    {
        if (IsText(e) || !TryKey(e, out var key)) return false;
        var data = Encode(e, key);
        if (data.Length == 0) return false;
        Send(WithDeadKey(e.KeyText, data));
        return true;
    }

    private static byte[] WithDeadKey(string? text, byte[] key)
    {
        // Windows can pair a pending accent with Enter, Tab or Backspace. Avalonia's
        // TextInput drops the control, so commit the accent before Ghostty's encoding.
        if (text is not { Length: > 1 } || !char.IsControl(text[^1])) return key;
        var prefix = text[..^1];
        return Printable(prefix) ? [.. Encoding.UTF8.GetBytes(prefix), .. key] : key;
    }

    private static bool TryKey(KeyEventArgs e, out GhosttyKey key)
    {
        if (e is { PhysicalKey: PhysicalKey.F4, KeyModifiers: KeyModifiers.Alt })
        {
            key = default;
            return false;
        }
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
            Action = (int)Raw.GhosttyKeyAction.GHOSTTY_KEY_ACTION_PRESS,
            Modifiers = Modifiers(e.KeyModifiers)
        };
        encoder.ConfigureFromTerminal(vt);
        var text = e.AlternateKeyText ?? e.KeyText ?? e.KeySymbol;
        return Printable(text) ? EncodeShortcut(input, e, text) : encoder.Encode(input);
    }

    // KeyEvent.KeyCode aliases the physical key. Kitty also needs the unshifted symbol on the same native event.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_NativeHandle")]
    private static extern nint KeyHandle(KeyEvent input);

    private unsafe byte[] EncodeShortcut(KeyEvent input, KeyEventArgs e, string text)
    {
        var handle = (Raw.GhosttyKeyEventImpl*)KeyHandle(input);
        Check(ghostty_key_event_set_unshifted_codepoint(handle, Unshifted(e, text)));
        // libghostty borrows the text until encoding finishes.
        var bytes = Encoding.UTF8.GetBytes(text);
        fixed (byte* ptr = bytes)
        {
            Check(ghostty_key_event_set_utf8(handle, new() { ptr = ptr, len = (nuint)bytes.Length }));
            return encoder.Encode(input);
        }
    }

    private static uint Unshifted(KeyEventArgs e, string text)
    {
        // AlternateKeyText still includes Shift, e.g. "@" for Shift+2 on a US layout.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.PlatformKeyInfo?.VirtualKey is { } key)
            text = KeyInterop.GetKeySymbolFromVirtualKey((int)key) ?? text;
        return Rune.TryGetRuneAt(text, 0, out var rune) ? (uint)Rune.ToLowerInvariant(rune).Value : 0;
    }

    private static void Check(Raw.GhosttyResult result)
    {
        if (result != Raw.GhosttyResult.GHOSTTY_SUCCESS) throw new GhosttyException((int)result);
    }

    private static bool Printable([NotNullWhen(true)] string? text) => !string.IsNullOrEmpty(text) && !text.Any(char.IsControl);

    private static bool IsText(KeyEventArgs e) =>
        e.Key is Key.ImeProcessed or Key.DeadCharProcessed ||
        (ShortcutModifiers(e) == KeyModifiers.None && Printable(e.KeyText ?? e.KeySymbol));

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

// Windows owns composition. Only committed TextInput goes to the PTY; never expose scrollback to the IME.
internal sealed class TerminalInputMethod(Visual surface) : TextInputMethodClient
{
    private Rect cursor;
    public override Visual TextViewVisual => surface;
    public override bool SupportsPreedit => false;
    public override bool SupportsSurroundingText => false;
    public override string SurroundingText => "";
    public override TextSelection Selection { get; set; }
    public override Rect CursorRectangle => cursor;

    internal void Update(RenderState state, TerminalFont font)
    {
        var next = state.CursorViewportHasValue
            ? new Rect(state.CursorViewportX * font.Width, state.CursorViewportY * font.Height, font.Width, font.Height)
            : default;
        if (cursor == next) return;
        cursor = next;
        RaiseCursorRectangleChanged();
    }
}
