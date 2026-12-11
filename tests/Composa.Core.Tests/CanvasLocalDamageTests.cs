using Composa.ColorManagement;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public class CanvasLocalDamageTests
{
    public static IEnumerable<object[]> Cases =>
        from depth in new[] { ColorDepth.Eight, ColorDepth.Sixteen }
        from scale in new[] { 1f, .37f, .65f, 1.25f }
        from kind in new[] { "plain", "mask", "affine", "effect", "clipping", "blur", "offset", "group", "native-mask", "native-clipping", "native-group" }
        where !kind.StartsWith("native-") || scale == 1
        select new object[] { depth, scale, kind };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Sparse_refresh_matches_full_frame_exactly_and_never_writes_outside_damage(ColorDepth depth, float scale, string kind)
    {
        GpuAcceleration.Configure(filters: false, editor: false);
        var profile = depth == ColorDepth.Sixteen ? RgbProfile.DisplayP3 : RgbProfile.Srgb;
        var native = kind.StartsWith("native-");
        if (native) kind = kind[7..];
        using var pixels = Pixels.NewWorkingColor(711, 503, depth, profile);
        using (var canvas = new SKCanvas(pixels))
        using (var paint = new SKPaint { Color = new SKColor(191, 57, 137, 211), IsAntialias = true })
        {
            canvas.DrawOval(new SKRect(13.2f, 7.1f, 692.7f, 485.6f), paint);
            paint.Color = SKColors.Gold; canvas.DrawCircle(310.5f, 240.2f, 147.8f, paint);
        }
        using var mask = Pixels.NewMask(pixels.Width, pixels.Height, 173);
        var doc = new Document(950, 700) { Depth = depth, Profile = profile };
        var layer = Layer.Raster("Material", pixels, 41, 33); doc.Layers.Add(layer);
        if (kind == "mask") { layer.Mask = mask; layer.MaskFeather = native ? 0 : 2; }
        if (kind == "affine") layer.Transform = layer.Transform with { Rotation = 13, Width = 742, Height = 452 };
        if (kind == "effect") layer.Effects = new() { Shadow = new() { Distance = 31, Blur = 13 }, Stroke = new() { Size = 5 } };
        if (kind == "clipping")
        {
            var clip = Layer.Raster("Clip", pixels, 13, 19); clip.Clipped = true; clip.Blend = BlendMode.Multiply; doc.Layers.Add(clip);
        }
        if (kind == "group")
        {
            var group = new Layer { Kind = LayerKind.Group, Blend = BlendMode.Normal, Opacity = .71 };
            group.Children.Add(layer); doc.Layers.Clear(); doc.Layers.Add(group);
        }
        if (kind == "blur") doc.Layers.Add(Layer.ForAdjustment(new GaussianBlurAdjustment { Radius = 11 }));
        var view = new RenderView(scale, new(21.3f, 17.7f));
        if (native || kind == "plain" && scale == 1) view = RenderView.Identity;
        if (kind == "offset") view = view with { OutputOffset = new(-7.881f, -6.549f) };
        using var expected = Pixels.NewWorkingColor(537, 389, ColorDepth.Eight, RgbProfile.DisplayP3);
        using var actual = Pixels.NewLike(expected);
        DocumentRenderer.Render(doc, expected, expected.Info.Rect, view);
        actual.Erase(new SKColor(3, 7, 11, 23));
        var untouched = actual.Bytes;
        var regions = new[] { new SKRectI(0, 0, 21, 13), new(97, 39, 173, 111), new(190, 147, 195, 302), new(412, 331, 537, 389) };
        var session = new EditorSession(doc);
        foreach (var r in regions) session.RenderViewportRegion(actual, r, view, actual.Info.Rect);
        var actualBytes = actual.GetPixelSpan(); var fullBytes = expected.GetPixelSpan();
        for (var y = 0; y < actual.Height; y++)
        for (var x = 0; x < actual.Width; x++)
        {
            var offset = y * actual.RowBytes + x * 4;
            var reference = regions.Any(r => r.Contains(x, y)) ? fullBytes.Slice(offset, 4) : untouched.AsSpan(offset, 4);
            Assert.True(actualBytes.Slice(offset, 4).SequenceEqual(reference), $"{depth}/{scale}/{kind}: {x},{y}");
        }
    }
}
