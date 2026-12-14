using Composa.Filters;
using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

public static partial class GpuAcceleration
{
    private static bool ValidateCompositeCoverage(OpenClDevice backend) =>
        CompositeEffectsMatch(backend, BlendMode.Normal, GpuCompositeBlend.Normal, testCoverage: true);

    private static bool ValidateCompositeBlend(OpenClDevice backend) =>
        CompositeEffectsMatch(backend, BlendMode.Screen, GpuCompositeBlend.Screen, testCoverage: true)
        && CompositeEffectsMatch(backend, BlendMode.Multiply, GpuCompositeBlend.Multiply, testCoverage: true);

    private static bool CompositeEffectsMatch(OpenClDevice backend, BlendMode mode, GpuCompositeBlend blend, bool testCoverage)
    {
        using var bottom = SampleRaster(117, 95, ColorDepth.Eight, 712);
        using var top = SampleRaster(117, 95, ColorDepth.Eight, 723);
        using var mask = Pixels.NewMask(top.Width, top.Height);
        using var masked = Pixels.NewLike(top);
        using var expected = Pixels.NewLike(bottom);
        using var actual = Pixels.NewLike(bottom);
        new Random(751).NextBytes(mask.GetPixelSpan());
        var full = bottom.Info.Rect;
        foreach (var plane in new[] { null, mask })
        foreach (var alpha in new byte[] { 255, 213, 127, 37, 1 })
        {
            if (!testCoverage && (plane != null || alpha != 255)) continue;
            if (plane != null)
            {
                using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
                using var canvas = new SKCanvas(masked);
                canvas.DrawImage(Pixels.ImageOf(top), 0, 0, paint);
                paint.BlendMode = SKBlendMode.DstIn;
                canvas.DrawImage(Pixels.ImageOf(mask), 0, 0, paint);
            }
            using (var canvas = new SKCanvas(expected))
            using (var paint = new SKPaint { Color = SKColors.White.WithAlpha(alpha), BlendMode = mode.ToSkia(), IsAntialias = true })
            {
                canvas.Clear(SKColors.Transparent);
                canvas.DrawImage(Pixels.ImageOf(bottom), 0, 0);
                canvas.DrawImage(Pixels.ImageOf(plane == null ? top : masked), 0, 0, paint);
            }
            GpuCompositeLayer[] operations = [new(bottom, full, default), new(top, full, default, alpha, plane, Blend: blend)];
            if (!backend.TryComposite(actual, full, operations, retainInputs: false)
                || !actual.GetPixelSpan().SequenceEqual(expected.GetPixelSpan())) return false;
        }
        return true;
    }

    private static bool ValidateCompositeColor(OpenClDevice backend)
    {
        using var input = SampleRaster(129, 91, ColorDepth.Eight, 755);
        using var expected = Pixels.Clone(input);
        using var actual = Pixels.NewLike(input);
        Adjustment[] adjustments = [new InvertAdjustment(), new ExposureAdjustment { Exposure = .37, Offset = .02 },
            new LevelsAdjustment().WithRange(3, new() { InputBlack = 81 }),
            new CurvesAdjustment().WithChannel(1, [new(0, 19), new(45, 95), new(188, 129), new(255, 255)]),
            new BrightnessContrastAdjustment { Brightness = -15, Contrast = 27 }];
        var operations = new List<GpuCompositeLayer> { new(input, input.Info.Rect, default) };
        foreach (var adjustment in adjustments)
        {
            adjustment.Apply(expected);
            operations.Add(new(null, default, default, ColorTable: DocumentRenderer.ColorTableFor(adjustment)));
        }
        return backend.TryComposite(actual, actual.Info.Rect, operations, retainInputs: false)
            && actual.GetPixelSpan().SequenceEqual(expected.GetPixelSpan());
    }

    private static bool ValidateSampledFloatComposite(OpenClDevice backend)
    {
        using var bottom = SampleRaster(71, 65, ColorDepth.Sixteen, 286);
        using var top = SampleRaster(257, 229, ColorDepth.Sixteen, 288);
        using var sampled = Pixels.NewLike(bottom);
        using var actual = Pixels.NewLike(bottom);
        using var expected = Pixels.NewLike(bottom);
        using var paint = new SKPaint { IsAntialias = true };
        var area = bottom.Info.Rect;
        foreach (float zoom in new[] { .38f, .81f, 1, 1.23f })
        {
            using (var canvas = new SKCanvas(sampled))
            {
                canvas.Clear(SKColors.Transparent);
                Draw(canvas);
            }
            using (var canvas = new SKCanvas(expected))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.DrawImage(Pixels.ImageOf(bottom), 0, 0);
                Draw(canvas);
            }
            GpuCompositeLayer[] operations = [new(bottom, area, default), new(sampled, area, default)];
            if (!backend.TryComposite(actual, area, operations, retainInputs: false) ||
                !actual.GetPixelSpan().SequenceEqual(expected.GetPixelSpan())) return false;

            void Draw(SKCanvas canvas)
            {
                canvas.Translate(-8.125f, -11.6875f);
                canvas.Scale(zoom);
                DocumentRenderer.DrawBitmap(canvas, top, paint);
            }
        }
        return true;
    }
}
