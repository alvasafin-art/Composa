using System.Diagnostics;
using Avalonia.Input;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Controls;

internal enum CameraCanvasTool { Move, Orbit, Anchor, Horizon, VanishFirstA, VanishFirstB, VanishSecondA, VanishSecondB, Measure }

public sealed partial class CanvasView
{
    private CameraCanvasTool cameraTool;
    private int cameraWidth;
    private int cameraHeight;
    private SceneCameraPose? cameraPose;
    internal bool CameraEditBusy { get; set; }
    private SceneCameraPose? cameraStart;
    private SKPoint cameraAnchor;
    private SKPoint? cameraLineStart;
    private SKBitmap? cameraMissing;
    private ViewportImage? cameraGestureImage;
    private ViewportImage? cameraGesturePinned;
    private SKBitmap? cameraPinnedPixels;
    private CameraGesturePaint? cameraGesturePaint;
    internal sealed class CameraGesturePaint(long order, long queued)
    {
        private long firstPaint;
        private long started, computed, adopted;
        private long baked, prepared, cacheStarted, cacheFinished, submitted, drawing, imageDrawn;
        public long BakedAt => Volatile.Read(ref baked);
        public long PreparedAt => Volatile.Read(ref prepared);
        public long CacheStartedAt => Volatile.Read(ref cacheStarted);
        public long CacheFinishedAt => Volatile.Read(ref cacheFinished);
        public long SubmittedAt => Volatile.Read(ref submitted);
        public long DrawingAt => Volatile.Read(ref drawing);
        public long ImageDrawnAt => Volatile.Read(ref imageDrawn);
        public void ModelBaked() => Volatile.Write(ref baked, Stopwatch.GetTimestamp());
        public void ModelPrepare() => First(ref prepared);
        public void ModelCacheStart() => First(ref cacheStarted);
        public void ModelCacheEnd() => First(ref cacheFinished);
        public void ModelSubmit() => First(ref submitted);
        public void ModelDraw() => First(ref drawing);
        public void ModelImageDrawn() => First(ref imageDrawn);
        private static void First(ref long stamp) =>
            Interlocked.CompareExchange(ref stamp, Stopwatch.GetTimestamp(), 0);
        public long Order { get; } = order;
        public long QueuedAt { get; } = queued;
        public long StartedAt => Volatile.Read(ref started);
        public long ComputedAt => Volatile.Read(ref computed);
        public long AdoptedAt => Volatile.Read(ref adopted);
        public long PaintedAt => Volatile.Read(ref firstPaint);
        public void BeginRender() => Volatile.Write(ref started, Stopwatch.GetTimestamp());
        public void EndRender() => Volatile.Write(ref computed, Stopwatch.GetTimestamp());
        public void Adopt() => Volatile.Write(ref adopted, Stopwatch.GetTimestamp());
        public double? Milliseconds
        {
            get
            {
                var painted = Volatile.Read(ref firstPaint);
                return painted == 0 ? null : Stopwatch.GetElapsedTime(QueuedAt, painted).TotalMilliseconds;
            }
        }
        public void Mark() => Interlocked.CompareExchange(ref firstPaint, Stopwatch.GetTimestamp(), 0);
    }
    internal CameraGesturePaint? LatestCameraPaint => cameraGesturePaint;
    private SKRect cameraGestureSource;
    internal SKPoint CameraHandleDocumentPosition => cameraAnchor;
    internal Action<bool>? CameraGestureChanged;
    internal Action<SKPoint>? CameraPoint;
    internal Action<SceneCameraPose>? CameraChanged;
    internal Action<bool>? CameraFinished;

    internal void ShowCameraEdit(SceneCameraPose? pose, CameraCanvasTool tool = CameraCanvasTool.Move,
        SKPoint anchor = default, SKPoint? lineStart = null, SKBitmap? mask = null, int width = 0, int height = 0)
    {
        cameraPose = pose;
        cameraTool = tool;
        cameraAnchor = anchor;
        cameraLineStart = lineStart;
        cameraMissing = mask;
        cameraWidth = width;
        cameraHeight = height;
        InvalidateCanvas();
        UpdateCursor();
    }

    internal void ShowCameraGestureImage(SKBitmap? pixels, SKBitmap? pinned = null, CameraGesturePaint? timing = null)
    {
        if (cameraGestureImage == null && pixels == null) return;
        cameraGestureImage?.Release();
        cameraGestureImage = pixels == null ? null : new ViewportImage(pixels);
        cameraGestureSource = pixels == null ? default : pixels.Info.Rect;
        cameraGesturePaint = timing;
        if (!ReferenceEquals(cameraPinnedPixels, pinned))
        {
            cameraGesturePinned?.Release();
            cameraPinnedPixels = pinned;
            cameraGesturePinned = pinned == null ? null : new ViewportImage(pinned);
        }
        InvalidateCanvas();
    }

    private void BeginCameraPointer()
    {
        if (cameraPose == null || CameraEditBusy) return;
        if (cameraTool is CameraCanvasTool.Move or CameraCanvasTool.Orbit)
        {
            cameraStart = cameraPose;
            drag = Drag.SceneCamera;
            CameraGestureChanged?.Invoke(true);
            return;
        }
        if (pressDocument.X >= 0 && pressDocument.X <= cameraWidth && pressDocument.Y >= 0 && pressDocument.Y <= cameraHeight)
            CameraPoint?.Invoke(new(pressDocument.X / cameraWidth, pressDocument.Y / cameraHeight));
    }

    private void ContinueCameraPointer(SKPoint to)
    {
        if (cameraStart is not { } original || cameraWidth <= 0 || cameraHeight <= 0) return;
        var delta = to - pressDocument;
        if (cameraTool == CameraCanvasTool.Orbit)
            CameraChanged?.Invoke(original with { Yaw = original.Yaw + 60 * delta.X / cameraWidth, Pitch = original.Pitch - 60 * delta.Y / cameraHeight });
        else CameraChanged?.Invoke(original with { X = original.X - delta.X / cameraWidth, Y = original.Y - delta.Y / cameraHeight });
    }

    private void EndCameraPointer(bool keep)
    {
        if (cameraStart == null) return;
        if (!keep) CameraChanged?.Invoke(cameraStart);
        cameraStart = null;
        CameraGestureChanged?.Invoke(false);
    }

    private bool HandleCameraKey(KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            if (drag == Drag.SceneCamera) CancelInteraction();
            else CameraFinished?.Invoke(false);
            return true;
        }
        if (args.Key == Key.Enter && !IsDragging) { CameraFinished?.Invoke(true); return true; }
        return false;
    }

    private void CaptureCameraOverlay(List<Action<SKCanvas>> steps, SKMatrix view, float hair)
    {
        if (cameraPose == null) return;
        var coverage = cameraMissing;
        var mask = coverage == null ? null : Pixels.ImageOf(coverage);
        var frame = view.MapRect(new SKRect(0, 0, cameraWidth, cameraHeight));
        var anchor = view.MapPoint(cameraAnchor);
        var cal = cameraPose.Calibration;
        var lines = new[] { cal.Horizon, cal.FirstA, cal.FirstB, cal.SecondA, cal.SecondB, cal.KnownSegment };
        var first = cameraLineStart;
        var pointer = view.MapPoint(currentDocument);
        var active = cameraTool;
        SKPoint Point(SKPoint normalized) => view.MapPoint(new(normalized.X * cameraWidth, normalized.Y * cameraHeight));
        var positions = lines.Select(line => line is { } value ? (Point(value.A), Point(value.B)) : ((SKPoint, SKPoint)?)null).ToArray();
        var lineStart = first is { } p ? Point(p) : (SKPoint?)null;
        steps.Add(canvas =>
        {
            if (mask != null)
            {
                canvas.Save();
                canvas.ClipRect(frame);
                canvas.SaveLayer(frame, null);
                using var pattern = new SKPaint { Color = new SKColor(221, 44, 160, 94) };
                canvas.DrawRect(frame, pattern);
                pattern.Color = new SKColor(252, 104, 206, 175);
                pattern.StrokeWidth = 1.5f * hair;
                var clip = canvas.LocalClipBounds;
                for (var x = clip.Left - clip.Height; x < clip.Right; x += 8 * hair)
                    canvas.DrawLine(x, clip.Bottom, x + clip.Height, clip.Top, pattern);
                using var alpha = new SKPaint { BlendMode = SKBlendMode.DstIn };
                canvas.DrawImage(mask, frame, new SKSamplingOptions(SKFilterMode.Nearest), alpha);
                canvas.Restore();
                canvas.Restore();
                GC.KeepAlive(coverage);
            }
            using var halo = new SKPaint { Color = new SKColor(10, 20, 32), StrokeWidth = 4 * hair, IsAntialias = true, Style = SKPaintStyle.Stroke };
            using var line = new SKPaint { Color = Accent, StrokeWidth = 1.4f * hair, IsAntialias = true, Style = SKPaintStyle.Stroke };
            canvas.DrawCircle(anchor, 9 * hair, halo);
            canvas.DrawCircle(anchor, 9 * hair, line);
            canvas.DrawLine(anchor.X - 13 * hair, anchor.Y, anchor.X + 13 * hair, anchor.Y, line);
            canvas.DrawLine(anchor.X, anchor.Y - 13 * hair, anchor.X, anchor.Y + 13 * hair, line);
            if (active is CameraCanvasTool.Move or CameraCanvasTool.Orbit) return;
            for (var i = 0; i < positions.Length; i++)
            {
                if (positions[i] is not { } guide) continue;
                line.Color = i switch
                {
                    0 => SKColors.White,
                    1 or 2 => new SKColor(86, 202, 251),
                    3 or 4 => new SKColor(175, 139, 255),
                    _ => new SKColor(247, 190, 86)
                };
                canvas.DrawLine(guide.Item1, guide.Item2, halo);
                canvas.DrawLine(guide.Item1, guide.Item2, line);
            }
            if (lineStart is not { } start) return;
            line.Color = SKColors.White;
            canvas.DrawCircle(start, 4 * hair, line);
            canvas.DrawLine(start, pointer, line);
        });
    }
}
