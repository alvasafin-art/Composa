using Composa.ColorManagement;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class ZoomRasterTests
{
    [Theory]
    [InlineData(ColorDepth.Eight, ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen, ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen, ColorDepth.Sixteen)]
    public void Changing_reduced_scales_keep_the_same_samples_and_write_only_the_frame(ColorDepth depth, ColorDepth outputDepth)
    {
        const int width = 1088, height = 840;
        var profile = depth == ColorDepth.Eight ? RgbProfile.Srgb : RgbProfile.DisplayP3;
        var document = new Document(width, height) { Depth = depth, Profile = profile, CameraCpuSurface = true };
        using var backdrop = Pixels.NewWorkingColor(width, height, depth, profile);
        using var overlay = Pixels.NewWorkingColor(990, 745, depth, profile);
        Fill(backdrop, 7);
        Fill(overlay, 11);
        document.Layers.Add(Layer.Raster("Backdrop", backdrop));
        document.Layers.Add(Layer.Raster("Moving plane", overlay, -23, 36));
        document.Layers.Add(Layer.Raster("Tint", overlay, 105, -17));
        document.Layers[0].Opacity = .82;
        document.Layers[1].Opacity = .73;
        using var expected = Pixels.NewWorkingColor(801, 655, outputDepth, RgbProfile.Srgb);
        using var actual = Pixels.NewLike(expected);
        var area = new SKRectI(0, 0, 757, 613);
        foreach (var scale in new[] { .52f, .611f, .81f, .957f, .999f })
        {
            var view = new RenderView(scale, new SKPoint(59 / scale, 87 / scale)) { OutputOffset = new(-59, -87) };
            actual.Erase(SKColors.LavenderBlush);
            expected.Erase(SKColors.LavenderBlush);
            DocumentRenderer.RenderViewport(document, expected, area, view, new RenderOptions { BypassCompositionCache = true });
            DocumentRenderer.RenderViewport(document, actual, area, view with { TransientZoom = true }, null);
            Assert.True(expected.GetPixelSpan().SequenceEqual(actual.GetPixelSpan()), $"Depth {depth} at {scale}");
        }

        static void Fill(SKBitmap target, int seed)
        {
            using var canvas = new SKCanvas(target);
            using var paint = new SKPaint { IsAntialias = true };
            canvas.Clear(new SKColor(17, 81, 130, 93));
            for (var i = 0; i < 52; i++)
            {
                paint.Color = new SKColor((byte)(i * 23), (byte)(89 + i * 11), (byte)(i * 57), (byte)(125 + (i * seed) % 121));
                canvas.DrawOval(SKRect.Create((i * 113) % target.Width - 101 + .375f, (i * 97) % target.Height - 82 + .625f,
                    214 + i, 196), paint);
            }
        }
    }
}
