using System.Diagnostics;
using Avalonia;
using Avalonia.Threading;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;
using Geometry = Composa.Model.Geometry;

namespace Composa.App.Controls;

public sealed partial class CanvasView
{
    private readonly record struct FrameView(double Zoom, Point Origin, Size Size, double Scaling, RgbProfile Profile);
    private readonly record struct FrameGrid(float Scale, SKPoint Origin, int Width, int Height);
    private sealed record FramePlan(FrameGrid Grid, RenderView Mapping, SKRect Source, SKRect Target,
        SKMatrix View, FrameView ViewStamp, SKRectI Damage, SKImageInfo Info);
    private sealed record PresentedFrame(long Order, long Version, long Epoch, FrameView View, long InputAt, long DrawnAt = 0);
    private sealed class FrameWork(EditorSession snapshot, EditorSession source, Document document, FramePlan plan,
        long version, long epoch, long inputAt, ViewportImage? baseline)
    {
        internal readonly EditorSession Snapshot = snapshot;
        internal readonly WeakReference<EditorSession> Source = new(source);
        internal readonly WeakReference<Document> Document = new(document);
        internal readonly FramePlan Plan = plan;
        internal readonly long Version = version, Epoch = epoch, InputAt = inputAt;
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly ViewportImage? Baseline = baseline;
    }
    private sealed class FrameOutput(SKBitmap pixels, bool fullBands) : IDisposable
    {
        internal SKBitmap? Pixels = pixels;
        internal readonly bool FullBands = fullBands;
        public void Dispose() { Pixels?.Dispose(); Pixels = null; }
    }

    private FrameWork? frameWork;
    private FramePlan? publishedFrame;
    private WeakReference<Document>? frameDocument;
    private long frameVersion, publishedFrameVersion = -1, frameEpoch;
    private long frameInputAt = Stopwatch.GetTimestamp();
    private long publishedFrameInputAt;
    private bool frameDetached;
    private bool framePreparationQueued;
    private long frameDrawOrder;
    private PresentedFrame? presentedFrame;
    private (long Version, FrameView View)? failedFrame;
    private FrameView? observedFrameView;
    internal Exception? FrameError { get; private set; }
    internal Action? BeforeFrameRender { get; set; }
    internal long PublishedFrameVersion => publishedFrameVersion;
    internal long DisplayedFrameVersion => Volatile.Read(ref presentedFrame)?.Version ?? -1;
    internal long RequestedFrameVersion => frameVersion;
    internal bool FrameWorkPending => frameWork != null || framePreparationQueued;
    internal double PublishedFrameAgeMs { get; private set; }
    internal double DisplayedFrameAgeMs => Volatile.Read(ref presentedFrame) is { DrawnAt: > 0 } frame
        ? Stopwatch.GetElapsedTime(frame.InputAt).TotalMilliseconds : 0;
    internal bool FramePending => !frameDetached && session != null && failedFrame != (frameVersion, CurrentFrameView) &&
        (viewStale || !viewDirty.IsEmpty || pendingVisibility != null ||
         publishedFrameVersion != frameVersion || publishedFrame?.ViewStamp != CurrentFrameView ||
         Volatile.Read(ref presentedFrame) is not { } presented || presented.Version != publishedFrameVersion ||
         presented.Epoch != frameEpoch || presented.View != CurrentFrameView);
    private FrameView CurrentFrameView => new(zoom, origin, Bounds.Size, Scaling, displayProfile);

    private void NoteFrameViewChange()
    {
        var current = CurrentFrameView;
        if (observedFrameView == current) return;
        observedFrameView = current;
        frameInputAt = Stopwatch.GetTimestamp();
        frameWork?.Cancellation.Cancel();
    }

    private void RequestFramePreparation()
    {
        if (framePreparationQueued || frameDetached || session?.CanCaptureCanvasFrame != true) return;
        framePreparationQueued = true;
        // Start composition between input and the compositor's next frame, instead of
        // waiting for Render to submit work and necessarily missing that frame's deadline.
        Dispatcher.UIThread.Post(() =>
        {
            framePreparationQueued = false;
            if (frameDetached || session?.CanCaptureCanvasFrame != true || Bounds.Width <= 0 || Bounds.Height <= 0 ||
                cameraGestureImage != null || lightGestureImage != null || mockupGestureImage != null || modelGestureImage != null ||
                IsNavigating && acceleratedViewportVisible) return;
            if (fitPending && FitCore()) ViewChanged?.Invoke();
            var units = (float)UnitsPerPixel;
            var at = DisplayOrigin;
            var view = SKMatrix.CreateScale(units, units).PostConcat(SKMatrix.CreateTranslation((float)at.X, (float)at.Y));
            var previousVersion = publishedFrameVersion;
            var previousView = publishedFrame?.ViewStamp;
            UpdateViewCache(view, Bounds.Size, asynchronousOnly: true);
            if (frameWork == null && (previousVersion != publishedFrameVersion || previousView != publishedFrame?.ViewStamp))
                InvalidateVisual(); // No-damage acknowledgement still updates the compositor receipt.
        }, DispatcherPriority.Render);
    }

    private void InvalidateCanvasPixels()
    {
        if (publishedFrame is { } shown && shown.ViewStamp == CurrentFrameView &&
            UseAsyncFrame(shown.Mapping, new SKRectI(0, 0, shown.Grid.Width, shown.Grid.Height)))
        {
            // The last coherent pixels are already on screen. Repainting them before
            // the worker publishes would add an unnecessary UI/compositor pass per edit.
            RequestFramePreparation();
            InvalidateBrushCursor();
            return;
        }
        InvalidateCanvas();
    }

    private void ResetFrameScheduler(bool detach = false)
    {
        frameEpoch++;
        frameVersion++;
        frameInputAt = Stopwatch.GetTimestamp();
        frameWork?.Cancellation.Cancel();
        frameDocument = !detach && session != null ? new(session.Document) : null;
        publishedFrame = null;
        publishedFrameVersion = -1;
        failedFrame = null;
        FrameError = null;
        frameDetached = detach;
        // Published pixels have a ref-counted presentation owner; an in-flight copy
        // retains that owner separately from the UI and compositor operations.
        ReleaseViewportImage();
        viewCache = null;
        viewKey = default;
        viewStale = true;
    }

    private void FrameDocumentChanged()
    {
        frameVersion++;
        frameInputAt = Stopwatch.GetTimestamp();
        failedFrame = null;
        FrameError = null;
        if (frameDocument == null || !frameDocument.TryGetTarget(out var previous) || !ReferenceEquals(previous, session?.Document))
        {
            // Undo/Redo replaces Document. A completed prefix from its previous
            // timeline must never appear after that barrier.
            frameEpoch++;
            frameWork?.Cancellation.Cancel();
            frameDocument = session != null ? new(session.Document) : null;
        }
    }

    private bool UseAsyncFrame(RenderView mapping, SKRectI whole)
    {
        if (session?.CanCaptureCanvasFrame != true || frameDetached) return false;
        // Native, plain RGB8 copies have no composition work. Keep their sub-ms
        // input path; larger stacks, RGB16, reduced views and effects use the worker.
        return !(mapping == RenderView.Identity && session.CanRetainVisibilityBands(mapping) && (long)whole.Width * whole.Height <= 1_000_000 &&
            session.Document is { Depth: ColorDepth.Eight, Layers.Count: 1, SceneCamera: null } document &&
            document.Profile.Equals(displayProfile) && document.Layers[0] is
            { Kind: LayerKind.Raster, Visible: true, Opacity: 1, FillOpacity: 1, Blend: BlendMode.Normal,
                Effects: null, Mask: null, VectorMask: null, FilterSource: null, Warp: null, Clipped: false,
                Shape: null, Text: null, SmartObject: null } layer && layer.BlendIf.IsIdentity && !layer.HasSmartFilterMask &&
            layer.Pixels is { ColorType: SKColorType.Rgba8888 } raster && Pixels.ProfileOf(raster).Equals(displayProfile) && layer.Matrix == SKMatrix.Identity);
    }

    private (SKBitmap? Cache, SKRect Source, SKRect Target) QueueCanvasFrame(FramePlan plan)
    {
        if (frameWork is { } running)
        {
            if (running.Epoch != frameEpoch || running.Plan.ViewStamp != plan.ViewStamp)
                running.Cancellation.Cancel();
        }
        else if (failedFrame != (frameVersion, plan.ViewStamp) && session?.CaptureCanvasFrame() is { } snapshot)
        {
            FrameError = null;
            failedFrame = null;
            var baseline = plan.Damage != new SKRectI(0, 0, plan.Grid.Width, plan.Grid.Height) && viewCache != null
                ? viewportImage ??= new ViewportImage(viewCache) : null;
            baseline?.Retain();
            var work = new FrameWork(snapshot, session, session.Document, plan, frameVersion, frameEpoch, frameInputAt, baseline);
            frameWork = work;
            var gate = BeforeFrameRender;
            var owner = new WeakReference<CanvasView>(this);
            _ = CompleteCanvasFrame(owner, work, Task.Run(() => RenderCanvasFrame(work, gate)));
        }
        return CachedFramePresentation(plan.View);
    }

    private static FrameOutput RenderCanvasFrame(FrameWork work, Action? before)
    {
        SKBitmap? target = null;
        try
        {
            before?.Invoke();
            work.Cancellation.Token.ThrowIfCancellationRequested();
            target = work.Baseline != null ? Pixels.Clone(work.Baseline.Pixels) :
                Pixels.NewWorkingColor(work.Plan.Info.Width, work.Plan.Info.Height, ColorDepth.Eight, work.Plan.ViewStamp.Profile);
            var bands = work.Snapshot.RenderViewportFrame(target, work.Plan.Damage, work.Plan.Mapping,
                cancellation: work.Cancellation.Token);
            work.Cancellation.Token.ThrowIfCancellationRequested();
            var result = new FrameOutput(target, bands && work.Plan.Damage == new SKRectI(0, 0, work.Plan.Grid.Width, work.Plan.Grid.Height));
            target = null;
            return result;
        }
        finally { target?.Dispose(); work.Baseline?.Release(); }
    }

    private static async Task CompleteCanvasFrame(WeakReference<CanvasView> owner, FrameWork work, Task<FrameOutput> rendering)
    {
        FrameOutput? output = null;
        Exception? error = null;
        try { output = await rendering.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception exception) { error = exception; }
        if (!owner.TryGetTarget(out var canvas))
        { output?.Dispose(); work.Cancellation.Dispose(); return; }
        Dispatcher.UIThread.Post(() => canvas.FinishCanvasFrame(work, output, error), DispatcherPriority.Render);
    }

    private void FinishCanvasFrame(FrameWork work, FrameOutput? output, Exception? error)
    {
        if (ReferenceEquals(frameWork, work)) frameWork = null;
        var compatible = !frameDetached && !work.Cancellation.IsCancellationRequested && work.Epoch == frameEpoch &&
            work.Source.TryGetTarget(out var source) && ReferenceEquals(session, source) &&
            work.Document.TryGetTarget(out var document) && ReferenceEquals(session?.Document, document) &&
            session?.CanCaptureCanvasFrame == true && session.MatchesCanvasPresentation(work.Snapshot) && work.Plan.ViewStamp == CurrentFrameView &&
            work.Version >= publishedFrameVersion;
        try
        {
            if (compatible && output?.Pixels is { } pixels)
            {
                ReleaseViewportImage();
                viewCache = pixels;
                output.Pixels = null;
                viewportImage = new ViewportImage(pixels, ownsPixels: true);
                publishedFrame = work.Plan;
                publishedFrameVersion = work.Version;
                publishedFrameInputAt = work.InputAt;
                PublishedFrameAgeMs = Stopwatch.GetElapsedTime(work.InputAt).TotalMilliseconds;
                var grid = work.Plan.Grid;
                var changedGrid = viewKey != (grid.Scale, grid.Origin, grid.Width, grid.Height);
                viewKey = (grid.Scale, grid.Origin, grid.Width, grid.Height);
                reducedCacheOffset = work.Plan.Mapping.OutputOffset is { } offset ? new Point(-offset.X, -offset.Y) : null;
                viewHasFullBands = output.FullBands;
                // Publish coherent, monotonic prefixes during continuous input, rather than
                // cancelling every edit and starving the canvas. Only the exact latest version
                // acknowledges damage; the next render captures the latest pending state.
                if (work.Version == frameVersion)
                { viewStale = false; viewDirty = SKRectI.Empty; pendingVisibility = null; }
                else if (changedGrid) viewStale = true; // Pending damage was mapped against the previous grid.
            }
            else if (compatible && error != null)
            {
                FrameError = error;
                failedFrame = (work.Version, work.Plan.ViewStamp);
                Problem?.Invoke("Couldn't prepare the canvas: " + error.Message);
            }
        }
        finally { output?.Dispose(); work.Cancellation.Dispose(); }
        if (!frameDetached && session != null) InvalidateCanvas();
    }

    private (SKBitmap? Cache, SKRect Source, SKRect Target) CachedFramePresentation(SKMatrix view)
    {
        if (viewCache == null || publishedFrame is not { } shown || !shown.View.TryInvert(out var inverse))
            return (null, default, default);
        return (viewCache, shown.Source, view.MapRect(inverse.MapRect(shown.Target)));
    }

    private void PrepareSynchronousFrame(bool writing)
    {
        if (frameWork != null) { frameEpoch++; frameWork.Cancellation.Cancel(); }
        if (writing && viewCache != null)
        {
            var writable = Pixels.Clone(viewCache);
            ReleaseViewportImage();
            viewCache = writable;
        }
    }

    private void MarkSynchronousFrame(FramePlan plan)
    {
        publishedFrame = plan;
        publishedFrameVersion = frameVersion;
        publishedFrameInputAt = frameInputAt;
        PublishedFrameAgeMs = Stopwatch.GetElapsedTime(frameInputAt).TotalMilliseconds;
    }

    private void RecordPresentedFrame(PresentedFrame frame)
    {
        frame = frame with { DrawnAt = Stopwatch.GetTimestamp() };
        var previous = Volatile.Read(ref presentedFrame);
        while (previous == null || previous.Order < frame.Order)
        {
            var observed = Interlocked.CompareExchange(ref presentedFrame, frame, previous);
            if (ReferenceEquals(observed, previous))
                return;
            previous = observed;
        }
    }
}
