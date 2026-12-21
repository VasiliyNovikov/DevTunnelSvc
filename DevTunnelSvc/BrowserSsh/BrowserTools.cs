using System.Runtime.InteropServices.JavaScript;
using Avalonia.Controls;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.BrowserSsh;

internal static partial class BrowserTools
{
    [JSImport("label", "surface")]
    private static partial string Label();

    [JSImport("desktop", "surface")]
    private static partial bool Desktop();

    [JSImport("clipboard", "surface")]
    private static partial bool Clipboard();

    [JSImport("invoke", "surface")]
    private static partial void Invoke(string name);

    [JSImport("zoom", "surface")]
    private static partial void Zoom(double scale);

    internal static ViewerBar Create(Control surface, bool terminal)
    {
        var bar = new ViewerBar(surface, Label(), terminal, Invoke, Zoom);
        bar.ConfigureHost(Desktop(), terminal && Clipboard());
        BrowserApp.Subscribe((kind, value) => Update(bar, kind, value));
        return bar;
    }

    private static void Update(ViewerBar bar, string kind, string value)
    {
        switch (kind)
        {
            case "address": bar.Root.GetControl<TextBox>("Address").Text = value; break;
            case "zoom": bar.EnableZoom(); break;
            case "fullscreen": bar.Fullscreen(value == "on"); break;
            default: bar.Status(value, failed: kind == "error"); break;
        }
    }
}
