using Composa.Rendering;
using SkiaSharp;

namespace Composa.Filters;

public sealed record RgbSplitSettings
{
    public double Distance { get; init; } = 10;
    public double Blur { get; init; }
    public double Angle { get; init; }
    public bool Radial { get; init; }
    public SKPoint? Center { get; init; }
    public double? Reach { get; init; }
}

public static unsafe partial class ImageFilters
{
    private static (SKBitmap Result, int GrowX, int GrowY) SplitRgb(SKBitmap source, FilterSettings settings)
    {
        var s = settings.RgbSplit;
        double distance = Math.Max(0, s.Distance), blur = Math.Max(0, s.Blur);
        var clamp = settings.ClampEdges && HasOpaqueBorder(source);
        int margin = clamp ? 0 : (int)Math.Ceiling((distance + blur) * (s.Radial ? 2 : 1));
        var result = Pixels.NewLike(source, checked(source.Width + margin * 2), checked(source.Height + margin * 2));
        var input = new PixelBuffer(source);
        var output = new PixelBuffer(result);
        var center = s.Center ?? new SKPoint(input.Width / 2f, input.Height / 2f);
        var reach = Math.Max(1, s.Reach ?? double.Hypot(input.Width, input.Height) / 2);
        var radians = s.Angle * Math.PI / 180;
        double cos = Math.Cos(radians), sin = -Math.Sin(radians);
        int samples = blur < .5 ? 1 : Math.Clamp((int)Math.Ceiling(blur), 3, 25);
        FilterExecution.For(0, output.Height, y =>
        {
            for (int x = 0; x < output.Width; x++)
            {
                double px = x - margin, py = y - margin;
                double vx = s.Radial ? (px + .5 - center.X) / reach : cos;
                double vy = s.Radial ? (py + .5 - center.Y) / reach : sin;
                PixelValue Smear(double offset)
                {
                    PixelValue total = default;
                    for (int i = 0; i < samples; i++)
                    {
                        double sample = offset + (samples == 1 ? 0 : (i / (samples - 1d) - .5) * blur);
                        total += SampleScreen(input, px - vx * sample, py - vy * sample, clamp);
                    }
                    return total * (1f / samples);
                }
                var r = Smear(distance);
                var g = Smear(0);
                var b = Smear(-distance);
                output.Write(x, y, new(r.R, g.G, b.B, Math.Max(r.A, Math.Max(g.A, b.A))));
            }
        });
        return (result, margin, margin);
    }
}
