using System.Numerics;
using System.Security.Cryptography;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Vision;

public enum SceneDepthDetail { Standard, Fine }

/// <summary>Relative disparity for photographic effects. The CMPS depth asset stores depth as 1 + far
/// and uses the three auxiliary planes for the sRGB guide. It carries no camera calibration.</summary>
public static class RelativeSceneDepth
{
    public const string Hash = "afb6a5c28f3b6bf1618c6e43f02073ef9dfdc70e937502d51603e57b0a1df10c";
    private static readonly string FineHash = Convert.ToHexStringLower(SHA256.HashData("scene-effects-da2-small-fine-v1"u8));
    private sealed record DepthModel() : OnnxModel("depth-anything-v2-small-effects", "Depth Anything V2 Small",
        "depth_anything_v2_small.onnx", Hash, 99_060_839, "Apache-2.0", "Depth Anything V2 authors; ONNX conversion by onnx-community",
        "https://huggingface.co/depth-anything/Depth-Anything-V2-Small",
        "https://huggingface.co/onnx-community/depth-anything-v2-small/resolve/4472b7362082ad9968fee890ca0f1e5aca36b93d/onnx/model.onnx");

    public static OnnxModel Model { get; } = new DepthModel();
    public static SceneDepthDetail? DetailOf(MoGeMap? map) => map == null ? null : DetailOf(map.ModelSha256);
    internal static SceneDepthDetail? DetailOf(string model) => model == Hash ? SceneDepthDetail.Standard
        : model == FineHash ? SceneDepthDetail.Fine : null;

    private static readonly Vector3 Mean = new(.485f, .456f, .406f);
    private static readonly Vector3 Deviation = new(.229f, .224f, .225f);
    internal static readonly Vector3 Luma = new(.299f, .587f, .114f);

    private readonly record struct Field(int Width, int Height, float[] Values);

    internal static MoGeMap Analyze(SKBitmap photo, SceneDepthDetail detail, MoGeSourceStamp stamp, CancellationToken cancellation,
        bool? preferGpu = null)
    {
        var cap = MoGeDepth.DetailedAnalysisEdge;
        var scale = Math.Min(1d, (double)cap / Math.Max(photo.Width, photo.Height));
        var width = Math.Max(1, (int)Math.Round(photo.Width * scale));
        var height = Math.Max(1, (int)Math.Round(photo.Height * scale));
        var whole = new SKRectI(0, 0, photo.Width, photo.Height);
        var input = NetworkSize(photo.Width, photo.Height);
        var prediction = Predict(photo, whole, input.Width, input.Height, cancellation, preferGpu);
        if (detail == SceneDepthDetail.Fine && Math.Min(width, height) > 2)
            prediction = RefineTiles(photo, prediction, width, height, cancellation, preferGpu);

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
            far[i] = 1 + MathF.Round(Math.Clamp(far[i], 0, 1) * 65535) / 65535;
        return new MoGeMap(width, height, 1, far, rgb)
        {
            ModelSha256 = detail == SceneDepthDetail.Fine ? FineHash : Hash,
            SourceSha256 = stamp.Sha256,
            SourceWitness = stamp.Witness
        };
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

    private static Field Predict(SKBitmap source, SKRectI crop, int width, int height, CancellationToken cancellation, bool? preferGpu)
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
        var (values, w, h) = ModelRunner.RunImage(Model, nchw, width, height, cancellation, preferGpu);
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

    private static Field RefineTiles(SKBitmap photo, Field overview, int width, int height, CancellationToken cancellation,
        bool? preferGpu)
    {
        // Four tiles with one-quarter of each tile overlapping its neighbor. Blend aligned
        // high frequencies into a smooth global estimate to keep overall depth consistent.
        var tw = (int)Math.Round(width / 1.75);
        var th = (int)Math.Round(height / 1.75);
        var fitScale = Math.Min(1d, 518d / Math.Min(tw, th));
        var w = Math.Max(2, (int)Math.Round(width * fitScale));
        var h = Math.Max(2, (int)Math.Round(height * fitScale));
        var global = Resize(overview, w, h);
        var sigma = Math.Max(.5, 1.5 * w / overview.Width);
        var low = Gaussian(global, sigma);
        var detail = new float[w * h];
        var weights = new float[w * h];
        var sw = (int)Math.Round(photo.Width / 1.75);
        var sh = (int)Math.Round(photo.Height / 1.75);
        tw = Math.Clamp((int)Math.Round(w / 1.75), 1, w);
        th = Math.Clamp((int)Math.Round(h / 1.75), 1, h);
        var overlapX = Math.Max(0, 2 * tw - w);
        var overlapY = Math.Max(0, 2 * th - h);
        for (var row = 0; row < 2; row++)
        for (var col = 0; col < 2; col++)
        {
            cancellation.ThrowIfCancellationRequested();
            var tile = Resize(Predict(photo, SKRectI.Create(col * (photo.Width - sw), row * (photo.Height - sh), sw, sh),
                overview.Width, overview.Height, cancellation, preferGpu), tw, th);
            var blurred = Gaussian(tile, sigma);
            var x0 = col * (w - tw);
            var y0 = row * (h - th);
            var reference = new float[tw * th];
            for (var y = 0; y < th; y++)
                Array.Copy(global.Values, (y0 + y) * w + x0, reference, y * tw, tw);
            var fit = Fit(blurred, reference);
            if (fit.Scale <= 0 || fit.RSquared < .5) continue;
            for (var y = 0; y < th; y++)
            for (var x = 0; x < tw; x++)
            {
                var index = (y + y0) * w + x + x0;
                var i = y * tw + x;
                var weight = Fade(col == 0 ? tw - x : x + 1, overlapX) * Fade(row == 0 ? th - y : y + 1, overlapY);
                detail[index] += weight * (float)fit.Scale * (tile.Values[i] - blurred[i]);
                weights[index] += weight;
            }
        }
        for (var i = 0; i < low.Length; i++)
            if (weights[i] > 1e-6f) low[i] += detail[i] / weights[i];
        return new(w, h, low);
    }

    private static float Fade(int distance, int overlap) => distance > overlap ? 1 :
        .5f - .5f * MathF.Cos(MathF.PI * (distance - .5f) / overlap);

    private static (double Scale, double Offset, double RSquared) Fit(float[] tile, float[] global)
    {
        var first = Solve(double.PositiveInfinity, 0, 0);
        var errors = new float[tile.Length];
        for (var i = 0; i < errors.Length; i++)
            errors[i] = (float)Math.Abs(first.Scale * tile[i] + first.Offset - global[i]);
        Array.Sort(errors);
        return Solve(errors[(int)(errors.Length * .9)], first.Scale, first.Offset);

        (double Scale, double Offset, double RSquared) Solve(double cutoff, double slope, double intercept)
        {
            double n = 0, x = 0, y = 0, xx = 0, xy = 0, yy = 0;
            for (var i = 0; i < tile.Length; i++)
            {
                double a = tile[i], b = global[i];
                if (Math.Abs(a * slope + intercept - b) > cutoff) continue;
                n++; x += a; y += b; xx += a * a; xy += a * b; yy += b * b;
            }
            if (n < 4) return default;
            var vx = xx - x * x / n;
            var vy = yy - y * y / n;
            var covariance = xy - x * y / n;
            if (vx <= 1e-8 || vy <= 1e-8) return default;
            var gain = covariance / vx;
            return (gain, (y - gain * x) / n, covariance * covariance / (vx * vy));
        }
    }

    private static float[] Gaussian(Field image, double sigma)
    {
        var radius = (int)Math.Ceiling(sigma * 3);
        var kernel = Enumerable.Range(-radius, 2 * radius + 1)
            .Select(i => (float)Math.Exp(-i * i / (2 * sigma * sigma))).ToArray();
        var total = kernel.Sum();
        var temp = new float[image.Values.Length];
        var result = new float[temp.Length];
        Pass(image.Values, temp, image.Width, image.Height, 1, image.Width);
        Pass(temp, result, image.Height, image.Width, image.Width, 1);
        return result;

        void Pass(float[] input, float[] output, int length, int lines, int advance, int stride)
        {
            for (var line = 0; line < lines; line++)
            for (var j = 0; j < length; j++)
            {
                var sum = 0f;
                for (var k = -radius; k <= radius; k++)
                    sum += kernel[k + radius] * input[line * stride + Math.Clamp(j + k, 0, length - 1) * advance];
                output[line * stride + j * advance] = sum / total;
            }
        }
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
