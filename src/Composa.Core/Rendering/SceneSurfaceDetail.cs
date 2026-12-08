using Composa.Editing;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Rendering;

/// <summary>Two bands of photographic relief, attenuated at pigment boundaries.</summary>
internal sealed class SceneSurfaceDetail
{
    private readonly int width, height;
    private readonly float scaleX, scaleY;
    private readonly float[] values;

    internal SceneSurfaceDetail(SKBitmap source, double scale)
    {
        width = Math.Max(1, (int)Math.Round(source.Width * scale));
        height = Math.Max(1, (int)Math.Round(source.Height * scale));
        scaleX = (float)width / source.Width;
        scaleY = (float)height / source.Height;
        using var small = Pixels.NewColor(width, height);
        using (var canvas = new SKCanvas(small))
            canvas.DrawImage(Pixels.ImageOf(source), SKRect.Create(width, height), new SKSamplingOptions(SKFilterMode.Linear));
        var input = new PixelBuffer(small);
        var neutral = new float[width * height];
        var chroma = new float[neutral.Length];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            var p = input.Read(x, y).Straight;
            var max = Math.Max(p.R, Math.Max(p.G, p.B));
            var min = Math.Min(p.R, Math.Min(p.G, p.B));
            neutral[y * width + x] = MathF.Log(p.A > 2f / 255 ? Math.Max(.08f, max) : .5f);
            chroma[y * width + x] = max > 2f / 255 ? 1 - min / max : 0;
        }
        var fine = MockupIllumination.BoxBlur(neutral, width, height, 2);
        var broad = MockupIllumination.BoxBlur(fine, width, height, 8);
        var average = MockupIllumination.BoxBlur(chroma, width, height, 3);
        values = neutral;
        for (int i = 0; i < values.Length; i++)
        {
            var weight = Math.Clamp(1.12f - Math.Abs(chroma[i] - average[i]) * 2, .18f, 1);
            var detail = ((neutral[i] - fine[i]) * 4.3f + (fine[i] - broad[i]) * 2) * weight;
            values[i] = MathF.Round(127 * Math.Clamp(detail, -1, 1)) / 127;
        }
    }

    internal float Sample(int x, int y) => RelativeSceneDepth.Bilinear(values, width, height,
        (x + .5f) * scaleX - .5f, (y + .5f) * scaleY - .5f);
}
