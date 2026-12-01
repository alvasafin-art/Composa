using System.Runtime.InteropServices;
using Composa.Rendering;
using Composa.Selections;
using SkiaSharp;

namespace Composa.Vision;

/// <summary>Builds a three-state ViTMatte guide from a soft object proposal.</summary>
internal static class DesktopDepthTrimap
{
    internal static SKBitmap Build(SKBitmap image, SKBitmap proposal, CancellationToken cancellation = default)
    {
        if (proposal.ColorType != SKColorType.Alpha8) throw new ArgumentException("A soft proposal must be Alpha8.", nameof(proposal));
        int width = proposal.Width, height = proposal.Height;
        var p = new byte[checked(width * height)];
        for (int y = 0; y < height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            Marshal.Copy(proposal.GetPixels() + y * proposal.RowBytes, p, y * width, width);
        }

        if (image.Width != width || image.Height != height)
            throw new ArgumentException("Guide and soft proposal must share a grid.", nameof(image));
        var complexity = Complexity(image, p, width, height, cancellation);
        int longest = Math.Max(width, height);
        int narrow = Math.Clamp((int)Math.Round(longest * .009), 6, 26);
        int broad = Math.Clamp(longest / 62, narrow + 3, 40);
        var towardSubject = Distance(p, width, height, threshold: 106, upper: true, broad, cancellation);
        var towardBackground = Distance(p, width, height, threshold: 35, upper: false, broad, cancellation);
        var towardFirmSubject = Distance(p, width, height, threshold: 128, upper: true, broad, cancellation);
        var towardFirmBackground = Distance(p, width, height, threshold: 127, upper: false, broad, cancellation);
        var marks = Pixels.NewMask(width, height);
        var row = new byte[width];
        try
        {
            for (int y = 0; y < height; y++)
            {
                cancellation.ThrowIfCancellationRequested();
                for (int x = 0; x < width; x++)
                {
                    int i = y * width + x, probability = p[i];
                    var texture = Math.Clamp((complexity[i] - 17f) / 29f, 0, 1);
                    int edgeBand = narrow + (int)MathF.Round((broad - narrow) * texture);
                    bool porous = texture >= .35f;
                    bool nearCleanContour = towardFirmSubject[i] <= 3 * narrow
                                         && towardFirmBackground[i] <= 3 * narrow;
                    bool softSupport = porous && probability >= 20 && towardSubject[i] <= 3 * edgeBand;
                    bool internalGap = porous && towardFirmSubject[i] <= 3 * edgeBand
                                               && towardBackground[i] <= 3 * narrow;
                    bool definiteForeground = towardFirmBackground[i] > 3 * narrow
                                               && (!porous || probability >= 244);
                    var label = definiteForeground ? MattingMark.Foreground
                        : nearCleanContour || softSupport || internalGap ? MattingMark.Unknown
                        : MattingMark.Background;
                    row[x] = (byte)label;
                }
                Marshal.Copy(row, 0, marks.GetPixels() + y * marks.RowBytes, width);
            }
            Pixels.Invalidate(marks);
            return marks;
        }
        catch { marks.Dispose(); throw; }
    }

    private static byte[] Complexity(SKBitmap image, byte[] proposal, int width, int height,
        CancellationToken cancellation)
    {
        var luma = new byte[proposal.Length];
        var guide = new PixelBuffer(image);
        for (int y = 0; y < height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                var pixel = guide.Read(x, y).Straight;
                luma[y * width + x] = (byte)Math.Clamp((int)MathF.Round(
                    255 * (.2126f * pixel.R + .7152f * pixel.G + .0722f * pixel.B)), 0, 255);
            }
        }

        // A straight silhouette has one crossing per scanline. Repeated
        // local extrema and a genuinely fractional proposal raise the score.
        int integralStride = width + 1;
        var totals = new int[checked(integralStride * (height + 1))];
        for (int y = 0; y < height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            int sum = 0;
            int top = Math.Max(0, y - 1) * width;
            int bottom = Math.Min(height - 1, y + 1) * width;
            for (int x = 0; x < width; x++)
            {
                int i = y * width + x;
                int left = Math.Max(x - 1, 0), right = Math.Min(x + 1, width - 1);
                int center = luma[i];
                int ridgeX = Math.Abs(2 * center - luma[y * width + left] - luma[y * width + right]);
                int ridgeY = Math.Abs(2 * center - luma[top + x] - luma[bottom + x]);
                int entropy = Math.Min(proposal[i], 255 - proposal[i]);
                sum += Math.Min(80, ridgeX + ridgeY) + entropy / 4;
                totals[(y + 1) * integralStride + x + 1] = totals[y * integralStride + x + 1] + sum;
            }
        }

        var scores = new byte[proposal.Length];
        const int radius = 4;
        for (int y = 0; y < height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            int top = Math.Max(0, y - radius), bottom = Math.Min(height, y + radius + 1);
            for (int x = 0; x < width; x++)
            {
                int l = Math.Max(0, x - radius), r = Math.Min(width, x + radius + 1);
                int count = (r - l) * (bottom - top);
                int sum = totals[bottom * integralStride + r] - totals[top * integralStride + r]
                        - totals[bottom * integralStride + l] + totals[top * integralStride + l];
                scores[y * width + x] = (byte)(sum / count);
            }
        }
        return scores;
    }

    private static byte[] Distance(byte[] probabilities, int width, int height, int threshold,
        bool upper, int radius, CancellationToken cancellation)
    {
        int cap = 3 * (1 + radius) + 1;
        var distance = new byte[probabilities.Length];
        for (int i = 0; i < distance.Length; i++)
            distance[i] = (upper ? probabilities[i] >= threshold : probabilities[i] <= threshold) ? (byte)0 : (byte)cap;
        // Chamfer distances, with costs 3 for axial and 4 for diagonal moves.
        for (int pass = 0; pass < 2; pass++)
        {
            int direction = pass == 0 ? 1 : -1;
            for (int y = pass == 0 ? 0 : height - 1; y >= 0 && y < height; y += direction)
            {
                cancellation.ThrowIfCancellationRequested();
                int previousY = y - direction;
                for (int x = pass == 0 ? 0 : width - 1; x >= 0 && x < width; x += direction)
                {
                    int i = y * width + x, previousX = x - direction;
                    int next = distance[i];
                    if (next == 0) continue;
                    if ((uint)previousX < width) next = Math.Min(next, distance[y * width + previousX] + 3);
                    if ((uint)previousY < height)
                    {
                        int previous = previousY * width + x;
                        next = Math.Min(next, distance[previous] + 3);
                        if (x > 0) next = Math.Min(next, distance[previous - 1] + 4);
                        if (x + 1 < width) next = Math.Min(next, distance[previous + 1] + 4);
                    }
                    distance[i] = (byte)next;
                }
            }
        }
        return distance;
    }
}
