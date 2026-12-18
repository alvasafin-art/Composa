using Composa.Rendering;
using SkiaSharp;

namespace Composa.Vision;

/// <summary>Local, offline object selection and edge matting.</summary>
public static class LocalSelectionRuntime
{
    private static readonly SemaphoreSlim selectionGate = new(1, 1);
    private static readonly SemaphoreSlim mattingGate = new(1, 1);
    private static MediaPipeSelection? segmenter;
    private static (string Path, long Length, DateTime Updated) loadedModel;

    // The optional Linux GPU worker still uses Python. These models use native ONNX Runtime instead.
    internal static bool PreferNativeGpu => OperatingSystem.IsWindows() && ModelRunner.PreferGpu;

    public static string? MattingDevice => CanMatte ? ModelRunner.DeviceFor(LocalSelectionModels.Matting, PreferNativeGpu) : null;
    public static bool CanSelect => MediaPipeSelection.IsAvailable && LocalSelectionModels.MagicTouch.IsInstalled;
    public static bool CanMatte => ModelRunner.CanRun(LocalSelectionModels.Matting);

    internal static FileInfo RequireMagicTouch()
    {
        if (!MediaPipeSelection.IsAvailable)
            throw new InvalidOperationException("The MediaPipe library is missing or could not load.");
        var file = new FileInfo(LocalSelectionModels.MagicTouch.Path);
        if (!file.Exists || file.Length != LocalSelectionModels.MagicTouch.Bytes)
            throw new InvalidOperationException("Install MagicTouch V2 INT8 in AI Settings → Models.");
        return file;
    }

    internal static SKBitmap Segment(SKBitmap source, SKPointI? point, SKRectI? box, CancellationToken cancellation)
    {
        var scale = Math.Min(1.0, 1200.0 / Math.Max(source.Width, source.Height));
        var width = Math.Max(1, (int)Math.Round(source.Width * scale));
        var height = Math.Max(1, (int)Math.Round(source.Height * scale));
        using var display = Pixels.IsSrgb8(source) ? null : Pixels.DisplayCopy(source);
        using var input = width == source.Width && height == source.Height ? null : Pixels.NewColor(width, height);
        if (input != null)
        {
            using var canvas = new SKCanvas(input);
            canvas.DrawImage(Pixels.ImageOf(display ?? source), SKRect.Create(width, height), new SKSamplingOptions(SKFilterMode.Linear));
        }

        // Normalize against the original bounds so resizing cannot move the prompt.
        var modelInput = input ?? display ?? source;
        selectionGate.Wait(cancellation);
        try
        {
            var model = LocalSelectionModels.MagicTouch;
            var file = RequireMagicTouch();
            var stamp = (file.FullName, file.Length, file.LastWriteTimeUtc);
            if (segmenter == null || loadedModel != stamp)
            {
                if (!model.Verify())
                    throw new InvalidDataException("MagicTouch V2 INT8 failed its checksum. Reinstall it in AI Settings → Models.");
                cancellation.ThrowIfCancellationRequested();
                var replacement = new MediaPipeSelection(file.FullName);
                segmenter?.Dispose();
                segmenter = replacement;
                loadedModel = stamp;
            }

            var reduced = segmenter.Segment(modelInput, source.Width, source.Height, point, box, cancellation);
            if (input == null) return reduced;
            using (reduced)
            {
                var result = Pixels.NewMask(source.Width, source.Height);
                using var canvas = new SKCanvas(result);
                canvas.DrawImage(Pixels.ImageOf(reduced), SKRect.Create(result.Width, result.Height), new SKSamplingOptions(SKFilterMode.Nearest));
                return result;
            }
        }
        finally { selectionGate.Release(); }
    }

    internal static SKBitmap Matte(SKBitmap image, CancellationToken cancellation)
    {
        mattingGate.Wait(cancellation);
        try { return LocalSelectionGeometry.PredictForeground(image, LocalSelectionModels.Matting, cancellation); }
        finally { mattingGate.Release(); }
    }

    public static void Shutdown()
    {
        selectionGate.Wait();
        try
        {
            segmenter?.Dispose();
            segmenter = null;
        }
        finally { selectionGate.Release(); }
    }
}