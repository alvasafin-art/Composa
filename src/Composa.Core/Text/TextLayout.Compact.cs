using Composa.Model;
using SkiaSharp;

namespace Composa.Text;

public sealed partial class TextLayout
{
    private readonly record struct LinePaint(int Length, bool Ellipsis, bool Visible = true);
    private sealed record CompactGeometry(int Width, int Height, IReadOnlyList<LinePaint> Paint, bool Overflows);
    private readonly IReadOnlyList<LinePaint>? compactPaint;

    private static SKRect UnionInk(SKRect a, SKRect b) => a.IsEmpty ? b : b.IsEmpty ? a
        : new(Math.Min(a.Left, b.Left), Math.Min(a.Top, b.Top), Math.Max(a.Right, b.Right), Math.Max(a.Bottom, b.Bottom));

    private CompactGeometry CompactLines(List<Line> lines, Fonts fonts, float advanceWidth)
    {
        var width = Style.IsBox ? (int)Style.BoxWidth!.Value : Document.MaxSide;
        var height = Style.IsBox && !Style.AutoBoxHeight ? (int)Style.BoxHeight!.Value : Document.MaxSide;
        var fixedInline = Style.IsBox;
        var left = 0;
        var right = fixedInline ? width : Math.Max(1, (int)MathF.Ceiling(Math.Min(advanceWidth, Document.MaxSide)));
        var minTop = double.PositiveInfinity;
        var maxBottom = double.NegativeInfinity;
        var extents = new (double Bottom, LinePaint Paint, bool Overflow)[lines.Count];
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var paint = new LinePaint(line.Length, false);
            var ink = PaintLine(line, paint.Length, false, fonts);
            var inkBox = Geometry.RoundOut(ink);
            var inlineOverflow = fixedInline && (inkBox.Width > width || line.VisibleWidth > width);
            if (inlineOverflow)
                (paint, inkBox) = FittingLine(line, fonts, width, Style.Type.Ellipsis);
            if (fixedInline)
                lines[i] = line with { X = line.X + AlignInline(inkBox, width) };
            else if (!inkBox.IsEmpty)
            {
                left = Math.Min(left, inkBox.Left);
                right = Math.Max(right, inkBox.Right);
            }

            // Cap height sets a consistent top for the typeface. Ink can extend past that
            // edge or the last baseline for accents, overshoots, descenders and decorations.
            var font = fonts.For(Style.FaceAt(line.Start), Style.SizeAt(line.Start), Style.FormatAt(line.Start).Type.Axes);
            var capHeight = font.Metrics.CapHeight;
            var top = Math.Floor(line.Baseline - (capHeight > 0 ? capHeight : line.Ascent));
            var bottom = Math.Ceiling(line.Baseline);
            if (!inkBox.IsEmpty)
            {
                top = Math.Min(top, inkBox.Top);
                bottom = Math.Max(bottom, inkBox.Bottom);
            }
            minTop = Math.Min(minTop, top);
            maxBottom = Math.Max(maxBottom, bottom);
            extents[i] = (bottom, paint, inlineOverflow);
        }

        var naturalHeight = (int)Math.Clamp(maxBottom - minTop, 1, Document.MaxSide);
        var extra = Math.Max(0, height - naturalHeight);
        var alignment = Style.IsBox && !Style.AutoBoxHeight ? Style.Type.Vertical switch
        {
            TextVertical.Center => extra / 2, TextVertical.Bottom => extra, _ => 0
        } : 0;
        var offset = (float)(alignment - minTop);
        var shown = new List<LinePaint>(lines.Count);
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            lines[i] = line with { X = line.X - left, Baseline = line.Baseline + offset, Top = line.Top + offset };
            if (i == shown.Count && extents[i].Bottom + offset <= height) shown.Add(extents[i].Paint);
        }
        if (shown.Count > 0 && shown.Count < lines.Count && Style.Type.Ellipsis)
        {
            var index = shown.Count - 1;
            var line = lines[index];
            var (paint, ink) = FittingLine(line, fonts, width, true);
            if (paint.Ellipsis && ink.Top >= 0 && ink.Bottom <= height)
            {
                shown[index] = paint;
                lines[index] = line with { X = line.X + AlignInline(ink, width) };
            }
        }
        return new(fixedInline ? width : (int)Math.Clamp((long)right - left, 1, Document.MaxSide),
            Style.IsBox && !Style.AutoBoxHeight ? height : Math.Min(height, naturalHeight), shown,
            shown.Count < lines.Count || extents.Any(line => line.Overflow) || (long)right - left > Document.MaxSide);
    }

    private static int AlignInline(SKRectI ink, int width) => ink.IsEmpty ? 0
        : ink.Left < 0 ? -ink.Left : ink.Right > width ? width - ink.Right : 0;

    private (LinePaint Paint, SKRectI Ink) FittingLine(Line line, Fonts fonts, int width, bool ellipsis)
    {
        // The range ends at a text-element boundary so surrogate pairs and combining marks
        // stay together even when a narrow frame cannot fit the complete line.
        var breaks = System.Globalization.StringInfo.ParseCombiningCharacters(Text.Substring(line.Start, line.Length));
        SKRectI Measure(int length) => Geometry.RoundOut(PaintLine(line, length, ellipsis, fonts));
        var best = Measure(0);
        if (best.Width > width)
            return ellipsis ? FittingLine(line, fonts, width, false) : (new(0, false, false), SKRectI.Empty);
        var length = 0;
        for (int low = 1, high = breaks.Length; low <= high;)
        {
            int middle = low + (high - low) / 2;
            var candidate = middle == breaks.Length ? line.Length : breaks[middle];
            var ink = Measure(candidate);
            if (ink.Width > width) high = middle - 1;
            else
            {
                best = ink;
                length = candidate;
                low = middle + 1;
            }
        }
        return (new(length, ellipsis), best);
    }
}
