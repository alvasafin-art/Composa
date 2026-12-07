using System.Text.Json.Serialization;

namespace Composa.Model;

/// <summary>A bounded log-luminance field retained with a mockup for reopening and artwork replacement.</summary>
public sealed record MockupLightMap(int Width, int Height, byte[] Samples)
{
    internal const int MaxEdge = 128;
    private const float MinimumLog = -3.25f;
    private const float LogRange = 5.35f;

    [JsonIgnore]
    internal bool Valid => Width is > 0 and <= MaxEdge && Height is > 0 and <= MaxEdge && Samples?.Length == Width * Height;

    internal static MockupLightMap Create(int width, int height, float[] values)
    {
        var scale = Math.Min(1, (double)MaxEdge / Math.Max(width, height));
        var w = Math.Max(1, (int)Math.Round(width * scale));
        var h = Math.Max(1, (int)Math.Round(height * scale));
        var output = new byte[w * h];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var x1 = Math.Min(width, (int)Math.Ceiling((x + 1d) * width / w));
            var y1 = Math.Min(height, (int)Math.Ceiling((y + 1d) * height / h));
            var sum = 0f;
            var count = 0;
            for (var row = y * height / h; row < y1; row++)
            for (var col = x * width / w; col < x1; col++)
            {
                sum += MathF.Log(Math.Clamp(values[row * width + col], .04f, 8));
                count++;
            }
            output[y * w + x] = (byte)MathF.Round(Math.Clamp((sum / count - MinimumLog) / LogRange, 0, 1) * 255);
        }
        return new(w, h, output);
    }

    internal float At(float u, float v)
    {
        var x = Math.Clamp(u * Width - .5f, 0, Width - 1);
        var y = Math.Clamp(v * Height - .5f, 0, Height - 1);
        var left = (int)x;
        var top = (int)y;
        var right = Math.Min(left + 1, Width - 1);
        var bottom = Math.Min(top + 1, Height - 1);
        var fx = x - left;
        var fy = y - top;
        var sample = (Samples[top * Width + left] * (1 - fx) + Samples[top * Width + right] * fx) * (1 - fy) +
            (Samples[bottom * Width + left] * (1 - fx) + Samples[bottom * Width + right] * fx) * fy;
        return MinimumLog + sample * (LogRange / 255);
    }
}
