using Composa.Rendering;
using Composa.Model;
using Composa.Vision;
using System.Numerics;
using SkiaSharp;

namespace Composa.Editing;

/// <summary>Independent, bounded lighting and surface detail sampled in the receiver's coordinates.</summary>
internal sealed class MockupIllumination
{
    private readonly int width;
    private readonly int height;
    private readonly float[] lighting;
    private readonly float diffuseWhite;
    private readonly float[] detail;
    private readonly float[] redGreen;
    private readonly float[] blueGreen;

    public MockupIllumination(SKBitmap photo, MockupLightMap? intrinsic = null)
    {
        var scale = Math.Min(1, 960.0 / Math.Max(photo.Width, photo.Height));
        width = Math.Max(1, (int)Math.Round(photo.Width * scale));
        height = Math.Max(1, (int)Math.Round(photo.Height * scale));
        using var small = Pixels.NewColor(width, height);
        using (var canvas = new SKCanvas(small))
            canvas.DrawImage(Pixels.ImageOf(photo), SKRect.Create(width, height),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        var input = new PixelBuffer(small);
        var photoTransfer = Pixels.ProfileOf(small).Transfer;
        var neutral = new float[width * height];
        var chroma = new float[neutral.Length];
        redGreen = new float[neutral.Length];
        blueGreen = new float[neutral.Length];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var value = input.Read(x, y);
            var i = y * width + x;
            var maximum = Math.Max(value.R, Math.Max(value.G, value.B));
            var minimum = Math.Min(value.R, Math.Min(value.G, value.B));
            neutral[i] = value.A > .01f ? (float)Math.Log(Math.Max(.006, photoTransfer.Decode(maximum / value.A))) : MathF.Log(.22f);
            chroma[i] = maximum > .01f ? 1 - minimum / maximum : 0;
            var sum = value.R + value.G + value.B;
            redGreen[i] = (value.R - value.G) / Math.Max(.025f, sum);
            blueGreen[i] = (value.B - value.G) / Math.Max(.025f, sum);
        }
        var fine = Blur(neutral, 2);
        var broad = Blur(fine, 8);
        var chromaAverage = Blur(chroma, 3);
        detail = new float[neutral.Length];
        for (var index = 0; index < detail.Length; index++)
        {
            // Suppress pigment boundaries while retaining fine weave and local relief.
            var weight = Math.Clamp(1.12f - Math.Abs(chroma[index] - chromaAverage[index]) * 2, .18f, 1);
            detail[index] = Math.Clamp(((neutral[index] - fine[index]) * 4.3f + (fine[index] - broad[index]) * 2) * weight, -2.5f, 1);
        }
        lighting = intrinsic == null ? Blur(broad, 7) : new float[detail.Length];
        if (intrinsic != null)
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                lighting[y * width + x] = intrinsic.At((x + .5f) / width, (y + .5f) / height);
            }
        if (intrinsic != null) lighting = Blur(lighting, 2);
        // Use a receiver-wide diffuse white so the exposure stays fixed as the artwork moves.
        var exposureSamples = new List<float>();
        int stride = Math.Max(1, Math.Max(width, height) / 128);
        for (int y = 0; y < height; y += stride)
        for (int x = 0; x < width; x += stride)
            if (input.Read(x, y).A > .01f) exposureSamples.Add(lighting[y * width + x]);
        exposureSamples.Sort();
        diffuseWhite = exposureSamples.Count == 0 ? 0 : exposureSamples[(exposureSamples.Count - 1) * 9 / 10];
        ScaleX = (float)width / photo.Width;
        ScaleY = (float)height / photo.Height;
    }

    private float ScaleX { get; }
    private float ScaleY { get; }

    public SKBitmap Apply(SKBitmap texture, SKMatrix quad, SKMatrix receiver, double strength, double textureStrength = 0,
        MockupMasking? masking = null, MoGeMap? geometry = null)
    {
        if (!receiver.TryInvert(out var inverse)) return texture;
        var sample = quad.PostConcat(inverse).PostConcat(SKMatrix.CreateScale(ScaleX, ScaleY));
        var center = sample.MapPoint(.5f, .5f);
        var colorMask = masking is { Active: true, Color: > 0 } ? masking.Color : 0;
        var depthMask = geometry != null && masking is { Active: true, Distance: > 0 } ? masking.Distance : 0;
        var normalMask = geometry != null && masking is { Active: true, Orientation: > 0 } ? masking.Orientation : 0;
        var centerRed = colorMask > 0 ? At(redGreen, center) : 0;
        var centerBlue = colorMask > 0 ? At(blueGreen, center) : 0;
        var centerIndex = depthMask > 0 || normalMask > 0 ? GeometryIndex(geometry!, center) : -1;
        var centerDepth = centerIndex >= 0 ? geometry!.Depth[centerIndex] : 0;
        var centerNormal = centerIndex >= 0 ? Normal(geometry!, centerIndex) : Vector3.Zero;
        var transfer = Pixels.ProfileOf(texture).Transfer;
        var relief = Pixels.NewLike(texture);
        var from = new PixelBuffer(texture);
        var to = new PixelBuffer(relief);
        var map = SKMatrix.CreateScale(1f / texture.Width, 1f / texture.Height).PostConcat(sample);
        Parallel.For(0, texture.Height, ShadeRow);
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        void ShadeRow(int y)
        {
            for (var x = 0; x < texture.Width; x++)
            {
                var value = from.Read(x, y);
                if (value.A <= 0) continue;
                var point = map.MapPoint(x + .5f, y + .5f);
                float light = strength > 0 ? Math.Min(0, At(lighting, point) - diffuseWhite) * (float)strength : 0;
                float surface = textureStrength > 0 ? At(detail, point) * (float)textureStrength : 0;
                float gain = MathF.Exp(Math.Min(0, light + surface));
                float keep = Coverage(point);
                float Ink(float premultiplied, int channel)
                {
                    if (gain == 1 || premultiplied <= 0) return premultiplied * keep;
                    double reflectance = transfer.Decode(premultiplied / value.A, channel);
                    return (float)transfer.Encode(reflectance * gain, channel) * value.A * keep;
                }
                to.Write(x, y, new(Ink(value.R, 0), Ink(value.G, 1), Ink(value.B, 2), value.A * keep));
            }
        }
        return relief;

        float Coverage(SKPoint point)
        {
            var coverage = 1f;
            if (colorMask > 0)
                coverage *= 1 - colorMask * Math.Clamp((Math.Abs(At(redGreen, point) - centerRed) +
                    Math.Abs(At(blueGreen, point) - centerBlue) - .025f) * 2.8f, 0, 1);
            if (centerIndex < 0) return coverage;
            var index = GeometryIndex(geometry!, point);
            var depth = geometry!.Depth[index];
            if (depthMask > 0 && depth > 0 && centerDepth > 0)
                coverage *= 1 - depthMask * Math.Clamp((Math.Abs(depth / centerDepth - 1) - .025f) * 5, 0, 1);
            if (normalMask > 0 && centerNormal != Vector3.Zero)
            {
                var normal = Normal(geometry, index);
                if (normal != Vector3.Zero)
                    coverage *= 1 - normalMask * Math.Clamp((.985f - Vector3.Dot(centerNormal, normal)) * 2.5f, 0, 1);
            }
            return coverage;
        }
    }

    private int GeometryIndex(MoGeMap geometry, SKPoint point) =>
        Math.Clamp((int)(point.Y * geometry.Height / height), 0, geometry.Height - 1) * geometry.Width +
        Math.Clamp((int)(point.X * geometry.Width / width), 0, geometry.Width - 1);

    private static Vector3 Normal(MoGeMap geometry, int index)
    {
        var i = index * 3;
        var value = new Vector3(geometry.Normal[i], geometry.Normal[i + 1], geometry.Normal[i + 2]);
        return value.LengthSquared() is > .01f and < 16 ? Vector3.Normalize(value) : Vector3.Zero;
    }

    internal SKBitmap LightingPreview()
    {
        var result = Pixels.NewColor(width, height);
        var output = new PixelBuffer(result);
        var reference = lighting.Average();
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var gray = Math.Clamp(.62f * MathF.Exp(lighting[y * width + x] - reference), 0, 1);
            output.Write(x, y, new(gray, gray, gray, 1));
        }
        return result;
    }

    private float[] Blur(float[] source, int radius) => BoxBlur(source, width, height, radius);

    internal static float[] BoxBlur(float[] source, int width, int height, int radius)
    {
        // Two sliding box passes produce a separable blur with constant work per pixel.
        var horizontal = new float[source.Length];
        var result = new float[source.Length];
        BlurAxis(source, horizontal, height, width, width, 1, radius);
        BlurAxis(horizontal, result, width, height, 1, width, radius);
        return result;
    }

    private static void BlurAxis(float[] input, float[] output, int count, int length, int stride, int step, int radius)
    {
        var divisor = 2 * radius + 1;
        for (var line = 0; line < count; line++)
        {
            var start = line * stride;
            var sum = input[start] * radius;
            for (var index = 0; index <= radius; index++)
                sum += input[start + Math.Min(length - 1, index) * step];
            for (var index = 0; index < length; index++)
            {
                output[start + index * step] = sum / divisor;
                sum += input[start + Math.Min(length - 1, index + radius + 1) * step]
                    - input[start + Math.Max(0, index - radius) * step];
            }
        }
    }

    private float At(float[] values, SKPoint point)
    {
        var x = Math.Clamp(point.X - .5f, 0, width - 1);
        var y = Math.Clamp(point.Y - .5f, 0, height - 1);
        var left = (int)x;
        var top = (int)y;
        var right = Math.Min(left + 1, width - 1);
        var bottom = Math.Min(top + 1, height - 1);
        var fx = x - left;
        var fy = y - top;
        var north = values[top * width + left] * (1 - fx) + values[top * width + right] * fx;
        var south = values[bottom * width + left] * (1 - fx) + values[bottom * width + right] * fx;
        return north * (1 - fy) + south * fy;
    }
}
