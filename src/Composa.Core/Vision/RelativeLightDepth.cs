using System.Numerics;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Vision;

/// <summary>Relative camera depth from the shared Depth Anything V2 Small scene-light analysis.</summary>
internal static class RelativeLightDepth
{
    public const string Hash = "afb6a5c28f3b6bf1618c6e43f02073ef9dfdc70e937502d51603e57b0a1df10c";
    private sealed record DepthModel() : OnnxModel("depth-anything-v2-small-effects", "Depth Anything V2 Small",
        "depth_anything_v2_small.onnx", Hash, 99_060_839, "Apache-2.0", "Depth Anything V2 authors; ONNX conversion by onnx-community",
        "https://huggingface.co/depth-anything/Depth-Anything-V2-Small",
        "https://huggingface.co/onnx-community/depth-anything-v2-small/resolve/4472b7362082ad9968fee890ca0f1e5aca36b93d/onnx/model.onnx");

    public static OnnxModel Model { get; } = new DepthModel();
    private static readonly Vector3 Mean = new(.485f, .456f, .406f);
    private static readonly Vector3 Deviation = new(.229f, .224f, .225f);
    private static readonly Vector3 Luma = new(.299f, .587f, .114f);

    private readonly record struct Field(int Width, int Height, float[] Values);

    internal static float[] Analyze(SKBitmap photo, CancellationToken cancellation)
    {
        var width = photo.Width;
        var height = photo.Height;
        var whole = new SKRectI(0, 0, width, height);
        var input = NetworkSize(width, height);
        var prediction = Predict(photo, whole, input.Width, input.Height, cancellation);
        var rgb = ReadRgb(photo, whole, width, height);
        var guide = new float[width * height];
        for (var i = 0; i < guide.Length; i++)
            guide[i] = MathF.Round(255 * Vector3.Dot(new(rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2]), Luma)) / 255;

        var sorted = prediction.Values.Order().ToArray();
        var lower = sorted[(int)(sorted.Length * .005)];
        var upper = sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * .995))];
        var span = upper - lower;
        for (var i = 0; i < prediction.Values.Length; i++)
            prediction.Values[i] = span > 1e-8f ? 1 - Math.Clamp((prediction.Values[i] - lower) / span, 0, 1) : 1;
        var far = Guide(Resize(prediction, width, height).Values, guide, width, height,
            Math.Max(1, (int)Math.Round(2d * width / prediction.Width)), cancellation);
        for (var i = 0; i < far.Length; i++)
        {
            var normalized = MathF.Round(Math.Clamp(far[i], 0, 1) * 65535) / 65535;
            far[i] = 1 / (1 - .67f * normalized);
        }
        return far;
    }

    internal static (int Width, int Height) NetworkSize(int width, int height)
    {
        const int patch = 14, nominal = 518, maximum = 2058;
        var shortSide = Math.Min(width, height);
        var longSide = Math.Max(width, height);
        var divisor = longSide <= nominal ? longSide : shortSide >= nominal ? shortSide :
            Math.Abs(1 - (double)nominal / width) < Math.Abs(1 - (double)nominal / height) ? width : height;
        var scale = Math.Min((double)nominal / divisor, (double)maximum / longSide);
        int Align(int side) => Math.Max(patch, patch * (int)Math.Round(side * scale / patch));
        return (Align(width), Align(height));
    }

    private static Field Predict(SKBitmap source, SKRectI crop, int width, int height, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var color = ReadRgb(source, crop, width, height);
        var count = width * height;
        var nchw = new float[count * 3];
        for (var i = 0; i < count; i++)
        {
            var sample = (new Vector3(color[i * 3], color[i * 3 + 1], color[i * 3 + 2]) - Mean) / Deviation;
            nchw[i] = sample.X;
            nchw[i + count] = sample.Y;
            nchw[i + 2 * count] = sample.Z;
        }
        var (values, w, h) = ModelRunner.RunImage(Model, nchw, width, height, cancellation);
        if (w != width || h != height || values.Length != count || values.Any(v => !float.IsFinite(v)))
            throw new InvalidDataException("Depth Anything V2 returned an invalid disparity map.");
        return new(w, h, values);
    }

    private static float[] ReadRgb(SKBitmap source, SKRectI crop, int width, int height)
    {
        using var scaled = Pixels.NewColor(width, height);
        using (var canvas = new SKCanvas(scaled))
        {
            canvas.Clear(new SKColor(128, 128, 128));
            canvas.DrawImage(Pixels.ImageOf(source), crop, SKRect.Create(width, height),
                new SKSamplingOptions(SKCubicResampler.Mitchell));
        }
        var pixels = new PixelBuffer(scaled);
        var rgb = new float[width * height * 3];
        for (var row = 0; row < height; row++)
        for (var col = 0; col < width; col++)
        {
            var i = (row * width + col) * 3;
            var value = pixels.Read(col, row);
            rgb[i] = value.R; rgb[i + 1] = value.G; rgb[i + 2] = value.B;
        }
        return rgb;
    }

    private static float[] Guide(float[] depth, float[] light, int width, int height, int radius, CancellationToken cancellation)
    {
        var lightMean = MeanBox(light);
        var depthMean = MeanBox(depth);
        var product = new float[depth.Length];
        var square = new float[depth.Length];
        for (var i = 0; i < depth.Length; i++)
        {
            product[i] = depth[i] * light[i];
            square[i] = light[i] * light[i];
        }
        var covariance = MeanBox(product);
        var variance = MeanBox(square);
        for (var i = 0; i < depth.Length; i++)
        {
            var a = (covariance[i] - lightMean[i] * depthMean[i]) /
                (Math.Max(0, variance[i] - lightMean[i] * lightMean[i]) + .001f);
            product[i] = a;
            square[i] = depthMean[i] - a * lightMean[i];
        }
        var slope = MeanBox(product);
        var offset = MeanBox(square);
        for (var i = 0; i < depth.Length; i++) depth[i] = slope[i] * light[i] + offset[i];
        return depth;

        float[] MeanBox(float[] input)
        {
            cancellation.ThrowIfCancellationRequested();
            var temp = new float[input.Length];
            var result = new float[input.Length];
            Pass(input, temp, width, height, 1, width);
            Pass(temp, result, height, width, width, 1);
            return result;
        }

        void Pass(float[] input, float[] output, int length, int lines, int advance, int stride)
        {
            var prefix = new double[length + 1];
            for (var line = 0; line < lines; line++)
            {
                var start = line * stride;
                for (var j = 0; j < length; j++) prefix[j + 1] = prefix[j] + input[start + j * advance];
                for (var j = 0; j < length; j++)
                {
                    var lo = Math.Max(0, j - radius);
                    var hi = Math.Min(length, j + radius + 1);
                    output[start + j * advance] = (float)((prefix[hi] - prefix[lo]) / (hi - lo));
                }
            }
        }
    }

    private static Field Resize(Field from, int w, int h)
    {
        if (from.Width == w && from.Height == h) return from;
        var values = new float[w * h];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
            values[y * w + x] = Bilinear(from.Values, from.Width, from.Height,
                (x + .5f) * from.Width / w - .5f, (y + .5f) * from.Height / h - .5f);
        return new(w, h, values);
    }

    internal static float Bilinear(float[] values, int w, int h, float x, float y)
    {
        x = Math.Clamp(x, 0, w - 1); y = Math.Clamp(y, 0, h - 1);
        var ix = (int)x; var iy = (int)y;
        var nextX = Math.Min(ix + 1, w - 1); var nextY = Math.Min(iy + 1, h - 1);
        var top = values[iy * w + ix] + (values[iy * w + nextX] - values[iy * w + ix]) * (x - ix);
        var bottom = values[nextY * w + ix] + (values[nextY * w + nextX] - values[nextY * w + ix]) * (x - ix);
        return top + (bottom - top) * (y - iy);
    }
}
