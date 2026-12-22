using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace DevTunnelSvc.Platform;

// The SDK can wrap an existing WebView2, but not its controller. Keep the
// ICoreWebView2Controller slots in WebView2.h order through AcceleratorKeyPressed.
internal sealed class PreviewController
{
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Bounds(int Left, int Top, int Right, int Bottom);

    [ComImport, Guid("4D00C0D1-9434-4EB6-8078-8697A560334F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IController
    {
        int IsVisible { get; set; }
        Bounds Bounds { get; set; }
        double ZoomFactor { get; set; }
        void AddZoomFactorChanged(nint handler, out long token);
        void RemoveZoomFactorChanged(long token);
        void SetBoundsAndZoomFactor(Bounds bounds, double factor);
        void MoveFocus(CoreWebView2MoveFocusReason reason);
        void AddMoveFocusRequested(nint handler, out long token);
        void RemoveMoveFocusRequested(long token);
        void AddGotFocus(nint handler, out long token);
        void RemoveGotFocus(long token);
        void AddLostFocus(nint handler, out long token);
        void RemoveLostFocus(long token);
        void AddAcceleratorKeyPressed(IKeyHandler handler, out long token);
        void RemoveAcceleratorKeyPressed(long token);
    }

    [ComImport, Guid("9F760F8A-FB79-42BE-9990-7B56900FA9C7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKeyEvent
    {
        CoreWebView2KeyEventKind KeyEventKind { get; }
        uint VirtualKey { get; }
        int KeyEventLParam { get; }
        void GetPhysicalKeyStatus(nint status);
        int Handled { get; set; }
    }

    [ComImport, Guid("B29C7E28-FA79-41A8-8E44-65811C76DCB2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKeyHandler
    {
        void Invoke(nint sender, IKeyEvent args);
    }

    private sealed class Keys(Func<bool> escape) : IKeyHandler
    {
        public void Invoke(nint sender, IKeyEvent args)
        {
            const uint escapeKey = 0x1b;
            if (args.VirtualKey == escapeKey && args.KeyEventKind == CoreWebView2KeyEventKind.KeyDown && escape())
                args.Handled = 1;
        }
    }

    private readonly IController controller;
    private readonly long subscription;

    internal PreviewController(nint handle, Func<bool> escape)
    {
        controller = (IController)Marshal.GetObjectForIUnknown(handle);
        controller.AddAcceleratorKeyPressed(new Keys(escape), out subscription);
    }

    internal void Zoom(double factor) => controller.ZoomFactor = factor;
    internal void Detach() => controller.RemoveAcceleratorKeyPressed(subscription);
}
