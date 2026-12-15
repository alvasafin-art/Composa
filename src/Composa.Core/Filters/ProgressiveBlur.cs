using Composa.Rendering;
using SkiaSharp;

namespace Composa.Filters;

public sealed record ProgressiveBlurSettings
{
    public double From { get; init; }
    public double To { get; init; } = 20;
    public bool Radial { get; init; }
    public bool Invert { get; init; }
    public SKPoint? Start { get; init; }
    public SKPoint? End { get; init; }
}

public static unsafe partial class ImageFilters
{
    private static (SKBitmap Result, int GrowX, int GrowY) ProgressiveBlur(SKBitmap source, FilterSettings settings)
    {
        var options = settings.ProgressiveBlur;
        double from = Math.Max(0, options.From), to = Math.Max(0, options.To);
        if (options.Invert) (from, to) = (to, from);
        if (from == to)
            return from <= 0 ? (Pixels.Clone(source), 0, 0) : Run(source, settings with { Kind = FilterKind.GaussianBlur, Radius = from });

        var start = options.Start ?? new SKPoint(source.Width / 2f, source.Height * .35f);
        var end = options.End ?? new SKPoint(source.Width / 2f, source.Height);
        double dx = end.X - start.X, dy = end.Y - start.Y;
        if (dx * dx + dy * dy < 1) { dx = 0; dy = 1; }
        double distanceSquared = dx * dx + dy * dy;
        var clamp = settings.ClampEdges && HasOpaqueBorder(source);
        var pad = clamp ? 0 : (int)Math.Ceiling(Math.Max(from, to) * 3);
        var width = checked(source.Width + 2 * pad);
        var height = checked(source.Height + 2 * pad);
        var result = Pixels.NewLike(source, width, height);
        const int intervals = 6;
        SKBitmap Level(double radius)
        {
            var layer = Pixels.NewLike(source, width, height);
            if (source.ColorType == SKColorType.RgbaF32 || radius < .1)
            {
                using (var canvas = new SKCanvas(layer)) canvas.DrawBitmap(source, pad, pad);
                if (radius >= .1) FloatGaussian.ApplyInPlace(layer, radius, clamp);
            }
            else
            {
                using var blur = SKImageFilter.CreateBlur((float)radius, (float)radius, clamp ? SKShaderTileMode.Clamp : SKShaderTileMode.Decal);
                using var canvas = new SKCanvas(layer);
                using var paint = new SKPaint { ImageFilter = blur };
                canvas.DrawBitmap(source, pad, pad, paint);
            }
            return layer;
        }

        // Sample bracketing Gaussian radii and interpolate premultiplied color and coverage together.
        var output = new PixelBuffer(result);
        SKBitmap? previous = null;
        try
        {
            previous = Level(from);
            for (int interval = 0; interval < intervals; interval++)
            {
                FilterExecution.Checkpoint();
                SKBitmap? next = Level(from + (to - from) * (interval + 1) / intervals);
                try
                {
                    var left = new PixelBuffer(previous);
                    var right = new PixelBuffer(next);
                    FilterExecution.For(0, height, y =>
                    {
                        double py = y + .5 - pad - start.Y;
                        for (int x = 0; x < width; x++)
                        {
                            double px = x + .5 - pad - start.X;
                            var share = options.Radial ? Math.Sqrt((px * px + py * py) / distanceSquared) : (px * dx + py * dy) / distanceSquared;
                            var position = Math.Clamp(share, 0, 1) * intervals;
                            if (position < interval || position > interval + 1) continue;
                            var mix = (float)(position - interval);
                            output.Write(x, y, left.Read(x, y) * (1 - mix) + right.Read(x, y) * mix);
                        }
                    });
                    previous.Dispose();
                    previous = next;
                    next = null;
                }
                finally { next?.Dispose(); }
            }
            Pixels.Invalidate(result);
            return (result, pad, pad);
        }
        catch { result.Dispose(); throw; }
        finally { previous?.Dispose(); }
    }
}
