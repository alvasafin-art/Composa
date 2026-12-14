using System.Diagnostics;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace Composa.App.Tests;

// Test-only, last sibling of the window's existing content. It draws nothing and
// observes the final native raster after the canvas and its live preview children.
// Unlike waiting for a forced commit on UI, this timestamp cannot include later
// input dispatched by the headless platform's nested commit-wait loop.
internal sealed class CanvasNativeFrameProbe(MainWindow window) : Control
{
    private string? latest;
    internal string Latest => Volatile.Read(ref latest) ?? throw new InvalidOperationException("No native canvas frame");
    internal Exception? Error;
    internal Action<long, string>? Presented = null;
    internal SKRectI? Sample;
    internal int Frames;
    internal long LastAt;
    internal long ReadbackTicks;
    private readonly object readbackGate = new();
    private bool reuseReadback = Environment.GetEnvironmentVariable("COMPOSA_TIMED_READBACK") == "reuse";
    private SKBitmap? readback;

    internal void ReleaseReadback()
    {
        lock (readbackGate)
        {
            reuseReadback = false;
            readback?.Dispose();
            readback = null;
        }
    }

    private string HashFrame(SKSurface surface, SKRectI crop)
    {
        var info = new SKImageInfo(crop.Width, crop.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        lock (readbackGate)
        {
            if (reuseReadback)
            {
                if (readback == null || readback.Width != info.Width || readback.Height != info.Height)
                {
                    readback?.Dispose();
                    readback = new SKBitmap(info);
                }
                return Read(readback);
            }
            using var bitmap = new SKBitmap(info);
            return Read(bitmap);
        }

        string Read(SKBitmap bitmap)
        {
            if (!surface.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, crop.Left, crop.Top))
                throw new InvalidOperationException("Native canvas readback failed");
            return Convert.ToHexString(SHA256.HashData(bitmap.GetPixelSpan()));
        }
    }
    public override void Render(DrawingContext context)
    {
        var p = window.Canvas.TranslatePoint(default, window)!.Value; var scaling = window.RenderScaling;
        var crop = new SKRectI((int)Math.Round(p.X * scaling), (int)Math.Round(p.Y * scaling),
            (int)Math.Round((p.X + window.Canvas.Bounds.Width) * scaling), (int)Math.Round((p.Y + window.Canvas.Bounds.Height) * scaling));
        context.Custom(new Operation(new(Bounds.Size), Sample ?? crop, this));
    }
    private sealed class Operation(Rect bounds, SKRectI crop, CanvasNativeFrameProbe owner) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point point) => false;
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }
        public void Render(ImmediateDrawingContext context)
        {
            if (crop.IsEmpty) return;
            try
            {
                var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>() ?? throw new InvalidOperationException("No native Skia lease");
                using var lease = feature.Lease();
                var surface = lease.SkCanvas.Surface ?? throw new InvalidOperationException("The final probe needs a raster surface");
                var at = Stopwatch.GetTimestamp();
                var hash = owner.HashFrame(surface, crop);
                Interlocked.Add(ref owner.ReadbackTicks, Stopwatch.GetTimestamp() - at);
                Volatile.Write(ref owner.latest, hash); Interlocked.Exchange(ref owner.LastAt, at); Interlocked.Increment(ref owner.Frames);
                Volatile.Read(ref owner.Presented)?.Invoke(at, hash);
            }
            catch (Exception error) { owner.Error = error; }
        }
    }
    internal static CanvasNativeFrameProbe Install(MainWindow window)
    {
        var content = (Control)window.Content!; window.Content = null;
        var probe = new CanvasNativeFrameProbe(window) { IsHitTestVisible = false, ZIndex = int.MaxValue };
        window.Content = new Panel { Children = { content, probe } };
        return probe;
    }
}
