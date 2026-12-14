using Composa.AI;
using Composa.Rendering;
using OpenCvSharp;
using SkiaSharp;

namespace Composa.App.AI;

/// <summary>Composa Auto. Work on the unpadded edit, before applying a layer mask.</summary>
internal static partial class PixelPerfect
{
    internal static bool Enabled(AiTaskRequest request) =>
        request.AlignMaskedEdits && request.Task is AiTaskKind.ImageEdit or AiTaskKind.GenerativeFill;

    // Only the new, private generation is writable. Mat headers borrow Skia memory.
    internal static void Apply(SKBitmap generated, SKBitmap reference, SKRectI area, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (area.IsEmpty || !reference.Info.Rect.Contains(area) || generated.Info.Size != reference.Info.Size)
            throw new ArgumentException("Pixel Perfect requires a shared edit frame.");
        using var display = Pixels.IsSrgb8(reference) ? null : Pixels.DisplayCopy(reference);
        var original = display ?? reference;
        if (!Pixels.IsSrgb8(generated)) throw new ArgumentException("Expected an RGB8 model result.");
        try
        {
            using var source = View(original, area);
            using var edit = View(generated, area);
            // Bound SIFT and floating point analysis memory even on large documents.
            var scale = Math.Min(1, Math.Sqrt(2_000_000.0 / ((double)area.Width * area.Height)));
            var size = new Size(Math.Max(1, (int)Math.Round(area.Width * scale)), Math.Max(1, (int)Math.Round(area.Height * scale)));
            using var a = new Mat();
            using var b = new Mat();
            Cv2.Resize(source, a, size, interpolation: InterpolationFlags.Area);
            Cv2.Resize(edit, b, size, interpolation: InterpolationFlags.Area);
            using var transform = Register(a, b, token);
            if (transform != null)
            {
                // Convert the verified mapping back into full-resolution coordinates.
                using var factors = Mat.Eye(3, 3, MatType.CV_64F).ToMat();
                factors.Set(0, 0, (double)size.Width / area.Width);
                factors.Set(1, 1, (double)size.Height / area.Height);
                using var mapping = (factors.Inv() * transform * factors).ToMat();
                using var aligned = new Mat();
                Cv2.WarpPerspective(edit, aligned, mapping, edit.Size(), InterpolationFlags.Lanczos4, BorderTypes.Reflect101);
                aligned.CopyTo(edit);
                Cv2.Resize(edit, b, size, interpolation: InterpolationFlags.Area);
            }
            token.ThrowIfCancellationRequested();
            using var lab = new Mat();
            using var delta = new Mat();
            ToLab(a, delta);
            ToLab(b, lab);
            Cv2.Subtract(lab, delta, delta);
            var offset = BackgroundShift(delta);
            using var distance = ChangeDistance(delta, offset, token);
            if (distance == null) return;
            using var seam = new Mat();
            Cv2.Subtract(lab, offset, lab);
            Cv2.CvtColor(lab, seam, ColorConversionCodes.Lab2RGB);
            Composite(original, generated, area, distance, seam, token);
        }
        finally
        {
            GC.KeepAlive(original);
            Pixels.Invalidate(generated);
        }
    }

    private static Mat View(SKBitmap image, SKRectI area) => Mat.WrapPixelData(area.Height, area.Width,
        MatType.CV_8UC4, image.GetPixels() + area.Top * image.RowBytes + area.Left * 4, image.RowBytes);

    private static void ToLab(Mat input, Mat dest)
    {
        using var rgba = new Mat();
        input.ConvertTo(rgba, MatType.CV_32F, 1.0 / 255);
        Cv2.CvtColor(rgba, dest, ColorConversionCodes.RGB2Lab);
    }

    private static float Median(float[] values)
    {
        Array.Sort(values);
        return (values[(values.Length - 1) / 2] + values[values.Length / 2]) * .5f;
    }

    private static Scalar BackgroundShift(Mat delta)
    {
        int width = delta.Width, height = delta.Height;
        var sample = new float[((height + 2) / 3) * ((width + 2) / 3)];
        double Channel(int c)
        {
            var d = delta.AsSpan<float>();
            var i = 0;
            for (var y = 0; y < height; y += 3)
                for (var x = 0; x < width; x += 3)
                    sample[i++] = d[(y * width + x) * 3 + c];
            return Math.Clamp(Median(sample), -5, 5);
        }
        return new Scalar(Channel(0), Channel(1), Channel(2));
    }

    private static Mat? ChangeDistance(Mat delta, Scalar offset, CancellationToken token)
    {
        Cv2.Subtract(delta, offset, delta);
        Cv2.Multiply(delta, new Scalar(.65, 1, 1), delta);
        using var fine = new Mat();
        using var broad = new Mat();
        Cv2.GaussianBlur(delta, fine, new Size(), 1.4);
        Cv2.GaussianBlur(delta, broad, new Size(), 4);
        var score = new float[delta.Width * delta.Height];
        var f = fine.AsSpan<float>();
        var b = broad.AsSpan<float>();
        static float Norm(Span<float> v, int i) => MathF.Sqrt(v[i]*v[i] + v[i+1]*v[i+1] + v[i+2]*v[i+2]);
        for (var i = 0; i < score.Length; i++)
            score[i] = .6f * Norm(f, 3*i) + .4f * Norm(b, 3*i);
        var scratch = (float[])score.Clone();
        var median = Median(scratch);
        // A frame-wide change has no stable background to restore.
        if (median > 8) return null;
        for (var i = 0; i < scratch.Length; i++) scratch[i] = Math.Abs(score[i] - median);
        var sigma = Math.Max(1, Median(scratch) * 1.4826);
        var high = Math.Max(8, median + 4 * sigma);
        var low = Math.Max(3, median + 1.8 * sigma);
        token.ThrowIfCancellationRequested();

        using var mask = new Mat(delta.Size(), MatType.CV_8UC1);
        var pixels = mask.AsSpan<byte>();
        for (var i = 0; i < score.Length; i++) pixels[i] = (byte)(score[i] > low ? 1 : 0);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5,5));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centers);
        var energy = new double[count];
        var ids = labels.AsSpan<int>();
        for (var i = 0; i < score.Length; i++)
            if (score[i] > high && ids[i] > 0) energy[ids[i]] += Math.Pow(score[i] - high, 1.4);
        var limit = Math.Max(40, energy.Max() * .025);
        var keep = new byte[count];
        for (var i = 1; i < count; i++)
            if (energy[i] > limit && stats.At<int>(i, 4) >= 14) keep[i] = 1;
        for (var i = 0; i < score.Length; i++) pixels[i] = keep[ids[i]];
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours) Cv2.FillPoly(mask, new[] { contour }, Scalar.All(1));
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

    private static void Composite(SKBitmap original, SKBitmap generated, SKRectI area, Mat distance, Mat seam, CancellationToken token)
    {
        var src = original.GetPixelSpan();
        var dst = generated.GetPixelSpan();
        int srcStride = original.RowBytes, dstStride = generated.RowBytes;
        var width = distance.Width;
        var height = distance.Height;
        var d = distance.AsSpan<float>();
        var corrected = seam.AsSpan<float>();
        for (var y = 0; y < area.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = (int)((long)y * height / area.Height) * width;
            for (var x = 0; x < area.Width; x++)
            {
                var i = row + (int)((long)x * width / area.Width);
                if (d[i] == 0) continue; // keep the generated core byte for byte
                var a = (y + area.Top) * srcStride + 4 * (x + area.Left);
                var b = (y + area.Top) * dstStride + 4 * (x + area.Left);
                if (d[i] >= 6)
                {
                    src.Slice(a, 4).CopyTo(dst.Slice(b, 4));
                    continue;
                }
                var t = 1 - d[i] / 6;
                var w = t * t * (3 - 2 * t);
                for (var c = 0; c < 4; c++)
                {
                    var color = c == 3 ? dst[b+c] : Math.Min(dst[b+3], corrected[3*i+c] * 255);
                    var value = (1-w) * src[a+c] + w * (w * dst[b+c] + (1-w) * color);
                    dst[b+c] = (byte)Math.Clamp(MathF.Round(value), 0, 255);
                }
            }
        }
    }
}
