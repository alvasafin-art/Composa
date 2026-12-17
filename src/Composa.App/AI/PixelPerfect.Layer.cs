using Composa.AI;
using Composa.Editing;
using Composa.Rendering;
using Composa.Selections;
using SkiaSharp;

namespace Composa.App.AI;

internal static partial class PixelPerfect
{
    internal static AiOutput? CreateLayer(string name, SKBitmap finished, SKBitmap reference,
        SKBitmap? outputMask, CancellationToken token)
    {
        // Finishing has already blended the seam into the RGB pixels. At full
        // coverage those pixels reproduce the old result without another blend.
        using var coverage = AiResultPostprocessor.CompositedMask(finished, reference);
        if (outputMask != null && outputMask.Info.Size != finished.Info.Size)
            throw new ArgumentException("Pixel Perfect output coverage must match the edit frame.");

        var mask = coverage.GetPixelSpan();
        var rgba = finished.GetPixelSpan();
        ReadOnlySpan<byte> limit = outputMask == null ? [] : outputMask.GetPixelSpan();
        for (var y = 0; y < finished.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = mask.Slice(y * coverage.RowBytes, coverage.Width);
            var pixels = rgba.Slice(y * finished.RowBytes, finished.Width * 4);
            for (var x = 0; x < row.Length; x++)
            {
                if (pixels[x * 4 + 3] == 0) row[x] = 0;
                else if (row[x] != 0 && outputMask != null) row[x] = limit[y * outputMask.RowBytes + x];
            }
        }

        var bounds = SelectionMask.Bounds(coverage);
        if (bounds.IsEmpty) return null;

        using var imageView = new SKBitmap();
        using var maskView = new SKBitmap();
        if (!finished.ExtractSubset(imageView, bounds) || !coverage.ExtractSubset(maskView, bounds))
            throw new InvalidOperationException("Cannot extract the Pixel Perfect edit.");

        var cropped = Pixels.Clone(imageView);
        try
        {
            return new AiOutput(name, cropped, Pixels.Clone(maskView),
                Bounds: SKRect.Create(bounds.Left, bounds.Top, bounds.Width, bounds.Height));
        }
        catch
        {
            cropped.Dispose();
            throw;
        }
    }
}
