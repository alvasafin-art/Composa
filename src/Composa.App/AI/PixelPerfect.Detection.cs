using OpenCvSharp;

namespace Composa.App.AI;

internal static partial class PixelPerfect
{
    private const int MaxBackgroundShift = 96;

    // Model the redraw separately from the edit. A single exposure offset cannot
    // describe desaturation of blue skies and crushed shadows in the same photo.
    private static float[] ToneCurve(Mat source, Mat edit)
    {
        const int bins = 16;
        var counts = new int[3 * bins, 511];
        var total = new int[3 * bins];
        var a = source.AsSpan<byte>();
        var b = edit.AsSpan<byte>();
        for (var p = 0; p < a.Length; p += 4)
        {
            for (var c = 0; c < 3; c++)
            {
                var bin = c * bins + a[p + c] / 16;
                counts[bin, b[p + c] - a[p + c] + 255]++;
                total[bin]++;
            }
        }

        // Require support from at least half a percent of the image.
        var minimum = Math.Max(1, a.Length / 4 / 200);
        var shifts = new float[total.Length];
        for (var j = 0; j < shifts.Length; j++)
        {
            if (total[j] < minimum) continue;
            var n = 0;
            for (var k = 0; k < 511; k++)
            {
                n += counts[j, k];
                if (2 * n < total[j]) continue;
                shifts[j] = k - 255;
                break;
            }
        }

        var curve = new float[3 * 256];
        for (var i = 0; i < curve.Length; i++)
        {
            var x = Math.Clamp(((i % 256) - 7.5f) / 16, 0, bins - 1);
            var left = (int)x;
            var j = (i / 256) * bins + left;
            var next = left == bins - 1 ? j : j + 1;
            curve[i] = total[j] < minimum ? shifts[next] : total[next] < minimum ? shifts[j]
                : float.Lerp(shifts[j], shifts[next], x - left);
        }
        return curve;
    }

    private static float[] ChangeScores(Mat source, Mat edit, out float drift, CancellationToken token)
    {
        using var smoothA = new Mat();
        using var smoothB = new Mat();
        Cv2.GaussianBlur(source, smoothA, new Size(), 1.5);
        Cv2.GaussianBlur(edit, smoothB, new Size(), 1.5);
        var curve = ToneCurve(smoothA, smoothB);
        var a = smoothA.AsSpan<byte>();
        var b = smoothB.AsSpan<byte>();
        var score = new float[a.Length / 4];
        for (var i = 0; i < score.Length; i++)
        {
            var p = 4 * i;
            score[i] = MaxRgb(b[p] - a[p], b[p + 1] - a[p + 1], b[p + 2] - a[p + 2]);
        }
        drift = Median((float[])score.Clone());
        // Limit how much a unique object colour can explain away its own removal.
        var bound = Math.Min(MaxBackgroundShift, 2 * drift + 6);
        using var detailA = new Mat();
        using var detailB = new Mat();
        Cv2.Absdiff(source, smoothA, detailA);
        Cv2.Absdiff(edit, smoothB, detailB);
        Cv2.Min(detailA, detailB, detailA);
        Cv2.Blur(detailA, detailA, new Size(9, 9));
        var detail = detailA.AsSpan<byte>();
        for (var i = 0; i < score.Length; i++)
        {
            var p = 4 * i;
            float min = 255, max = -255;
            for (var c = 0; c < 3; c++)
            {
                var shift = Math.Clamp(curve[c * 256 + a[p + c]], -bound, bound);
                var delta = b[p + c] - a[p + c] - shift;
                min = Math.Min(min, delta);
                max = Math.Max(max, delta);
            }
            // Keep thin coloured details even at equal luminance. Limit the
            // contribution from the curve where both images already agree.
            var noise = MaxRgb(detail[p], detail[p + 1], detail[p + 2]);
            var contrast = Math.Max(Math.Max(max, -min), max - min);
            score[i] = Math.Min(score[i] * 1.25f, contrast) / (1 + noise / 18);
        }
        token.ThrowIfCancellationRequested();
        return score;
    }

    private static Mat? ChangeDistance(Mat source, Mat edit, CancellationToken token)
    {
        var score = ChangeScores(source, edit, out var drift, token);
        var median = Median((float[])score.Clone());
        var high = Math.Max(16, median * 3 + 6);
        var low = Math.Max(4, median * 1.7f + 2);
        using var mask = new Mat(source.Size(), MatType.CV_8UC1);
        var pixels = mask.AsSpan<byte>();
        for (var i = 0; i < score.Length; i++) pixels[i] = (byte)(score[i] > high ? 1 : 0);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centers);
        var energy = new double[count];
        var ids = labels.AsSpan<int>();
        var peaks = new float[count];
        for (var i = 0; i < ids.Length; i++)
        {
            var id = ids[i];
            if (id == 0 || score[i] <= high) continue;
            peaks[id] = Math.Max(peaks[id], score[i]);
            energy[id] += Math.Pow(score[i] - high, 1.5);
        }
        // A broad, shallow colour discrepancy can have as much total energy
        // as a small addition. Require both contrast and spatial support.
        var minimumPeak = Math.Max(high + Math.Min(1.4f * drift, 5 * median), peaks.Max() * .35f);
        var limit = Math.Max(200, energy.Max() * .002);
        var keep = new byte[count];
        for (var i = 1; i < count; i++)
            if (peaks[i] >= minimumPeak && energy[i] > limit && stats.At<int>(i, 4) >= 16) keep[i] = 1;
        // Only pass through a whole-frame replacement when its typical colour
        // change lies outside the range we can model as background drift.
        if (drift > MaxBackgroundShift && !keep.Contains((byte)1)) return null;
        for (var i = 0; i < score.Length; i++) pixels[i] = keep[ids[i]];

        // Grow along connected weak evidence only. Shorten the path when a
        // stronger redraw makes the surrounding detail less reliable.
        using var weak = new Mat(source.Size(), MatType.CV_8UC1);
        var allowed = weak.AsSpan<byte>();
        for (var i = 0; i < score.Length; i++)
            allowed[i] = score[i] > low ? (byte)1 : pixels[i];
        Cv2.MorphologyEx(weak, weak, MorphTypes.Close, kernel);
        using var support = new Mat();
        var steps = (int)Math.Clamp(36 - 3 * median - 1.5f * drift, 2, 24);
        for (var step = 0; step < steps; step++)
        {
            token.ThrowIfCancellationRequested();
            Cv2.Dilate(mask, support, kernel);
            Cv2.BitwiseAnd(support, weak, mask);
        }
        ExtendRemovals(source, edit, mask, kernel, token);
        Cv2.Subtract(Scalar.All(1), mask, mask);
        var distance = new Mat();
        try
        {
            Cv2.DistanceTransform(mask, distance, DistanceTypes.L2, DistanceTransformMasks.Mask5);
            return distance;
        }
        catch
        {
            distance.Dispose();
            throw;
        }
    }

    // The original edge of a removed object can include a soft fringe that is
    // indistinguishable from drift in isolation. Follow the newly exposed
    // surface a short way past a disappearing edge, stopping at other detail.
    private static void ExtendRemovals(Mat source, Mat edit, Mat mask, Mat kernel, CancellationToken token)
    {
        using var before = new Mat();
        using var after = new Mat();
        Cv2.MorphologyEx(source, before, MorphTypes.Gradient, kernel);
        Cv2.MorphologyEx(edit, after, MorphTypes.Gradient, kernel);
        using var surface = new Mat(mask.Size(), MatType.CV_8UC1);
        using var removed = new Mat(mask.Size(), MatType.CV_8UC1);
        var a = before.AsSpan<byte>();
        var b = after.AsSpan<byte>();
        var pixels = mask.AsSpan<byte>();
        var flat = surface.AsSpan<byte>();
        var seeds = removed.AsSpan<byte>();
        for (var i = 0; i < pixels.Length; i++)
        {
            var p = 4 * i;
            var oldRange = MaxRgb(a[p], a[p + 1], a[p + 2]);
            var newRange = MaxRgb(b[p], b[p + 1], b[p + 2]);
            flat[i] = (byte)(newRange <= 12 && b[p + 3] == 0 ? 1 : 0);
            seeds[i] = (byte)(pixels[i] != 0 && oldRange > newRange + 7 ? flat[i] : 0);
        }
        if (Cv2.CountNonZero(removed) == 0) return;
        for (var step = 0; step < 8; step++)
        {
            token.ThrowIfCancellationRequested();
            Cv2.Dilate(removed, removed, kernel);
            Cv2.BitwiseAnd(removed, surface, removed);
        }
        Cv2.BitwiseOr(mask, removed, mask);
    }
}
