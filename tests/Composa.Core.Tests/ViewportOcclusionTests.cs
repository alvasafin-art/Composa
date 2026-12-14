using Composa.Model;
using Composa.Rendering;
using SkiaSharp;
using System.Diagnostics;
using Xunit.Abstractions;

namespace Composa.Core.Tests;

public class ViewportOcclusionTests(ITestOutputHelper output)
{
    [Fact]
    public void Opaque_raster_requires_complete_coverage_and_tracks_pixel_changes()
    {
        using var bottom = Pixels.NewColor(128, 96);
        using var plane = Pixels.NewColor(128, 96);
        plane.Erase(SKColors.Teal);
        var cover = Layer.Raster("cover", plane);
        Layer[] nodes = [Layer.Raster("bottom", bottom), cover];
        var grid = plane.Info.Rect;
        IReadOnlyList<Layer> Visible() => DocumentRenderer.VisibleRasterSuffix(nodes, grid, RenderView.Identity);
        Assert.Same(cover, Assert.Single(Visible()));
        plane.SetPixel(97, 42, new SKColor(4, 19, 16, 254));
        Pixels.Invalidate(plane);
        Assert.Same(nodes, Visible());
        plane.Erase(SKColors.Teal);
        Pixels.Invalidate(plane);
        Pixels.SetLive(plane, true);
        try { Assert.Same(nodes, Visible()); }
        finally { Pixels.SetLive(plane, false); }
        Assert.Single(Visible());
        cover.Opacity = .999;
        Assert.Same(nodes, Visible());
        cover.Opacity = 1;
        cover.Transform = cover.Transform with { X = 1 };
        Assert.Same(nodes, Visible());
        cover.Transform = cover.Transform with { X = 0 };
        cover.Blend = BlendMode.Multiply;
        Assert.Same(nodes, Visible());
        cover.Blend = BlendMode.Normal;
        cover.Clipped = true;
        Assert.Same(nodes, Visible());
        cover.Clipped = false;
        cover.Mask = Pixels.NewMask(128, 96, 255);
        Assert.Same(nodes, Visible());
    }

    [Fact]
    public void Moving_over_an_opaque_photo_keeps_every_pixel_of_the_reference_stack()
    {
        var document = new Document(1080, 800) { CameraCpuSurface = true };
        using var lower = Pixels.NewColor(1080, 800);
        using var cover = Pixels.NewColor(1080, 800);
        using var label = Pixels.NewColor(231, 95);
        lower.Erase(new SKColor(35, 48, 194, 186));
        cover.Erase(SKColors.Teal);
        using (var canvas = new SKCanvas(cover))
        using (var paint = new SKPaint { Color = SKColors.Coral, IsAntialias = true })
            canvas.DrawCircle(388, 315, 139.75f, paint);
        label.Erase(new SKColor(227, 180, 11, 137));
        for (int i = 0; i < 32; i++)
            document.Layers.Add(Layer.Raster($"lower {i}", lower, i, i));
        document.Layers.Add(Layer.Raster("Photo", cover));
        document.Layers.Add(Layer.Raster("Caption", label, 242, 317));
        using var result = Pixels.NewColor(832, 551);
        using var reference = Pixels.NewLike(result);
        double all = 0, visible = 0;
        for (int i = 0; i < 14; i++)
        {
            var view = new RenderView(.87f + .026f * i, new SKPoint(17.25f + i * 3, 22.75f + i));
            var area = result.Info.Rect;
            Assert.Equal(2, DocumentRenderer.VisibleRasterSuffix(document.Layers, area, view).Count);
            var start = Stopwatch.GetTimestamp();
            DocumentRenderer.Render(document, reference, area, view, new() { BypassCompositionCache = true });
            all += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            start = Stopwatch.GetTimestamp();
            DocumentRenderer.Render(document, result, area, view);
            visible += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert.True(reference.GetPixelSpan().SequenceEqual(result.GetPixelSpan()), $"step {i}");
        }
        output.WriteLine($"Uncached full stack {all:F2} ms, visible suffix with composition cache {visible:F2} ms");
    }
}
