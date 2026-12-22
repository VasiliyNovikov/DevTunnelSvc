using System.Text;
using DevTunnelSvc.Views;
using Ghostty.Vt;
using Ghostty.Vt.Enums;
using Ghostty.Vt.Types;

namespace DevTunnelSvc.Platform;

// RenderState's cells are borrowed until the next VT update. Snapshot their
// text and colors before Avalonia schedules the actual draw.
internal sealed class GhosttyFrame
{
    private readonly List<TerminalRun> runs = [];
    private readonly StringBuilder text = new();
    private (int Ink, int Paper, TerminalStyle Style, bool Selected) pen;
    private int left;
    private int start, end, columns, cursor;
    private int foreground, background;

    internal TerminalRun[] Read(RenderState state, int width, int anchor, int caret)
    {
        runs.Clear();
        columns = width;
        start = Math.Min(anchor, caret);
        end = Math.Max(anchor, caret);
        cursor = state.CursorVisible && state.CursorViewportHasValue ? state.CursorViewportY * width + state.CursorViewportX : -1;
        var colors = state.Colors;
        foreground = Rgb(colors.Foreground);
        background = Rgb(colors.Background);
        var y = 0;
        foreach (var row in state.Rows) ReadRow(row, y++);
        return [.. runs];
    }

    private void ReadRow(RenderStateRow row, int y)
    {
        var x = 0;
        foreach (var cell in row.Cells)
        {
            if (cell.Wide is CellWide.SpacerTail or CellWide.SpacerHead) Flush(y);
            else Append(cell, x, y);
            x++;
        }
        Flush(y);
    }

    private void Append(Cell cell, int x, int y)
    {
        var index = y * columns + x;
        var selected = Selected(index);
        var (ink, paper) = Colors(cell, selected);
        var style = Decoration(cell.Style);
        var count = cell.Wide == CellWide.Wide ? 2 : 1;
        if (index == cursor) (ink, paper) = (paper, ink);
        if (pen != (ink, paper, style, selected)) Flush(y);
        pen = (ink, paper, style, selected);
        AddGlyph(x, y, count, Glyph(cell));
    }

    private bool Selected(int index) => index >= start && index <= end;
    private static string Glyph(Cell cell) => cell.Style.Invisible ? " " : cell.Grapheme ?? " ";

    // Shape a span of ordinary cells once. Wide and compound glyphs must
    // start at their own VT column, regardless of the fallback font's advance.
    private void AddGlyph(int x, int y, int count, string glyph)
    {
        if (count != 1 || glyph.Length != 1)
        {
            Flush(y);
            runs.Add(new(x, y, count, glyph, pen.Ink, pen.Paper, pen.Style));
            return;
        }
        if (text.Length == 0) left = x;
        text.Append(glyph);
    }

    private void Flush(int y)
    {
        if (text.Length == 0) return;
        runs.Add(new(left, y, text.Length, text.ToString(), pen.Ink, pen.Paper, pen.Style));
        text.Clear();
    }

    private (int Ink, int Paper) Colors(Cell cell, bool selected)
    {
        var ink = Rgb(cell.FgColor, foreground);
        var paper = Rgb(cell.BgColor, background);
        if (cell.Style.Inverse) (ink, paper) = (paper, ink);
        if (cell.Style.Faint) ink = (ink & 0xfefefe) >> 1;
        return (ink, selected ? 0x284f87 : paper);
    }

    private static int Rgb(ColorRgb? color, int fallback) => color is { } rgb ? Rgb(rgb) : fallback;
    private static int Rgb(ColorRgb color) => color.R << 16 | color.G << 8 | color.B;

    private static TerminalStyle Decoration(Style style)
    {
        var value = style.Bold ? TerminalStyle.Bold : 0;
        if (style.Italic) value |= TerminalStyle.Italic;
        return value | Lines(style);
    }

    private static TerminalStyle Lines(Style style) => (style.Underline != 0 ? TerminalStyle.Underline : 0) |
        (style.Strikethrough ? TerminalStyle.Strike : 0);

    internal string Selection()
    {
        var copy = new StringBuilder();
        var previous = -1;
        foreach (var run in runs)
        {
            var index = run.Y * columns + run.X;
            if (!Selected(index)) continue;
            if (run.Y != previous) NextLine(copy, previous);
            copy.Append(run.Text);
            previous = run.Y;
        }
        return copy.ToString().TrimEnd();
    }

    private static void NextLine(StringBuilder text, int previous)
    {
        if (previous < 0) return;
        while (text.Length != 0 && text[^1] == ' ') text.Length--;
        text.AppendLine();
    }
}
