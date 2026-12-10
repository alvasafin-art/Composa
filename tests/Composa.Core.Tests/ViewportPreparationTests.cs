using Composa.ColorManagement;
using Composa.Filters;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

[CollectionDefinition("Viewport pyramid diagnostics", DisableParallelization = true)]
public class ViewportPreparationCollection { }

[Collection("Viewport pyramid diagnostics")]
public class ViewportPreparationTests
{
    public static IEnumerable<object[]> Cases =>
        from depth in new[] { ColorDepth.Eight, ColorDepth.Sixteen }
        from scale in new[] { .25f, .37f }
        from kind in new[] { "plain", "mask", "affine", "effect", "clipping", "blur", "offset" }
        select new object[] { depth, scale, kind };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Cold_viewport_and_partial_bands_match_unconditionally_prepared_sources(ColorDepth depth, float scale, string kind)
    {
        var doc = new Document(5000, 3000) { Depth = depth };
        using var pixels = Pixels.NewColor(701, 503, depth);
        using (var canvas = new SKCanvas(pixels))
        using (var paint = new SKPaint { Color = new SKColor(190, 51, 130, 211) })
        {
            canvas.DrawRect(7, 3, 681, 491, paint);
            paint.Color = SKColors.Gold;
            canvas.DrawCircle(0, 0, 179, paint);
        }
        using var outside = Pixels.NewColor(911, 673, depth);
        outside.Erase(SKColors.Blue);
        var layer = Layer.Raster("Subject", pixels, 1910, 1200);
        var off = Layer.Raster("Outside", outside, 4500, 2100);
        doc.Layers.AddRange([layer, off]);
        using var mask = Pixels.NewMask(701, 503, 180);
        if (kind == "mask") layer.Mask = mask;
        if (kind == "affine") layer.Transform = layer.Transform with { Rotation = 17, Width = 810, Height = 420 };
        if (kind == "effect") layer.Effects = new LayerEffects { Shadow = new ShadowEffect { Distance = 80, Blur = 23 }, Stroke = new StrokeEffect { Size = 13 } };
        if (kind == "clipping")
        {
            var follower = Layer.Raster("Clipped", outside, 1850, 1160);
            follower.Clipped = true;
            follower.Blend = BlendMode.Multiply;
            doc.Layers.Insert(1, follower);
        }
        if (kind == "blur") doc.Layers.Add(Layer.ForAdjustment(new GaussianBlurAdjustment { Radius = 11 }));
        using var actual = Pixels.NewColor(901, 601);
        using var expected = Pixels.NewLike(actual);
        foreach (var origin in new[] { new SKPoint(1850.3f, 1180.7f), new SKPoint(2700, 1180), new SKPoint(4000, 1800) })
        foreach (var partial in new[] { false, true })
        {
            var view = new RenderView(scale, origin);
            if (kind == "offset") view = view with { OutputOffset = new(-origin.X * scale, -origin.Y * scale) };
            var area = partial ? new SKRectI(23, 19, 879, 581) : actual.Info.Rect;
            Pixels.Invalidate(pixels); Pixels.Invalidate(outside); Pixels.Invalidate(mask);
            actual.Erase(SKColors.Transparent); expected.Erase(SKColors.Transparent);
            DocumentRenderer.Render(doc, actual, area, view);
            Pixels.Invalidate(pixels); Pixels.Invalidate(outside); Pixels.Invalidate(mask);
            Pixels.PrepareLevels(doc.Layers, scale); // Original unconditional preparation, same raster grid.
            DocumentRenderer.Render(doc, expected, area, view);
            Assert.True(actual.GetPixelSpan().SequenceEqual(expected.GetPixelSpan()), $"{kind} {scale} {origin} partial={partial}");
        }
        Pixels.Invalidate(pixels); Pixels.Invalidate(outside); Pixels.Invalidate(mask);
    }

#if CANVAS_PERFORMANCE
    [Fact]
    public void A_damage_strip_prepares_only_the_selected_bands()
    {
        var doc = new Document(4000, 3000);
        using var pixels = Pixels.NewColor(701, 503);
        pixels.Erase(SKColors.Blue);
        doc.Layers.Add(Layer.Raster("Below damage", pixels, 0, 1000));
        using var target = Pixels.NewColor(900, 600);
        CanvasPerformanceTrace.Reset();
        var view = new RenderView(.25f, SKPoint.Empty);
        DocumentRenderer.RenderViewport(doc, target, new(0, 0, 900, 10), view, null, viewport: target.Info.Rect);
        Assert.DoesNotContain(CanvasPerformanceTrace.Snapshot().Stages, s => s.Name == "raster pyramid level");
        DocumentRenderer.Render(doc, target, target.Info.Rect, view);
        Assert.Contains(CanvasPerformanceTrace.Snapshot().Stages, s => s.Name == "raster pyramid level" && s.Calls > 0);
        Pixels.Invalidate(pixels);
    }

    [Fact]
    public void Offscreen_layers_do_not_build_levels_but_panning_to_them_does()
    {
        var doc = new Document(8000, 4000);
        using var pixels = Pixels.NewColor(2400, 1800);
        pixels.Erase(SKColors.Blue);
        doc.Layers.Add(Layer.Raster("Offscreen", pixels, 4800, 600));
        using var target = Pixels.NewColor(900, 600);
        CanvasPerformanceTrace.Reset();
        DocumentRenderer.Render(doc, target, target.Info.Rect, new RenderView(.25f, SKPoint.Empty));
        Assert.DoesNotContain(CanvasPerformanceTrace.Snapshot().Stages, s => s.Name == "raster pyramid level");
        DocumentRenderer.Render(doc, target, target.Info.Rect, new RenderView(.25f, new(4800, 600)));
        Assert.Contains(CanvasPerformanceTrace.Snapshot().Stages, s => s.Name == "raster pyramid level" && s.Calls > 0);
        Pixels.Invalidate(pixels);
    }
#endif
}

