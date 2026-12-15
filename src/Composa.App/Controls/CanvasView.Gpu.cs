using Avalonia;
using Avalonia.Threading;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed partial class CanvasView
{
    private enum ViewportGraphics { Unknown, Software, Hardware }
    private int viewportGraphics;
    private bool acceleratedViewportVisible;
    private GRContext? rejectedViewportGraphics;
    private static readonly SKColorSpace ViewportSrgb = SKColorSpace.CreateSrgb();
    private DispatcherTimer? navigationPreview;
    private bool rescaleDuringNavigation, rescaledViewportVisible, scrolledReducedViewport;
    internal bool IsNavigating => drag is Drag.Pan or Drag.ZoomScrub || navigationPreview?.IsEnabled == true;

    internal bool? HardwareViewportAvailable => (ViewportGraphics)Volatile.Read(ref viewportGraphics) switch
    {
        ViewportGraphics.Hardware => true,
        ViewportGraphics.Software => false,
        _ => null
    };

    private bool DetectViewportGraphics(GRContext? graphics)
    {
        viewportSurface.CheckOwner(graphics);
        var available = graphics is { IsAbandoned: false } && !ReferenceEquals(graphics, rejectedViewportGraphics);
        Volatile.Write(ref viewportGraphics, (int)(available ? ViewportGraphics.Hardware : ViewportGraphics.Software));
        return available;
    }

    private void PreviewDuringNavigation(bool rescale = false)
    {
        rescaleDuringNavigation = rescale;
        if (!rescale && zoom >= 1)
        {
            navigationPreview?.Stop();
            return;
        }
        if (navigationPreview == null)
        {
            navigationPreview = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
            navigationPreview.Tick += FinishNavigationPreview;
        }
        // Pans and zooms can arrive as a sequence. Return to the precise raster
        // viewport once the sequence stops, outside the rendering callback.
        navigationPreview.Stop();
        navigationPreview.Start();
    }

    private void FinishNavigationPreview(object? sender, EventArgs args)
    {
        navigationPreview!.Stop();
        rescaleDuringNavigation = false;
        if (scrolledReducedViewport)
        {
            scrolledReducedViewport = false;
            viewStale = true;
            InvalidateCanvas();
            return;
        }
        if (acceleratedViewportVisible || rescaledViewportVisible) InvalidateCanvas();
    }

    private bool TryRescaleViewport(SKMatrix view, SKRect document, Size size, out SKRect source, out SKRect target)
    {
        source = target = default;
        if (!rescaleDuringNavigation || navigationPreview?.IsEnabled != true || session == null
            || viewCache == null || viewStale || !viewDirty.IsEmpty || pendingVisibility != null
            || !session.CanRetainVisibilityBands(new RenderView(viewKey.Scale, viewKey.Origin))
            || zoom == viewKey.Scale || viewKey.Scale < 1 && zoom > viewKey.Scale * 2
            || !view.TryInvert(out var inverse)) return false;
        var visible = SKRect.Intersect(document, inverse.MapRect(SKRect.Create((float)size.Width, (float)size.Height)));
        if (visible.IsEmpty) return false;

        var oldScale = viewKey.Scale;
        var oldOffset = reducedCacheOffset is { } offset
            ? new SKPoint((float)-offset.X, (float)-offset.Y) : new SKPoint(-viewKey.Origin.X * oldScale, -viewKey.Origin.Y * oldScale);
        var oldView = SKMatrix.CreateScale(oldScale, oldScale).PostConcat(SKMatrix.CreateTranslation(oldOffset.X, oldOffset.Y));
        var oldPixels = oldView.MapRect(visible);
        if (!SKRect.Create(viewKey.Width, viewKey.Height).Contains(oldPixels)) return false;
        source = oldPixels;
        target = view.MapRect(visible);
        return true;
    }

    private AcceleratedViewport? CaptureAcceleratedViewport(Size size, Point displayOrigin)
    {
        var movingLayer = drag == Drag.Transform;
        if (HardwareViewportAvailable != true || session == null || !displayProfile.Equals(RgbProfile.Srgb)
            || (!movingLayer && navigationPreview?.IsEnabled != true)) return null;

        var scaling = Scaling;
        var x = Math.Round(displayOrigin.X * scaling);
        var y = Math.Round(displayOrigin.Y * scaling);
        var left = (int)Math.Max(0, x);
        var top = (int)Math.Max(0, y);
        var right = (int)Math.Min(Math.Ceiling(size.Width * scaling), Math.Ceiling(x + session.Document.Width * zoom));
        var bottom = (int)Math.Min(Math.Ceiling(size.Height * scaling), Math.Ceiling(y + session.Document.Height * zoom));
        var width = right - left;
        var height = bottom - top;
        if (width <= 0 || height <= 0 || (long)width * height is < 160_000 or > 8_000_000) return null;

        // An existing exact frame costs one image draw when a pan stays inside its padding.
        if (!viewStale && viewDirty.IsEmpty && pendingVisibility == null && viewKey.Scale == (float)zoom && reducedCacheOffset is { } cached
            && x + cached.X <= left && y + cached.Y <= top
            && x + cached.X + viewKey.Width >= right && y + cached.Y + viewKey.Height >= bottom) return null;

        var mapping = new RenderView((float)zoom, new SKPoint((float)((left - x) / zoom), (float)((top - y) / zoom)))
        {
            OutputOffset = new SKPoint((float)(x - left), (float)(y - top))
        };
#if CANVAS_PERFORMANCE
        var capture = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        var scene = session.CaptureGpuViewport(new SKSizeI(width, height), mapping, movingLayer);
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted(scene == null ? "Skia scene fallback" : "Skia scene capture", capture);
#endif
        if (scene == null) return null;

        var target = new SKRect((float)(left / scaling), (float)(top / scaling), (float)(right / scaling), (float)(bottom / scaling));
        return new AcceleratedViewport(viewportSurface, scene, new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul, ViewportSrgb), target);
    }

    private ViewportSurface viewportSurface = new();

    // Only the composition thread owns these objects. The snapshot stays on this context and
    // its storage is reused by the surface after the snapshot is released.
    internal sealed class ViewportSurface
    {
        private SKSurface? surface, backdropSurface;
        private SKImage? frame, backdrop, recentView;
        private DocumentRenderer.ViewportFrameKey? lastFrame, backdropFrame, recentViewKey;
        private SKImageInfo format, recentViewFormat;
        private GRContext? owner;

        internal void CheckOwner(GRContext? graphics)
        {
            if (ReferenceEquals(graphics, owner) && graphics?.IsAbandoned != true) return;
            Reset();
        }

        internal SKImage? DrawTexture(SKImageInfo info, GRContext? context, DocumentRenderer.ViewportScene scene)
        {
            if (context is not { IsAbandoned: false }) return null;
            if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > 8_000_000) return null;
            if (!ReferenceEquals(context, owner)) Reset();
            if (format == info && frame != null && lastFrame != null && scene.Matches(lastFrame)) return frame;
            if (recentViewFormat == info && recentView != null && recentViewKey != null && scene.Matches(recentViewKey))
                return recentView;

            var matching = format == info && lastFrame != null ? scene.CommonPrefixLength(lastFrame) : 0;
            if (frame != null && lastFrame != null && (format != info || !scene.HasSameMapping(lastFrame)))
            {
                // Preserve one previous mapping for back-and-forth navigation. Content
                // edits on the same grid continue to reuse the primary surface.
                recentView?.Dispose();
                (recentView, recentViewKey, recentViewFormat) = (frame, lastFrame, format);
            }
            else frame?.Dispose();
            frame = null;
            lastFrame = null;
            if (format != info)
            {
                ClearBackdrop();
                surface?.Dispose();
                surface = null;
            }
            surface ??= SKSurface.Create(context, true, info);
            if (surface == null) return null;
            owner = context;
            format = info;
            var prefix = backdropFrame?.LayerCount ?? 0;
            if (backdropFrame == null || scene.CommonPrefixLength(backdropFrame) != prefix)
            {
                backdrop?.Dispose();
                backdrop = null;
                backdropFrame = null;
                prefix = Math.Min(matching, scene.LayerCount);
                if (prefix >= 4)
                {
                    backdropSurface ??= SKSurface.Create(context, true, info);
                    if (backdropSurface != null)
                    {
                        backdropSurface.Canvas.Clear(SKColors.Transparent);
                        scene.Draw(backdropSurface.Canvas, 0, prefix);
                        backdrop = backdropSurface.Snapshot();
                        backdropFrame = scene.CaptureKey(prefix);
                    }
                }
            }

            surface.Canvas.Clear(SKColors.Transparent);
            if (backdrop is { IsTextureBacked: true })
            {
                using var copy = new SKPaint { BlendMode = SKBlendMode.Src };
                surface.Canvas.DrawImage(backdrop, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest), copy);
                scene.Draw(surface.Canvas, prefix, scene.LayerCount - prefix);
            }
            else scene.Draw(surface.Canvas);
            frame = surface.Snapshot();
            if (frame is not { IsTextureBacked: true })
            {
                Reset();
                return null;
            }
            lastFrame = scene.CaptureKey(scene.LayerCount);
            return frame;
        }

        private void ClearBackdrop()
        {
            backdrop?.Dispose();
            backdropSurface?.Dispose();
            backdrop = null;
            backdropSurface = null;
            backdropFrame = null;
        }

        internal void Reset()
        {
            frame?.Dispose();
            surface?.Dispose();
            recentView?.Dispose();
            ClearBackdrop();
            frame = null;
            surface = null;
            recentView = null;
            lastFrame = null;
            recentViewKey = null;
            format = recentViewFormat = default;
            owner = null;
        }
    }

    private sealed class AcceleratedViewport(ViewportSurface cache, DocumentRenderer.ViewportScene scene, SKImageInfo info, SKRect target)
    {
        public bool Draw(SKCanvas destination, GRContext? graphics, SKRect page)
        {
#if CANVAS_PERFORMANCE
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            var texture = cache.DrawTexture(info, graphics, scene);
            if (texture != null)
            {
                Present(texture);
#if CANVAS_PERFORMANCE
                CanvasPerformanceTrace.StageCompleted("GPU texture viewport", started);
#endif
                return true;
            }

            // The context may be lost between recording the draw and playing it back.
            // Replay the complete scene on a bounded raster surface for this presentation.
            using var fallback = SKSurface.Create(info);
            if (fallback == null) return false;
            fallback.Canvas.Clear(SKColors.Transparent);
            scene.Draw(fallback.Canvas);
            using var image = fallback.Snapshot();
            Present(image);
            return false;

            void Present(SKImage image)
            {
                destination.Save();
                destination.ClipRect(page);
                destination.DrawImage(image, target, new SKSamplingOptions(SKFilterMode.Linear));
                destination.Restore();
            }
        }
    }
}
