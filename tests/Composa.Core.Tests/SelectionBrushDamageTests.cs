using Composa.Editing;
using Composa.Rendering;
using Composa.Selections;
using SkiaSharp;

namespace Composa.Core.Tests;

public class SelectionBrushDamageTests
{
    public static IEnumerable<object[]> Cases =>
        from mode in Enum.GetValues<SelectionMode>()
        from feather in new[] { 0, 17 }
        from withBasis in new[] { false, true }
        select new object[] { mode, feather, withBasis };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Local_updates_match_full_mask_combine_including_feather_and_repeated_passes(SelectionMode mode, int featherRadius, bool withBasis)
    {
        var session = EditorSession.NewCanvas(427, 233);
        if (withBasis)
        {
            session.Feather = 7;
            session.SelectRect(new(48, 27, 305, 162));
        }
        session.SelectionBrushSize = 53;
        session.SelectionBrushFeather = featherRadius;
        var basis = session.Selection;
        var original = basis?.Bytes;
        using var reference = Pixels.NewMask(427, 233);
        SKPoint[] path = [new(-5, 47), new(112, 50), new(267, 129), new(112, 50), new(451, 220), new(426, 232), new(0, 0), new(112, 50)];
        using var feather = featherRadius > 0 ? SKImageFilter.CreateBlur(featherRadius / 2f, featherRadius / 2f) : null;
        using var paint = new SKPaint
        {
            StrokeWidth = 53, StrokeCap = SKStrokeCap.Round, IsAntialias = true, ImageFilter = feather
        };
        for (var i = 0; i < path.Length; i++)
        {
            var point = path[i];
            using (var canvas = new SKCanvas(reference))
            {
                paint.Style = SKPaintStyle.Stroke;
                canvas.DrawLine(path[Math.Max(0, i - 1)], point, paint);
                if (i == 0)
                {
                    paint.Style = SKPaintStyle.Fill;
                    canvas.DrawCircle(point, 26.5f, paint);
                }
            }
            if (i == 0) session.BeginSelectionBrush(point, mode);
            else session.ContinueSelectionBrush(point);
            var combined = SelectionMask.Combine(basis, reference, mode);
            Assert.Equal(combined?.Bytes, session.Selection?.Bytes);
            if (!ReferenceEquals(combined, reference)) combined?.Dispose();
        }
        var final = session.Selection?.Bytes;
        session.EndSelectionBrush();
        Assert.Equal(original, basis?.Bytes);
        session.Undo();
        Assert.Same(basis, session.Selection);
        session.Redo();
        Assert.Equal(final, session.Selection?.Bytes);
        session.BeginSelectionBrush(new(426, 232), mode);
        session.ContinueSelectionBrush(new(0, 0));
        session.CancelSelectionBrush();
        Assert.Equal(final, session.Selection?.Bytes);
        Assert.Equal(original, basis?.Bytes);
    }

    [Fact]
    public void Subtract_can_erase_the_last_pixel_and_cancel_restores_the_original_mask()
    {
        var session = EditorSession.NewCanvas(307, 193);
        session.SelectRect(new(141, 89, 161, 108));
        var basis = session.Selection;
        session.BeginSelectionBrush(new(150, 99), SelectionMode.Subtract);
        Assert.Null(session.Selection);
        session.CancelSelectionBrush();
        Assert.Same(basis, session.Selection);
    }
}
