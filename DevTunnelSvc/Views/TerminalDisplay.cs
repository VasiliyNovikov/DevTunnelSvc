using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace DevTunnelSvc.Views;

internal sealed class TerminalDisplay
{
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Image display;
    private readonly FontFamily family;
    internal TerminalFont Font { get; private set; }
    internal Grid Root { get; } = Ui.Load<Grid>("Views/TerminalView");
    internal Task Ready => ready.Task;
    internal int Rows { get; private set; } = 24;
    internal int Columns { get; private set; } = 80;
    internal event Action? Resized;

    internal TerminalDisplay(FontFamily family)
    {
        this.family = family;
        Font = new(family, 1);
        display = Root.GetControl<Image>("Display");
        Root.SizeChanged += (_, _) => Resize();
    }

    internal void Zoom(double zoom)
    {
        Font = new(family, zoom);
        Resize();
    }

    private void Resize()
    {
        var size = Root.Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0) return;
        Columns = Math.Clamp((int)(size.Width / Font.Width), 2, 500);
        Rows = Math.Clamp((int)(size.Height / Font.Height), 1, 250);
        Resized?.Invoke();
        ready.TrySetResult();
    }

    internal void Paint(TerminalRun[] runs) => display.Source = new TerminalImage(Root.Bounds.Size, Font, runs);
    internal void Refresh() => display.InvalidateVisual();
}

[Flags]
internal enum TerminalStyle { Bold = 1, Italic = 2, Underline = 4, Strike = 8 }

internal sealed record TerminalRun(int X, int Y, int Cells, string Text, int Ink, int Paper, TerminalStyle Style);

internal sealed class TerminalFont
{
    private readonly Typeface face;
    private readonly double size;
    internal double Width { get; }
    internal double Height { get; }

    internal TerminalFont(FontFamily family, double zoom)
    {
        face = new(family);
        size = 15 * zoom;
        var sample = Format("M", Brushes.White, default);
        Width = sample.Width;
        Height = Math.Ceiling(sample.Height);
    }

    internal FormattedText Format(string text, IBrush color, TerminalStyle style)
    {
        var result = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size, color);
        if (style.HasFlag(TerminalStyle.Bold)) result.SetFontWeight(FontWeight.Bold);
        if (style.HasFlag(TerminalStyle.Italic)) result.SetFontStyle(FontStyle.Italic);
        return result;
    }

    internal bool MissingGlyph(TerminalRun run)
    {
        if (Ascii.IsValid(run.Text)) return false;
        foreach (var rune in run.Text.EnumerateRunes())
            if (!face.GlyphTypeface.CharacterToGlyphMap.TryGetGlyph(rune.Value, out _)) return true;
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
            if (run.Style == 0 && string.IsNullOrWhiteSpace(run.Text)) continue;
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
