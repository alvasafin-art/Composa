using Avalonia.Input;
using Composa.ColorManagement;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed partial class CanvasView
{
    private sealed class ArtboardCopyGesture(Artboard source, IPointer pointer, string name)
    {
        internal Artboard Source { get; } = source;
        internal IPointer Pointer { get; } = pointer;
        internal string Name { get; } = name;
        internal bool Visible;
        internal ViewportImage? Preview;
        internal CancellationTokenSource? Cancellation;
    }

    private sealed record ArtboardCopyOverlay(SKRect Bounds, SKPoint Source, string Name, string Hint, ViewportImage? Image);
    private ArtboardCopyGesture? artboardCopy;
    internal bool ArtboardCopyPreviewReady => artboardCopy?.Preview != null;
    internal SKRect? ArtboardCopyPreviewBounds => ArtboardCopyBounds(session?.ActiveArtboard);

    private void BeginArtboardCopy(Artboard board, IPointer pointer)
    {
        var suffix = " " + Locale.T("— copy");
        var name = board.Name;
        if (name.Length + suffix.Length > Artboard.MaxNameLength)
        {
            var length = Artboard.MaxNameLength - suffix.Length;
            if (char.IsHighSurrogate(name[length - 1])) length--;
            name = name[..length].TrimEnd();
        }
        artboardCopy = new(board, pointer, name + suffix);
        drag = Drag.ArtboardCopy;
        UpdateCursor();
    }

    private void UpdateArtboardCopy()
    {
        if (artboardCopy is not { Visible: false } copy || Distance(pressScreen, cursorScreen) <= 2) return;
        copy.Visible = true;
        StartArtboardCopyPreview(copy);
    }

    private async void StartArtboardCopyPreview(ArtboardCopyGesture copy)
    {
        SKBitmap? bitmap = null;
        using var cancellation = new CancellationTokenSource();
        copy.Cancellation = cancellation;
        try
        {
            var snapshot = copy.Source.Contents.Clone();
            var profile = DisplayProfile;
            bitmap = await Task.Run(() => RenderArtboardCopy(snapshot, profile, cancellation.Token), cancellation.Token);
            if (artboardCopy != copy) return;
            copy.Preview = new ViewportImage(bitmap, ownsPixels: true);
            bitmap = null;
            InvalidateCanvas();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or OutOfMemoryException)
        {
            System.Diagnostics.Trace.WriteLine(error);
        }
        finally { copy.Cancellation = null; bitmap?.Dispose(); }
    }

    private static SKBitmap RenderArtboardCopy(Document document, RgbProfile profile, CancellationToken token)
    {
        const int longestSide = 512;
        var scale = Math.Min(1f, longestSide / (float)Math.Max(document.Width, document.Height));
        var width = Math.Max(1, (int)Math.Ceiling(document.Width * (double)scale));
        var height = Math.Max(1, (int)Math.Ceiling(document.Height * (double)scale));
        var bitmap = Pixels.NewWorkingColor(width, height, ColorDepth.Eight, profile);
        try
        {
            DocumentRenderer.Render(document, bitmap, SKRectI.Create(width, height), new RenderView(scale, SKPoint.Empty), new() { Cancellation = token });
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    private SKPointI ArtboardCopyPosition(Artboard source, SKPoint end)
    {
        var offset = end - pressDocument;
        return new(Limit(source.X + offset.X), Limit(source.Y + offset.Y));

        static int Limit(float value) => (int)Math.Clamp(Math.Round(value), -Artboard.MaxPosition, Artboard.MaxPosition);
    }

    private void FinishArtboardCopy(SKPoint end, bool moved)
    {
        var copy = artboardCopy;
        ClearArtboardCopy();
        if (copy != null && moved && session != null)
        {
            var position = ArtboardCopyPosition(copy.Source, end);
            try { session.DuplicateArtboard(copy.Source.Id, copy.Name, position.X, position.Y, keepLayerSelection: false); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            { Problem?.Invoke(Locale.Message(error.Message)); }
        }
        InvalidateCanvas();
    }

    private void ClearArtboardCopy()
    {
        if (artboardCopy is not { } copy) return;
        artboardCopy = null;
        copy.Cancellation?.Cancel();
        copy.Preview?.Release();
        if (drag == Drag.ArtboardCopy) drag = Drag.None;
        if (copy.Pointer.Captured == this) copy.Pointer.Capture(null);
        UpdateCursor();
    }

    private SKRect? ArtboardCopyBounds(Artboard? active)
    {
        if (active == null || artboardCopy is not { Visible: true } copy) return null;
        var position = ArtboardCopyPosition(copy.Source, currentDocument);
        return SKRect.Create(position.X - active.X, position.Y - active.Y, copy.Source.Contents.Width, copy.Source.Contents.Height);
    }

    private ArtboardCopyOverlay? CaptureArtboardCopy(SKMatrix view, Artboard? active)
    {
        if (ArtboardCopyBounds(active) is not { } bounds || artboardCopy is not { } copy || active == null) return null;
        var a = copy.Source;
        var screen = view.MapRect(bounds);
        var source = view.MapPoint(new SKPoint(a.X - active.X, a.Y - active.Y));
        copy.Preview?.Retain();
        return new(screen, source, copy.Name, Locale.T("Duplicate Artboard"), copy.Preview);
    }

    private static void DrawArtboardCopy(SKCanvas target, ArtboardCopyOverlay copy, SKFont font, SKColor accent)
    {
        var (bounds, source, title, hint, image) = copy;
        var end = new SKPoint(bounds.Left, bounds.Top - 36);
        var middle = (source.X + end.X) / 2;
        source.Y -= 13;
        using var path = new SKPath();
        path.MoveTo(source);
        path.LineTo(middle, source.Y);
        path.LineTo(middle, end.Y);
        path.LineTo(end);
        using var dash = SKPathEffect.CreateDash([3, 3], 0);
        using var paint = new SKPaint { Color = accent, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1, PathEffect = dash };
        target.DrawPath(path, paint);
        paint.PathEffect = null;
        paint.Style = SKPaintStyle.Fill;

        if (image != null)
        {
            DrawCheckerboard(target, bounds);
            target.DrawImage(image.Image, bounds, new SKSamplingOptions(SKFilterMode.Linear));
        }
        target.DrawText(title, bounds.Left, bounds.Top - 5, SKTextAlign.Left, font, paint);

        var text = "Alt   " + hint;
        paint.Color = Palette.PanelRaised.Color.ToSkia();
        target.DrawRoundRect(SKRect.Create(bounds.Left + 8, bounds.Top - 49, font.MeasureText(text) + 18, 25), 6, 6, paint);
        paint.Color = Palette.Foreground.Color.ToSkia();
        target.DrawText(text, bounds.Left + 17, bounds.Top - 32, SKTextAlign.Left, font, paint);
    }

    private static void DrawArtboardFrame(SKCanvas target, SKRect rect, SKColor accent, bool edgeHandles = false)
    {
        using var paint = new SKPaint { Color = accent, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
        target.DrawRect(rect, paint);
        paint.Style = SKPaintStyle.Fill;
        target.DrawRect(SKRect.Create(rect.Left - 2, rect.Top - 2, 4, 4), paint);
        target.DrawRect(SKRect.Create(rect.Right - 2, rect.Top - 2, 4, 4), paint);
        target.DrawRect(SKRect.Create(rect.Left - 2, rect.Bottom - 2, 4, 4), paint);
        if (!edgeHandles) return;
        target.DrawRect(SKRect.Create(rect.MidX - 2, rect.Top - 2, 4, 4), paint);
        target.DrawRect(SKRect.Create(rect.MidX - 2, rect.Bottom - 2, 4, 4), paint);
        target.DrawRect(SKRect.Create(rect.Left - 2, rect.MidY - 2, 4, 4), paint);
        target.DrawRect(SKRect.Create(rect.Right - 2, rect.MidY - 2, 4, 4), paint);
        target.DrawRect(SKRect.Create(rect.Right - 2, rect.Bottom - 2, 4, 4), paint);
    }
}
