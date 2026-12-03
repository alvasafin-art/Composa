using Composa.Rendering;
using SkiaSharp;

namespace Composa.Editing;

/// <summary>A bounded, luminance-only light field. It never resamples the decal's working pixels at commit.</summary>
internal sealed class MockupIllumination
{
    internal bool Fabric { get; }
    private readonly int width;
    private readonly int height;
    private readonly float[] lowFrequency;

    public MockupIllumination(SKBitmap photo, bool fabric = false)
    {
        Fabric = fabric;
        // Keep narrower fold shadows in cloth. Smoothing still suppresses sensor noise.
        var edge = fabric ? 768 : 192;
        var blur = fabric ? 1.25f : 2.4f;
        var scale = Math.Min(1, (double)edge / Math.Max(photo.Width, photo.Height));
        width = Math.Max(1, (int)Math.Round(photo.Width * scale));
        height = Math.Max(1, (int)Math.Round(photo.Height * scale));
        using var small = Pixels.NewColor(width, height);
        using (var canvas = new SKCanvas(small))
        using (var filter = SKImageFilter.CreateBlur(blur, blur, SKShaderTileMode.Clamp))
        using (var paint = new SKPaint { ImageFilter = filter })
            canvas.DrawImage(Pixels.ImageOf(photo), SKRect.Create(width, height),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        var input = new PixelBuffer(small);
        lowFrequency = new float[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var value = input.Read(x, y);
            lowFrequency[y * width + x] = value.A > .01f
                ? (.2126f * value.R + .7152f * value.G + .0722f * value.B) / value.A : .5f;
        }
        ScaleX = (float)width / photo.Width;
        ScaleY = (float)height / photo.Height;
    }

    private float ScaleX { get; }
    private float ScaleY { get; }

    public SKBitmap Apply(SKBitmap texture, SKMatrix quad, SKMatrix receiver, double strength)
    {
        if (!receiver.TryInvert(out var inverse)) return texture;
        var sample = quad.PostConcat(inverse).PostConcat(SKMatrix.CreateScale(ScaleX, ScaleY));
        float reference = 0;
        for (var y = 0; y < 7; y++)
        for (var x = 0; x < 7; x++)
            reference += At(sample.MapPoint((x + .5f) / 7, (y + .5f) / 7));
        reference = Math.Max(.12f, reference / 49);
        var relief = Pixels.NewLike(texture);
        var from = new PixelBuffer(texture);
        var to = new PixelBuffer(relief);
        var map = SKMatrix.CreateScale(1f / texture.Width, 1f / texture.Height).PostConcat(sample);
        Parallel.For(0, texture.Height, y =>
        {
            for (var x = 0; x < texture.Width; x++)
            {
                var value = from.Read(x, y);
                var luminance = At(map.MapPoint(x + .5f, y + .5f));
                var ratio = Math.Clamp((luminance + .16f) / (reference + .16f), .58f, 1.24f);
                var gain = 1 + (ratio - 1) * (float)strength;
                to.Write(x, y, new(value.R * gain, value.G * gain, value.B * gain, value.A));
            }
        });
        return relief;
    }

    private float At(SKPoint point)
    {
        var x = Math.Clamp(point.X - .5f, 0, width - 1);
        var y = Math.Clamp(point.Y - .5f, 0, height - 1);
        var left = (int)x;
        var top = (int)y;
        var right = Math.Min(left + 1, width - 1);
        var bottom = Math.Min(top + 1, height - 1);
        var fx = x - left;
        var fy = y - top;
        var north = lowFrequency[top * width + left] * (1 - fx) + lowFrequency[top * width + right] * fx;
        var south = lowFrequency[bottom * width + left] * (1 - fx) + lowFrequency[bottom * width + right] * fx;
        return north * (1 - fy) + south * fy;
    }
}
