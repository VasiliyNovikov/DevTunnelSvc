using System.Globalization;
using System.Runtime.InteropServices.JavaScript;
using System.Text;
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
    private bool fontsRequested;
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

    private async void Paint(string json)
    {
        var runs = JsonSerializer.Deserialize(json, ScreenJson.Default.TerminalRunArray)
            ?? throw new InvalidDataException("Missing terminal frame.");
        display.Source = new TerminalImage(Root.Bounds.Size, font, runs);
        if (fontsRequested || !runs.Any(TerminalFont.MissingGlyph)) return;
        fontsRequested = true;
        await TerminalFallbacks.LoadAsync();
        display.InvalidateVisual();
    }
}

[Flags]
internal enum TerminalStyle { Bold = 1, Italic = 2, Underline = 4, Strike = 8 }

internal sealed record TerminalRun(int X, int Y, int Cells, string Text, int Ink, int Paper, TerminalStyle Style);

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
        var sample = Format("M", Brushes.White, default);
        Width = sample.Width;
        Height = Math.Ceiling(sample.Height);
    }

    internal FormattedText Format(string text, IBrush color, TerminalStyle style)
    {
        var result = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, size, color);
        if (style.HasFlag(TerminalStyle.Bold)) result.SetFontWeight(FontWeight.Bold);
        if (style.HasFlag(TerminalStyle.Italic)) result.SetFontStyle(FontStyle.Italic);
        return result;
    }

    internal static bool MissingGlyph(TerminalRun run)
    {
        if (Ascii.IsValid(run.Text)) return false;
        foreach (var rune in run.Text.EnumerateRunes())
            if (!Face.GlyphTypeface.CharacterToGlyphMap.TryGetGlyph(rune.Value, out _)) return true;
        return false;
    }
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
            var text = font.Format(run.Text, Brush(run.Ink), run.Style);
            Decorate(text, run.Style);
            context.DrawText(text, at);
        }
    }

    private static void Decorate(FormattedText text, TerminalStyle style)
    {
        var lines = style & (TerminalStyle.Underline | TerminalStyle.Strike);
        if (lines == 0) return;
        var decorations = new TextDecorationCollection();
        if (lines.HasFlag(TerminalStyle.Underline)) decorations.AddRange(TextDecorations.Underline);
        if (lines.HasFlag(TerminalStyle.Strike)) decorations.AddRange(TextDecorations.Strikethrough);
        text.SetTextDecorations(decorations);
    }

    private static SolidColorBrush Brush(int rgb) => new(Color.FromUInt32(0xff000000 | (uint)rgb));
}
