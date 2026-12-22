using System.Net.WebSockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.SshViewer;
using DevTunnelSvc.Views;
using Ghostty.Vt;
using Ghostty.Vt.Enums;

namespace DevTunnelSvc.Platform;

internal sealed class NativeTerminal : IViewerTerminal, IDisposable
{
    private readonly TerminalDisplay display = new(TrayApplication.Monospace);
    private readonly ViewerBar viewer;
    private readonly Terminal vt;
    private readonly GhosttyInput input;
    private readonly TerminalInputMethod composition;
    private readonly RenderState state = new();
    private readonly GhosttyFrame frame = new();
    private readonly CancellationTokenSource closed = new();
    private bool scheduled, disposed, failed;
    private int anchor = -1, caret = -1;
    private (TerminalScreen Screen, double Remainder) wheel;

    public int Rows => display.Rows;
    public int Columns => display.Columns;
    internal UserControl Root => viewer.Root;

    internal NativeTerminal(string title, ViewerLinks links, ViewerClipboard? clipboard)
    {
        vt = new Terminal(Columns, Rows, options =>
        {
            options.MaxScrollbackLines = 5000;
            options.OnWritePty = Reply;
        });
        input = new(vt);
        viewer = new(display.Root, title, terminal: true, clipboard is not null, (bar, action) =>
        {
            if (!links.Open(bar, action) && clipboard is not null) Clipboard(action, clipboard);
        }, display.Zoom, keyboardTarget: display.Root);
        Root.DetachedFromVisualTree += (_, _) => Dispose();
        display.Resized += Resize;
        viewer.Status("Connecting...");
        composition = input.BindKeyboard(display.Root, clipboard is null ? null : () => Clipboard("Paste", clipboard));
        BindPointer();
    }

    internal async Task RunAsync(Uri origin, DesktopTicket ticket, TerminalConnection connect)
    {
        var ct = closed.Token;
        try
        {
            // A hidden tab may not get a first layout before its ticket expires. Resize the PTY when it becomes visible.
            await connect(origin, ticket, this, ct);
            if (!failed) viewer.Status("Disconnected");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* Tab closed. */ }
        catch (Exception ex) when (ex is WebSocketException or IOException or InvalidDataException or OperationCanceledException)
        {
            Failed("The SSH connection ended. Reconnect to try again.");
        }
        finally
        {
            input.Disconnect();
            viewer.EnablePaste(enabled: false);
        }
    }

    public Task<bool> TrustAsync(string fingerprint, CancellationToken ct) => viewer.TrustAsync(fingerprint, ct);

    public void Failed(string message)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Failed(message));
            return;
        }
        if (failed || disposed) return;
        failed = true;
        viewer.Status(message, failed: true);
    }

    public void Ready(Action<byte[]> send, Action<int, int> resize)
    {
        if (disposed) return;
        input.Ready(send, resize);
        viewer.Status("Connected");
        viewer.EnablePaste(enabled: true);
        viewer.EnableZoom();
        display.Root.Focus();
    }

    public void Write(byte[] bytes)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            // Yield to input and close requests, but don't advance the SSH window until the VT consumes this packet.
            Dispatcher.UIThread.Invoke(() => Write(bytes), DispatcherPriority.Background);
            return;
        }
        if (disposed) return;
        vt.VTWrite(bytes);
        Invalidate();
    }

    private void Reply(ReadOnlySpan<byte> bytes) => input.Reply(bytes);

    private void Resize()
    {
        if (disposed) return;
        vt.Resize(Columns, Rows, (int)Math.Round(display.Font.Width), (int)Math.Round(display.Font.Height));
        input.Resize?.Invoke(Rows, Columns);
        anchor = caret = -1;
        Invalidate();
    }

    private void Invalidate()
    {
        if (scheduled) return;
        scheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            scheduled = false;
            if (disposed) return;
            state.Update(vt);
            composition.Update(state, display.Font);
            display.Paint(frame.Read(state, Columns, anchor, caret));
        }, DispatcherPriority.Render);
    }

    private void BindPointer()
    {
        var surface = display.Root;
        surface.PointerWheelChanged += (_, e) =>
        {
            Scroll(e.Delta.Y);
            e.Handled = true;
        };
        surface.PointerPressed += (_, e) =>
        {
            surface.Focus();
            e.Pointer.Capture(surface);
            anchor = caret = Cell(e.GetPosition(surface));
            Invalidate();
        };
        surface.PointerMoved += (_, e) =>
        {
            if (e.Pointer.Captured != surface) return;
            caret = Cell(e.GetPosition(surface));
            Invalidate();
        };
        surface.PointerReleased += (_, e) =>
        {
            e.Pointer.Capture(null);
            if (anchor == caret) anchor = caret = -1;
            Invalidate();
        };
    }

    private int Cell(Point point) =>
        Math.Clamp((int)(point.Y / display.Font.Height), 0, Rows - 1) * Columns +
        Math.Clamp((int)(point.X / display.Font.Width), 0, Columns - 1);

    private void Scroll(double delta)
    {
        // Win32 can split one wheel notch across many fractional touchpad events.
        var screen = vt.ActiveScreen;
        var distance = delta * 3 + (screen == wheel.Screen ? wheel.Remainder : 0);
        var lines = (int)distance;
        wheel = (screen, distance - lines);
        if (lines == 0) return;
        if (screen == TerminalScreen.Alternate)
        {
            input.Scroll(lines);
            return;
        }
        vt.ScrollViewportBy(-lines);
        anchor = caret = -1;
        Invalidate();
    }

    private async void Clipboard(string action, ViewerClipboard clipboard)
    {
        try
        {
            if (action == "Copy") await CopyAsync(clipboard);
            else if (action == "Paste") await PasteAsync(clipboard);
        }
        catch (Exception ex) when (ViewerClipboard.IsUnavailable(ex))
        {
            viewer.Status("Clipboard unavailable.", failed: true);
        }
    }

    private async Task CopyAsync(ViewerClipboard clipboard)
    {
        var text = frame.Selection();
        if (text.Length == 0) viewer.Status("Select text to copy.");
        else
        {
            await clipboard.SetTextAsync(text);
            viewer.Status($"Copied to the {clipboard.Name}.");
        }
    }

    private async Task PasteAsync(ViewerClipboard clipboard)
    {
        var text = await clipboard.TryGetTextAsync();
        if (disposed || string.IsNullOrEmpty(text)) return;
        input.PasteText(text);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        closed.Cancel();
        closed.Dispose();
        input.Dispose();
        state.Dispose();
        vt.Dispose();
    }
}
