using System.Globalization;
using System.Runtime.InteropServices.JavaScript;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.BrowserSsh;

internal sealed partial class TerminalDisplay
{
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Image display;
    private TerminalFont font = new(1);
    internal Grid Root { get; } = Ui.Load<Grid>("TerminalView");
    internal Task Ready => ready.Task;

    [JSImport("attach", "terminal")]
    private static partial void Attach([JSMarshalAs<JSType.Function<JSType.String>>] Action<string> paint,
        [JSMarshalAs<JSType.Function<JSType.Number>>] Action<double> zoom);

    [JSImport("fit", "terminal")]
    private static partial void Fit(int columns, int rows, double cellWidth, double cellHeight);

    internal TerminalDisplay()
    {
        display = Root.GetControl<Image>("Display");
        Attach(Paint, zoom => { font = new(zoom); Resize(); });
        Root.SizeChanged += (_, _) => Resize();
    }

    private void Resize()
    {
        var size = Root.Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0) return;
        var columns = Math.Clamp((int)(size.Width / font.Width), 2, 500);
        var rows = Math.Clamp((int)(size.Height / font.Height), 1, 250);
        Fit(columns, rows, font.Width, font.Height);
        ready.TrySetResult();
    }

    private void Paint(string json)
    {
        var runs = JsonSerializer.Deserialize(json, ScreenJson.Default.TerminalRunArray)
            ?? throw new InvalidDataException("Missing terminal frame.");
        display.Source = new TerminalImage(Root.Bounds.Size, font, runs);
    }
}

internal sealed record TerminalRun(int X, int Y, int Cells, string Text, int Ink, int Paper, int Style);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(TerminalRun[]))]
internal sealed partial class ScreenJson : JsonSerializerContext;

internal sealed class TerminalFont
{
    private static readonly Typeface Face = new("avares://DevTunnelSvc.BrowserSsh/Fonts#JetBrains Mono NL");
    private readonly double size;
    internal double Width { get; }
    internal double Height { get; }

    internal TerminalFont(double zoom)
    {
        size = 15 * zoom;
        var sample = Format("M", Brushes.White);
        Width = sample.Width;
        Height = Math.Ceiling(sample.Height);
    }

    internal FormattedText Format(string text, IBrush color) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, size, color);
}

internal sealed class TerminalImage(Size size, TerminalFont font, TerminalRun[] runs) : IImage
{
    public Size Size => size;

    public void Draw(DrawingContext context, Rect sourceRect, Rect destRect)
    {
        using var clip = context.PushClip(destRect);
        foreach (var run in runs)
        {
            var at = new Point(run.X * font.Width, run.Y * font.Height);
            context.FillRectangle(Brush(run.Paper), new(at, new Size(run.Cells * font.Width, font.Height)));
            if (run.Text.Length == 0) continue;
            var text = font.Format(run.Text, Brush(run.Ink));
            if ((run.Style & 1) != 0) text.SetFontWeight(FontWeight.Bold);
            if ((run.Style & 2) != 0) text.SetFontStyle(FontStyle.Italic);
            if ((run.Style & 4) != 0) text.SetTextDecorations(TextDecorations.Underline);
            if ((run.Style & 8) != 0) text.SetTextDecorations(TextDecorations.Strikethrough);
            context.DrawText(text, at);
        }
    }

    private static SolidColorBrush Brush(int rgb) => new(Color.FromUInt32(0xff000000 | (uint)rgb));
}
