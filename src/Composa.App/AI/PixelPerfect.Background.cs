using OpenCvSharp;

namespace Composa.App.AI;

internal static partial class PixelPerfect
{
    private static Mat? BackgroundCorrection(Mat source, Mat edit, Mat distance, float transitionWidth, CancellationToken token)
    {
        if (Math.Min(distance.Width, distance.Height) < 64) return null;
        // Estimate smooth background color on a small grid. The correction will be
        // added to the full-resolution result, so generated detail is retained.
        var scale = Math.Min(.25, 320.0 / Math.Max(distance.Width, distance.Height));
        var size = new Size(Math.Max(1, (int)Math.Round(distance.Width * scale)),
            Math.Max(1, (int)Math.Round(distance.Height * scale)));
        using var a = new Mat();
        using var b = new Mat();
        using var smoothA = new Mat();
        using var smoothB = new Mat();
        using var outside = new Mat();
        using var outsideTransition = new Mat();
        Cv2.Resize(source, a, size, interpolation: InterpolationFlags.Area);
        Cv2.Resize(edit, b, size, interpolation: InterpolationFlags.Area);
        a.ConvertTo(smoothA, MatType.CV_32F);
        b.ConvertTo(smoothB, MatType.CV_32F);
        Cv2.GaussianBlur(smoothA, smoothA, new Size(), .95);
        Cv2.GaussianBlur(smoothB, smoothB, new Size(), .95);
        using (var outer = new Mat())
        {
            Cv2.Threshold(distance, outer, MathF.BitDecrement(SeamWidth), 1, ThresholdTypes.Binary);
            Cv2.Resize(outer, outside, size, interpolation: InterpolationFlags.Area);
            Cv2.Threshold(distance, outer, MathF.BitDecrement(transitionWidth), 1, ThresholdTypes.Binary);
            Cv2.Resize(outer, outsideTransition, size, interpolation: InterpolationFlags.Area);
        }

        var src = a.AsSpan<byte>();
        var dst = b.AsSpan<byte>();
        var srcSmooth = smoothA.AsSpan<float>();
        var dstSmooth = smoothB.AsSpan<float>();
        var background = outside.AsSpan<float>();
        var beyondTransition = outsideTransition.AsSpan<float>();
        using var nearby = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(21, 21));
        Cv2.Erode(outside, nearby, kernel);
        var near = nearby.AsSpan<float>();
        using var anchors = new Mat(size, MatType.CV_32FC(7), Scalar.All(0));
        var samples = anchors.AsSpan<float>();
        var hasDrift = false;
        for (var i = 0; i < background.Length; i++)
        {
            var p = 4 * i;
            if (background[i] < .999f || near[i] >= .999f || src[p + 3] != 255 || dst[p + 3] != 255)
                continue;
            var drift = MaxRgb(src[p] - dst[p], src[p + 1] - dst[p + 1], src[p + 2] - dst[p + 2]);
            if (drift > 24 || MaxRgb(src[p] - srcSmooth[p], src[p + 1] - srcSmooth[p + 1], src[p + 2] - srcSmooth[p + 2]) > 4
                || MaxRgb(dst[p] - dstSmooth[p], dst[p + 1] - dstSmooth[p + 1], dst[p + 2] - dstSmooth[p + 2]) > 4)
                continue;
            var s = 7 * i;
            for (var c = 0; c < 3; c++)
            {
                samples[s + c] = dst[p + c];
                samples[s + 3 + c] = src[p + c] - dst[p + c];
            }
            samples[s + 6] = 1;
            hasDrift |= drift != 0;
        }
        if (!hasDrift) return null;

        using var estimates = new Mat(size, MatType.CV_32FC(7), Scalar.All(0));
        EstimateBackground(anchors, estimates, token);
        using var eligible = new Mat(size, MatType.CV_8UC1);
        var valid = eligible.AsSpan<byte>();
        var estimate = estimates.AsSpan<float>();
        var confidence = new float[valid.Length];
        var removal = new bool[valid.Length];
        for (var i = 0; i < valid.Length; i++)
        {
            valid[i] = 0;
            var s = 7 * i;
            var support = estimate[s + 6];
            var p = 4 * i;
            if (beyondTransition[i] >= .999f || support <= 0 || src[p + 3] != 255 || dst[p + 3] != 255) continue;
            var red = estimate[s] / support;
            var green = estimate[s + 1] / support;
            var blue = estimate[s + 2] / support;
            var editedError = MaxRgb(dst[p] - red, dst[p + 1] - green, dst[p + 2] - blue);
            var originalError = MaxRgb(src[p] - red - estimate[s + 3] / support,
                src[p + 1] - green - estimate[s + 4] / support, src[p + 2] - blue - estimate[s + 5] / support);
            var detail = MaxRgb(dst[p] - dstSmooth[p], dst[p + 1] - dstSmooth[p + 1], dst[p + 2] - dstSmooth[p + 2]);
            confidence[i] = SmoothWeight((30 - editedError) / 17) * SmoothWeight((8 - detail) / 6) * SmoothWeight(support / .5f);
            if (confidence[i] <= .08f) continue;
            valid[i] = 1;
            removal[i] = background[i] < .999f && originalError >= 22 && originalError - editedError >= 15;
        }

        // A surface resembling the surrounding background must also contain evidence
        // of removed content. A small genuine shadow or a new object alone is insufficient.
        if (!Array.Exists(removal, value => value)) return null;
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(eligible, labels, stats, centers);
        var ids = labels.AsSpan<int>();
        var evidence = new int[count];
        for (var i = 0; i < ids.Length; i++)
            if (removal[i]) evidence[ids[i]]++;
        var keep = new bool[count];
        for (var j = 1; j < count; j++)
            keep[j] = evidence[j] >= 10 && evidence[j] >= stats.At<int>(j, 4) * .08;
        if (!Array.Exists(keep, value => value)) return null;

        using var coarse = new Mat(size, MatType.CV_32FC3, Scalar.All(0));
        var correction = coarse.AsSpan<float>();
        for (var i = 0; i < ids.Length; i++)
        {
            if (!keep[ids[i]]) continue;
            var gain = confidence[i] / estimate[7 * i + 6];
            for (var c = 0; c < 3; c++)
                correction[3 * i + c] = gain * estimate[7 * i + 3 + c];
        }
        token.ThrowIfCancellationRequested();
        var field = new Mat();
        try
        {
            Cv2.Resize(coarse, field, distance.Size(), interpolation: InterpolationFlags.Linear);
            return field;
        }
        catch
        {
            field.Dispose();
            throw;
        }
    }

    private static void EstimateBackground(Mat anchors, Mat estimates, CancellationToken token)
    {
        using var blurred = new Mat();
        var output = estimates.AsSpan<float>();
        foreach (var radius in new[] { 2.5, 7, 18, 38 })
        {
            token.ThrowIfCancellationRequested();
            Cv2.GaussianBlur(anchors, blurred, new Size(), radius);
            var current = blurred.AsSpan<float>();
            for (var p = 0; p < current.Length; p += 7)
            {
                var weight = current[p + 6];
                if (weight <= 0) continue;
                // Prefer measurements close to the pixel, falling back to a wider area
                // where the interior of a large removed object has no nearby samples.
                var take = (1 - output[p + 6]) * SmoothWeight(weight / .08f);
                for (var c = 0; c < 6; c++)
                    output[p + c] += (take / weight) * current[p + c];
                output[p + 6] += take;
            }
        }
    }

    private static float MaxRgb(float r, float g, float b) => Math.Max(Math.Abs(r), Math.Max(Math.Abs(g), Math.Abs(b)));

    private static float SmoothWeight(float value)
    {
        var t = Math.Clamp(value, 0, 1);
        return t * t * (3 - 2 * t);
    }
}
