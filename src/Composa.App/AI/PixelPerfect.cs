using Composa.AI;
using Composa.Rendering;
using OpenCvSharp;
using SkiaSharp;

namespace Composa.App.AI;

/// <summary>Composa Auto. Work on the unpadded edit, before applying a layer mask.</summary>
internal static partial class PixelPerfect
{
    private const float SeamWidth = 6;
    private const float ReconstructedSeamWidth = 24;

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
            var reconstructionWidth = Math.Max(SeamWidth, ReconstructedSeamWidth * (float)scale);
            using var background = BackgroundCorrection(a, b, distance, reconstructionWidth, token);
            using var corrected = offset == Scalar.All(0) ? null : new Mat();
            if (corrected != null)
            {
                Cv2.Subtract(lab, offset, lab);
                Cv2.CvtColor(lab, corrected, ColorConversionCodes.Lab2RGB);
            }
            Composite(original, generated, area, distance, b, corrected, background,
                background == null ? SeamWidth : reconstructionWidth, token);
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

    private static void Composite(SKBitmap original, SKBitmap generated, SKRectI area, Mat distance,
        Mat analysisEdit, Mat? corrected, Mat? background, float transitionWidth, CancellationToken token)
    {
        var src = original.GetPixelSpan();
        var dst = generated.GetPixelSpan();
        int srcStride = original.RowBytes, dstStride = generated.RowBytes;
        var width = distance.Width;
        var height = distance.Height;
        var d = distance.AsSpan<float>();
        var analysis = analysisEdit.AsSpan<byte>();
        ReadOnlySpan<float> correctedRgb = corrected == null ? [] : corrected.AsSpan<float>();
        ReadOnlySpan<float> restoredRgb = background == null ? [] : background.AsSpan<float>();
        for (var y = 0; y < area.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = (int)((long)y * height / area.Height) * width;
            for (var x = 0; x < area.Width; x++)
            {
                var i = row + (int)((long)x * width / area.Width);
                var core = d[i] == 0;
                if (core && restoredRgb.IsEmpty) continue;
                var a = (y + area.Top) * srcStride + 4 * (x + area.Left);
                var b = (y + area.Top) * dstStride + 4 * (x + area.Left);
                if (d[i] >= transitionWidth)
                {
                    src.Slice(a, 4).CopyTo(dst.Slice(b, 4));
                    continue;
                }
                var opaque = src[a + 3] == 255 && dst[b + 3] == 255;
                int red = dst[b] - src[a], green = dst[b + 1] - src[a + 1], blue = dst[b + 2] - src[a + 2];
                var difference = MaxRgb(red, green, blue);
                var narrow = 1 - d[i] / SeamWidth;
                var mix = SmoothWeight(narrow);
                if (!restoredRgb.IsEmpty)
                {
                    mix = ReconstructionWeight(narrow);
                    if (opaque)
                    {
                        // Let matching background tones fade gradually. Strong disagreements
                        // already have a defined edit edge, which should not spread into the background.
                        var wider = SmoothWeight((12 - difference) / 6);
                        mix += (ReconstructionWeight(1 - d[i] / transitionWidth) - mix) * wider;
                    }
                }
                if (mix == 0)
                {
                    src.Slice(a, 4).CopyTo(dst.Slice(b, 4));
                    continue;
                }
                var w = mix;
                if (!core && !correctedRgb.IsEmpty && opaque)
                {
                    // Use the analysis image to estimate a correction, then only move along
                    // the full-resolution color difference toward the source.
                    var fraction = SourceFraction(red, green, blue, correctedRgb[3 * i] * 255 - analysis[4 * i],
                        correctedRgb[3 * i + 1] * 255 - analysis[4 * i + 1], correctedRgb[3 * i + 2] * 255 - analysis[4 * i + 2]);
                    w *= 1 - (1 - w) * fraction;
                }
                if (!restoredRgb.IsEmpty && opaque)
                {
                    var p = 3 * i;
                    var strength = SmoothWeight(MaxRgb(restoredRgb[p], restoredRgb[p + 1], restoredRgb[p + 2]) / 2);
                    var correction = mix * SmoothWeight(difference / 6);
                    if (strength > 0 && correction > 0)
                    {
                        w += (mix - w) * strength;
                        // Protect nearly matching background from extra darkening. Roll off
                        // larger lifts gradually so the old silhouette does not gain a new edge.
                        var agreement = SmoothWeight((16 - difference) / 8);
                        var correctionLuma = Luma(restoredRgb[p], restoredRgb[p + 1], restoredRgb[p + 2]);
                        if (agreement > 0 && correctionLuma != 0)
                        {
                            var inputDifference = Luma(red, green, blue);
                            var blended = w * inputDifference;
                            var tone = correction * correctionLuma;
                            if (tone < 0)
                                tone = Math.Max(tone, Math.Min(0, inputDifference) - blended);
                            else
                            {
                                var excess = Math.Max(0, blended + tone - Math.Max(0, inputDifference) - 2);
                                tone -= excess * excess / (excess + 3);
                            }
                            var limit = Math.Clamp(tone / correctionLuma, 0, correction);
                            correction += agreement * (limit - correction);
                        }
                        for (var c = 0; c < 3; c++)
                        {
                            var value = src[a + c] + w * (dst[b + c] - src[a + c]) + correction * restoredRgb[p + c];
                            dst[b + c] = (byte)Math.Clamp(MathF.Round(value), 0, 255);
                        }
                        continue;
                    }
                }
                if (core) continue;
                for (var c = 0; c < 4; c++)
                    dst[b + c] = (byte)MathF.Round(src[a + c] + w * (dst[b + c] - src[a + c]));
            }
        }
    }

    private static float SourceFraction(int red, int green, int blue, float correctionR, float correctionG, float correctionB)
    {
        var towardSource = -(red * correctionR + green * correctionG + blue * correctionB);
        return towardSource > 0 ? Math.Min(1, towardSource / (red * red + green * green + blue * blue)) : 0;
    }

    private static float Luma(float red, float green, float blue) => .2126f * red + .7152f * green + .0722f * blue;

    private static float ReconstructionWeight(float position)
    {
        var t = Math.Clamp(position, 0, 1);
        return t * t * t * (10 + t * (-15 + 6 * t));
    }
}
