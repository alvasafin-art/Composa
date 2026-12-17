using System.Numerics;
using OpenCvSharp;

namespace Composa.App.AI;

internal static partial class PixelPerfect
{
    private const int Reach = 5;

    // Continue the *offset* from unchanged surfaces into the edit. On each
    // surface solve Laplace's equation with known offsets as boundary values.
    // Edges in the generated image interrupt diffusion, so a newly introduced
    // object is isolated while the old position inherits the surrounding cast.
    private static Mat BackgroundCorrection(Mat source, Mat edit, Mat distance, CancellationToken token)
    {
        var scale = Math.Min(.25, 384.0 / Math.Max(distance.Width, distance.Height));
        var w = Math.Max(1, (int)Math.Round(distance.Width * scale));
        var h = Math.Max(1, (int)Math.Round(distance.Height * scale));
        var size = new Size(w, h);
        using var a = new Mat();
        using var b = new Mat();
        using var outside = new Mat();
        using var outer = new Mat();
        Cv2.Resize(source, a, size, interpolation: InterpolationFlags.Area);
        Cv2.Resize(edit, b, size, interpolation: InterpolationFlags.Area);
        Cv2.Threshold(distance, outer, Reach, 1, ThresholdTypes.Binary);
        Cv2.Resize(outer, outside, size, interpolation: InterpolationFlags.Area);
        var src = a.AsSpan<byte>();
        var dst = b.AsSpan<byte>();
        var stable = outside.AsSpan<float>();
        var field = new Vector3[w * h];
        var colors = new Vector3[field.Length];
        for (var i = 0; i < field.Length; i++)
        {
            var p = 4 * i;
            colors[i] = ColorAt(dst, p);
            if (stable[i] < .999f || src[p + 3] != 255 || dst[p + 3] != 255) continue;
            var shift = ColorAt(src, p) - colors[i];
            if (MaxRgb(shift.X, shift.Y, shift.Z) <= MaxBackgroundShift) field[i] = shift;
        }

        DiffuseOffsets(field, colors, stable, w, token);

        var result = new Mat(edit.Size(), MatType.CV_32FC3, Scalar.All(0));
        try
        {
            var pixels = edit.AsSpan<byte>();
            var d = distance.AsSpan<float>();
            var values = result.AsSpan<float>();
            for (var y = 0; y < edit.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (var x = 0; x < edit.Width; x++)
                {
                    var i = y * edit.Width + x;
                    if (d[i] >= Reach) continue;
                    var color = ColorAt(pixels, i * 4);
                    var u = Math.Max(0, (x + .5f) * w / edit.Width - .5f);
                    var v = Math.Max(0, (y + .5f) * h / edit.Height - .5f);
                    var shift = Interpolate(colors, field, w, h, u, v, color);
                    shift.CopyTo(values.Slice(3 * i, 3));
                }
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static void DiffuseOffsets(Vector3[] field, Vector3[] colors, ReadOnlySpan<float> stable,
        int w, CancellationToken token)
    {
        var weights = new Vector4[field.Length];
        var active = new List<int>();
        for (var i = 0; i < field.Length; i++)
        {
            if (stable[i] >= .999f) continue;
            var links = new Vector4(
                i % w > 0 ? Affinity(colors[i], colors[i - 1]) : 0,
                i % w + 1 < w ? Affinity(colors[i], colors[i + 1]) : 0,
                i >= w ? Affinity(colors[i], colors[i - w]) : 0,
                i + w < field.Length ? Affinity(colors[i], colors[i + w]) : 0);
            var total = Vector4.Dot(links, Vector4.One);
            if (total <= 0) continue;
            weights[i] = links / total;
            active.Add(i);
        }

        // Successive over-relaxation on the bounded grid. Disconnected islands
        // start at zero and remain unchanged.
        for (var iteration = 0; iteration < 240; iteration++)
        {
            token.ThrowIfCancellationRequested();
            var largest = 0f;
            foreach (var i in active)
            {
                var k = weights[i];
                var mean = Vector3.Zero;
                if (k.X > 0) mean += field[i - 1] * k.X;
                if (k.Y > 0) mean += field[i + 1] * k.Y;
                if (k.Z > 0) mean += field[i - w] * k.Z;
                if (k.W > 0) mean += field[i + w] * k.W;
                var step = (mean - field[i]) * 1.85f;
                largest = Math.Max(largest, step.LengthSquared());
                field[i] += step;
            }
            if (largest < .0001f) break;
        }
    }

    // Joint bilateral upsampling. Look beyond the nearest grid cells when
    // downsampling has mixed the foreground and background at a sharp edge.
    private static Vector3 Interpolate(Vector3[] colors, Vector3[] field, int w, int h, float u, float v, Vector3 color)
    {
        var shift = Vector3.Zero;
        var weight = 0f;
        for (var y = Math.Max(0, (int)v - 2); y <= (int)v + 3 && y < h; y++)
        for (var x = Math.Max(0, (int)u - 2); x <= (int)u + 3 && x < w; x++)
        {
            var j = y * w + x;
            var affinity = Affinity(color, colors[j]);
            if (affinity <= 0) continue;
            var distance = 1 + (x - u) * (x - u) + (y - v) * (y - v);
            var gain = affinity / (distance * distance);
            shift += gain * field[j];
            weight += gain;
        }
        return shift / Math.Max(.02f, weight);
    }

    private static Vector3 ColorAt(ReadOnlySpan<byte> image, int p) => new(image[p], image[p + 1], image[p + 2]);

    private static float Affinity(Vector3 a, Vector3 b)
    {
        var delta = a - b;
        return SmoothWeight(1 - MaxRgb(delta.X, delta.Y, delta.Z) / 28);
    }
}
