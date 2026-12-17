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
            using var distance = ChangeDistance(a, b, token);
            if (distance == null) return;
            using var correction = BackgroundCorrection(a, b, distance, token);
            Composite(original, generated, area, distance, correction, token);
        }
        finally
        {
            GC.KeepAlive(original);
            Pixels.Invalidate(generated);
        }
    }

    private static Mat View(SKBitmap image, SKRectI area) => Mat.WrapPixelData(area.Height, area.Width,
        MatType.CV_8UC4, image.GetPixels() + area.Top * image.RowBytes + area.Left * 4, image.RowBytes);

    private static float Median(float[] values)
    {
        Array.Sort(values);
        return (values[(values.Length - 1) / 2] + values[values.Length / 2]) * .5f;
    }

    private static float MaxRgb(float r, float g, float b) => Math.Max(Math.Abs(r), Math.Max(Math.Abs(g), Math.Abs(b)));

    private static float SmoothWeight(float value)
    {
        var t = Math.Clamp(value, 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static void Composite(SKBitmap original, SKBitmap generated, SKRectI area, Mat distance,
        Mat correction, CancellationToken token)
    {
        var src = original.GetPixelSpan();
        var dst = generated.GetPixelSpan();
        var d = distance.AsSpan<float>();
        var field = correction.AsSpan<float>();
        for (var y = 0; y < area.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = (int)((long)y * distance.Height / area.Height) * distance.Width;
            for (var x = 0; x < area.Width; x++)
            {
                var i = row + (int)((long)x * distance.Width / area.Width);
                var a = (y + area.Top) * original.RowBytes + 4 * (x + area.Left);
                var b = (y + area.Top) * generated.RowBytes + 4 * (x + area.Left);
                if (d[i] >= Reach)
                {
                    src.Slice(a, 4).CopyTo(dst.Slice(b, 4));
                    continue;
                }

                var mix = SmoothWeight(1 - d[i] / Reach);
                if (src[a + 3] == 255 && dst[b + 3] == 255)
                {
                    // Use the full-resolution residual to trim the coarse support. Keep the
                    // interior continuous even where the old edge crosses the new tone.
                    int p = 3 * i;
                    float r = dst[b] - src[a], g = dst[b + 1] - src[a + 1], blue = dst[b + 2] - src[a + 2];
                    var difference = MaxRgb(r, g, blue);
                    var residual = MaxRgb(r + field[p], g + field[p + 1], blue + field[p + 2]);
                    // Do not deepen a soft shadow or tint identical pixels with
                    // an offset inferred from a different part of the surface.
                    if (difference == 0) continue;
                    var gain = residual > difference ? SmoothWeight(difference / 14) : 1;
                    var edge = SmoothWeight(d[i] / 3);
                    mix *= 1 - edge * (1 - SmoothWeight((Math.Min(difference, residual) - 5) / 15));
                    for (var c = 0; c < 3; c++)
                    {
                        var value = src[a + c] + mix * (dst[b + c] - src[a + c] + gain * field[p + c]);
                        dst[b + c] = (byte)Math.Clamp(MathF.Round(value), 0, 255);
                    }
                }
                else
                {
                    for (var c = 0; c < 4; c++)
                        dst[b + c] = (byte)MathF.Round(src[a + c] + mix * (dst[b + c] - src[a + c]));
                }
            }
        }
    }
}
