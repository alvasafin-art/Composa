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
    private readonly record struct FrameView(double Zoom, Point Origin, Size Size, double Scaling, RgbProfile Profile, long WarpIdentity, bool WarpMoving);
    private readonly record struct FrameGrid(float Scale, SKPoint Origin, int Width, int Height);
    private sealed record FramePlan(FrameGrid Grid, RenderView Mapping, SKRect Source, SKRect Target,
        SKMatrix View, FrameView ViewStamp, SKRectI Damage, SKImageInfo Info, SKRectI[] Regions, SKPointI? Scroll = null,
        StrokePreviewFrame? StrokeTiles = null, long StrokeGeneration = 0)
    {
        internal bool TransientZoom { get; init; }
        internal RenderView RenderMapping => TransientZoom ? Mapping with { TransientZoom = true } : Mapping;
        internal SKRectI[] TileRegions { get; init; } = [];
        internal StrokePreviewFrame? CommittedStroke { get; init; }
        internal bool VerifyCommittedStroke { get; init; }
    }
    private sealed record PresentedFrame(long Order, long Version, long Epoch, FrameView View, long InputAt, long DrawnAt = 0);
    private sealed class FrameWork(EditorSession.CanvasFrameCapture capture, EditorSession source, Document document, FramePlan plan,
        long version, long epoch, long inputAt, ViewportImage? baseline, CanvasFrameBuffers.Buffer? target, SKRectI[] copy)
    {
        internal readonly EditorSession.CanvasFrameCapture Capture = capture;
        internal readonly WeakReference<EditorSession> Source = new(source);
        internal readonly WeakReference<Document> Document = new(document);
        internal readonly FramePlan Plan = plan;
        internal readonly long Version = version, Epoch = epoch, InputAt = inputAt;
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly ViewportImage? Baseline = baseline;
        internal readonly CanvasFrameBuffers.Buffer? Target = target;
        internal readonly SKRectI[] Copy = copy;
        internal double TileTimeMs;
    }
    private sealed class FrameOutput(CanvasFrameBuffers.Buffer? buffer, bool fullBands,
        Dictionary<SKPointI, StrokePreviewTile>? tiles = null, bool committedOverlayMatches = false) : IDisposable
    {
        internal CanvasFrameBuffers.Buffer? Buffer = buffer;
        internal Dictionary<SKPointI, StrokePreviewTile>? Tiles = tiles;
        internal readonly bool FullBands = fullBands;
        internal readonly bool CommittedOverlayMatches = committedOverlayMatches;
        public void Dispose()
        {
            Buffer?.Release(); Buffer = null;
            if (Tiles != null) ReleaseStrokeTiles(Tiles);
            Tiles = null;
        }
    }

    private sealed class FrameDelivery(FrameOutput output)
    {
        private FrameOutput? pending = output;
        internal FrameOutput? Take() => Interlocked.Exchange(ref pending, null);
    }

    private CanvasFrameBuffers? frameBuffers;
    private bool frameReaderRefreshQueued;
    private readonly List<(long Version, SKRectI? Area)> frameDamage = [];
    private readonly Queue<(long Version, long Epoch, FrameGrid Grid, SKRectI[] Regions)> frameChanges = new();
    internal long FrameBufferBytes => frameBuffers?.Bytes ?? 0;
    internal int FrameBufferCount => frameBuffers?.Count ?? 0;
    internal long FrameCopiedPixels { get; private set; }
    internal long FrameRenderedPixels { get; private set; }
    internal long CachedLocalFrames { get; private set; }
    internal long StrokeTileFrames { get; private set; }
    internal long ReusedStrokeFrames { get; private set; }

    private void NoteFrameDamage(SKRectI? area)
    {
        frameDamage.Add((frameVersion, area));
        if (frameDamage.Count <= 64) return;
        if (session?.IsStroking == true && !viewStale && frameDamage.All(d => d.Area != null))
        {
            // Keep the outstanding prefix separate from newly arriving points.
            // Both the tile overlay and the backing frame can still catch up.
            var boundary = frameWork?.Version ?? strokePreviewVersion;
            var prefix = SKRectI.Empty;
            var latest = SKRectI.Empty;
            foreach (var damage in frameDamage)
                if (damage.Version <= boundary) prefix = Geometry.Union(prefix, damage.Area!.Value);
                else latest = Geometry.Union(latest, damage.Area!.Value);
            frameDamage.Clear();
            if (!prefix.IsEmpty) frameDamage.Add((boundary, prefix));
            if (!latest.IsEmpty) frameDamage.Add((frameVersion, latest));
        }
        else { frameDamage.Clear(); frameDamage.Add((frameVersion, null)); viewStale = true; }
    }

    private SKRectI[] FrameRegions(SKRectI damage, SKRectI whole, bool full)
    {
        if (damage.IsEmpty) return [];
        if (full || frameDamage.Count == 0 || frameDamage.Any(d => d.Area == null)) return [damage];
        return CanvasFrameDamage.Merge(frameDamage.Select(d => Geometry.Intersect(d.Area!.Value, whole)));
    }

    private void AcknowledgeFrame(FramePlan plan, long version)
    {
        var changedGrid = publishedFrame?.Grid != plan.Grid;
        if (publishedFrameVersion != version || changedGrid)
        {
            frameChanges.Enqueue((version, frameEpoch, plan.Grid, plan.Regions));
            while (frameChanges.Count > 64) frameChanges.Dequeue();
        }
        frameDamage.RemoveAll(d => d.Version <= version);
        viewStale = changedGrid && version != frameVersion || frameDamage.Any(d => d.Area == null);
        viewDirty = frameDamage.Where(d => d.Area != null).Select(d => d.Area!.Value).Aggregate(SKRectI.Empty, Geometry.Union);
        if (version == frameVersion) { viewStale = false; viewDirty = SKRectI.Empty; pendingVisibility = null; }
    }

    private CanvasFrameBuffers.Buffer? RentFrameBuffer(FramePlan plan)
    {
        if (frameBuffers == null)
        {
            var owner = new WeakReference<CanvasView>(this);
            var dispatcher = this.Dispatcher;
            frameBuffers = new(() => dispatcher.Post(() =>
            { if (owner.TryGetTarget(out var canvas)) canvas.RequestFramePreparation(); }, DispatcherPriority.Render));
        }
        return frameBuffers.Rent(plan.Info, plan.ViewStamp.Profile);
    }

    private void RefreshFrameReaders()
    {
        if (frameReaderRefreshQueued) return;
        frameReaderRefreshQueued = true;
        // Avalonia can retain a recorded native image until the next presentation.
        // Retire that scene without allocating a fourth buffer or composing on UI.
        // Post separately: this path can also be reached from Render itself.
        this.Dispatcher.Post(() =>
        {
            frameReaderRefreshQueued = false;
            if (!frameDetached && session != null && frameWork == null && FramePending) InvalidateVisual();
        }, DispatcherPriority.Render);
    }

    private SKRectI[] FrameRepairs(CanvasFrameBuffers.Buffer target, FramePlan plan)
    {
        var whole = new SKRectI(0, 0, plan.Grid.Width, plan.Grid.Height);
        if (plan.Regions is [var only] && only == whole) return [];
        var changes = frameChanges.ToArray();
        var known = target.Epoch == frameEpoch && Equals(target.Grid, plan.Grid) &&
            changes.Where(c => c.Version > target.Version).All(c => c.Grid == plan.Grid && c.Epoch == frameEpoch) &&
            (target.Version == publishedFrameVersion || changes.Any(c => c.Version == target.Version && c.Grid == plan.Grid && c.Epoch == frameEpoch));
        var repairs = known ? CanvasFrameDamage.Merge(changes.Where(c => c.Version > target.Version).SelectMany(c => c.Regions)) : [whole];
        return CanvasFrameDamage.Except(repairs, plan.Regions);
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
    private bool frameViewDeferred;
    internal Exception? FrameError { get; private set; }
    internal Action? BeforeFrameRender { get; set; }
    internal Action<long, SKBitmap, SKSizeI>? FramePresentedForDiagnostics { get; set; }
    internal long PublishedFrameVersion => publishedFrameVersion;
    internal long DisplayedFrameVersion => Volatile.Read(ref presentedFrame)?.Version ?? -1;
    internal long RequestedFrameVersion => frameVersion;
    internal bool FrameWorkPending => frameWork != null || framePreparationQueued;
    internal double PublishedFrameAgeMs { get; private set; }
    internal double DisplayedFrameAgeMs => Volatile.Read(ref presentedFrame) is { DrawnAt: > 0 } frame
        ? Stopwatch.GetElapsedTime(frame.InputAt).TotalMilliseconds : 0;
    private bool CurrentStrokePresented => strokePreviewDisplayed && session?.IsStroking == true &&
        Volatile.Read(ref presentedStroke) is { } stroke && stroke.Generation == strokePreviewGeneration &&
        stroke.Frame.Version == frameVersion && stroke.Frame.Epoch == frameEpoch && stroke.Frame.View == CurrentFrameView;
    internal bool FramePending => !frameDetached && session != null && !CurrentStrokePresented && failedFrame != (frameVersion, CurrentFrameView) &&
        (viewStale || !viewDirty.IsEmpty || pendingVisibility != null ||
         publishedFrameVersion != frameVersion || publishedFrame?.ViewStamp != CurrentFrameView ||
         Volatile.Read(ref presentedFrame) is not { } presented || presented.Version != publishedFrameVersion ||
         presented.Epoch != frameEpoch || presented.View != CurrentFrameView);
    private FrameView CurrentFrameView => new(zoom, origin, Bounds.Size, Scaling, displayProfile,
        session?.CanvasWarpIdentity ?? 0, session?.WarpEdit != null && drag == Drag.WarpNode);

    private void NoteFrameViewChange()
    {
        var current = CurrentFrameView;
        if (observedFrameView == current) return;
        if (observedFrameView is { } previous && (previous.WarpIdentity != current.WarpIdentity || previous.WarpMoving != current.WarpMoving)) frameEpoch++;
        observedFrameView = current;
        ResetStrokePreview();
        frameInputAt = Stopwatch.GetTimestamp();
        frameWork?.Cancellation.Cancel();
    }

    private void RequestFramePreparation(bool prioritizeInput = false)
    {
        if (framePreparationQueued || frameDetached || session?.CanCaptureCanvasRenderFrame != true) return;
        framePreparationQueued = true;
        // Start composition between input and the compositor's next frame, instead of
        // waiting for Render to submit work and necessarily missing that frame's deadline.
        // A reduced RGB16 zoom can synchronously composite a warm frame. Let
        // pending input coalesce first so that path cannot drain a zoom burst one
        // expensive frame at a time ahead of every queued pointer event.
        this.Dispatcher.Post(PrepareRequestedFrame, prioritizeInput ? DispatcherPriority.Background : DispatcherPriority.Render);
    }

    private void PrepareRequestedFrame()
    {
        framePreparationQueued = false;
        if (frameDetached || session?.CanCaptureCanvasRenderFrame != true || Bounds.Width <= 0 || Bounds.Height <= 0 ||
            cameraGestureImage != null || lightGestureImage != null || mockupGestureImage != null || modelGestureImage != null ||
            IsNavigating && acceleratedViewportVisible) return;
        if (fitPending && FitCore()) ViewChanged?.Invoke();
        var units = (float)UnitsPerPixel;
        var at = DisplayOrigin;
        var view = SKMatrix.CreateScale(units, units).PostConcat(SKMatrix.CreateTranslation((float)at.X, (float)at.Y));
        var previousVersion = publishedFrameVersion;
        var previousView = publishedFrame?.ViewStamp;
        var focusChanged = artboardFocusFrame;
        PrepareArtboardPreview(view, Bounds.Size);
        UpdateViewCache(view, Bounds.Size, asynchronousOnly: true);
        // Submit the active frame first, then start any visible neighbor work before recording the scene.
        StartArtboardWorker(allowInline: focusChanged && frameWork == null && publishedFrameVersion == frameVersion);
        if (frameWork == null && (previousVersion != publishedFrameVersion || previousView != publishedFrame?.ViewStamp))
            InvalidateVisual(); // No-damage acknowledgement still updates the compositor receipt.
        if (frameViewDeferred && frameWork == null) InvalidateVisual(); // Native synchronous copy, or a covered cache.
        frameViewDeferred = false;
    }

    private void InvalidateCanvasPixels()
    {
        if (publishedFrame is { } shown && shown.ViewStamp == CurrentFrameView &&
            UseAsyncFrame(shown.Mapping, new SKRectI(0, 0, shown.Grid.Width, shown.Grid.Height)))
        {
            // The last coherent pixels are already on screen. Repainting them before
            // the worker publishes would add an unnecessary UI/compositor pass per edit.
            if (frameWork == null) RequestFramePreparation();
            InvalidateBrushCursor();
            return;
        }
        InvalidateCanvas();
    }

    private void ResetFrameScheduler(bool detach = false)
    {
        ResetStrokePreview();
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
        frameDamage.Clear(); frameChanges.Clear();
        frameBuffers?.Dispose(); frameBuffers = null;
        frameViewDeferred = false;
    }

    private void FrameDocumentChanged()
    {
        frameVersion++;
        if (frameWork == null && session?.IsCompletingCanvasStroke == true && viewKey.Scale == 1 &&
            strokePreviewDisplayed && strokePreviewVersion == frameVersion - 1)
        {
            reusableStrokeVersion = frameVersion;
            verifyCommittedStroke = !session.IsCommittingNativeRasterStroke;
        }
        frameInputAt = Stopwatch.GetTimestamp();
        failedFrame = null;
        FrameError = null;
        if (frameWork is { } work && work.Capture.IsStroke != (session?.IsStroking == true))
            work.Cancellation.Cancel();
        if (frameDocument == null || !frameDocument.TryGetTarget(out var previous) || !ReferenceEquals(previous, session?.Document))
        {
            // Undo/Redo replaces Document. A completed prefix from its previous
            // timeline must never appear after that barrier.
            ResetStrokePreview();
            frameEpoch++;
            frameWork?.Cancellation.Cancel();
            frameDocument = session != null ? new(session.Document) : null;
            frameDamage.Clear();
        }
    }

    private bool UseAsyncFrame(RenderView mapping, SKRectI whole)
    {
        if (session?.CanCaptureCanvasRenderFrame != true || frameDetached) return false;
        if (session.IsStroking || session.IsInteracting && session.Transform == null) return true;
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

    private (SKBitmap? Cache, SKRect Source, SKRect Target) QueueCanvasFrame(FramePlan plan, bool preparing)
    {
        if (frameWork is { } running)
        {
            if (running.Epoch != frameEpoch || running.Plan.ViewStamp != plan.ViewStamp)
                running.Cancellation.Cancel();
        }
        else if (failedFrame != (frameVersion, plan.ViewStamp))
        {
            if (reusableStrokeVersion == frameVersion && !viewStale && publishedFrame?.Grid == plan.Grid &&
                publishedFrame.ViewStamp == plan.ViewStamp && strokePreviewFrame is { } preview)
                plan = plan with { CommittedStroke = preview, VerifyCommittedStroke = verifyCommittedStroke };
            var target = plan.StrokeTiles == null ? RentFrameBuffer(plan) : null;
            if (target == null && plan.StrokeTiles == null)
            {
                RefreshFrameReaders();
                return CachedFramePresentation(plan.View);
            }
            EditorSession.CanvasFrameCapture? capture;
            try { capture = session?.CaptureCanvasRenderFrame(); }
            catch { target?.Release(); throw; }
            if (capture == null) { target?.Release(); return CachedFramePresentation(plan.View); }
            FrameError = null;
            failedFrame = null;
            var copy = plan.StrokeTiles != null ? [] : plan.Scroll is { } shift ? new[] { Geometry.Intersect(new SKRectI(0, 0, plan.Grid.Width, plan.Grid.Height),
                SKRectI.Create(-shift.X, -shift.Y, viewKey.Width, viewKey.Height)) } : FrameRepairs(target!, plan);
            var baseline = (copy.Length != 0 || plan.StrokeTiles != null || plan.VerifyCommittedStroke) && viewCache != null
                ? viewportImage ??= new ViewportImage(viewCache) : null;
            baseline?.Retain();
            plan.StrokeTiles?.Scratch.Retain();
            plan.CommittedStroke?.Scratch.Retain();
            FrameCopiedPixels += copy.Sum(r => (long)r.Width * r.Height);
            FrameRenderedPixels += plan.Regions.Sum(r => (long)r.Width * r.Height);
            if (target != null) { target.Version = -1; target.Epoch = -1; target.Grid = null; }
            var work = new FrameWork(capture, session!, session!.Document, plan, frameVersion, frameEpoch, frameInputAt, baseline, target, copy);
            frameWork = work;
            var gate = BeforeFrameRender;
            if (preparing && plan.StrokeTiles is { } tiles && tiles.Scratch.CanRenderLocally(plan))
                SubmitLocalStroke(work, gate);
            else _ = CompleteCanvasFrame(new(this), this.Dispatcher, work, Task.Run(() => RenderCanvasFrame(work, gate)));
        }
        return CachedFramePresentation(plan.View);
    }

    // Record small warm patches together with the pointer overlay so they
    // reach the compositor in the same transaction.
    private void SubmitLocalStroke(FrameWork work, Action? before)
    {
        FrameOutput? output = null;
        Exception? error = null;
        try { output = RenderCanvasFrame(work, before); }
        catch (OperationCanceledException) { }
        catch (Exception failure) { error = failure; }
        FinishCanvasFrame(work, output, error);
    }

    private static FrameOutput RenderCanvasFrame(FrameWork work, Action? before)
    {
        var completed = false;
        try
        {
            before?.Invoke();
            work.Cancellation.Token.ThrowIfCancellationRequested();
            var tileStart = work.Plan.StrokeTiles == null ? 0 : Stopwatch.GetTimestamp();
            work.Capture.Prepare();
#if CANVAS_PERFORMANCE
            var strokeStarted = work.Plan.StrokeTiles == null ? 0 : Stopwatch.GetTimestamp();
#endif
            var target = work.Plan.StrokeTiles is { } preview ? preview.Scratch.Prepare(work.Plan, work.Baseline!.Pixels) : work.Target!.Pixels;
#if CANVAS_PERFORMANCE
            if (work.Plan.StrokeTiles != null) CanvasPerformanceTrace.StageCompleted("stroke viewport target", strokeStarted);
#endif
            if (work.Baseline != null)
            {
                foreach (var rectangle in work.Copy)
                    CopyFrameRows(work.Baseline.Pixels, target, rectangle, work.Plan.Scroll.GetValueOrDefault());
            }
            var whole = new SKRectI(0, 0, work.Plan.Grid.Width, work.Plan.Grid.Height);
            var regions = work.Plan.Regions;
            if (!work.Plan.VerifyCommittedStroke && work.Plan.CommittedStroke?.Scratch is { } exactStroke)
            {
#if CANVAS_PERFORMANCE
                var copyingStroke = Stopwatch.GetTimestamp();
#endif
                regions = exactStroke.CopyTo(target, regions);
#if CANVAS_PERFORMANCE
                CanvasPerformanceTrace.StageCompleted("committed stroke viewport reuse", copyingStroke);
#endif
            }
            var full = regions is [var only] && only == whole;
            var bands = true;
            foreach (var rectangle in regions)
            {
                work.Cancellation.Token.ThrowIfCancellationRequested();
                bands &= full ? work.Capture.Snapshot.RenderViewportFrame(target, rectangle, work.Plan.RenderMapping,
                    interactiveWarp: work.Plan.ViewStamp.WarpMoving, cancellation: work.Cancellation.Token) :
                    work.Capture.Snapshot.RenderViewportRegion(target, rectangle, work.Plan.Mapping, whole, work.Cancellation.Token);
            }
            work.Cancellation.Token.ThrowIfCancellationRequested();
            if (work.Plan.StrokeTiles != null)
            {
                var tiles = CreateStrokeTiles(target, work.Plan);
                work.TileTimeMs = Stopwatch.GetElapsedTime(tileStart).TotalMilliseconds;
#if CANVAS_PERFORMANCE
                CanvasPerformanceTrace.StageCompleted("stroke viewport damage", strokeStarted);
#endif
                return new FrameOutput(null, false, tiles);
            }
            Pixels.Invalidate(target);
            var matches = work.Plan.CommittedStroke is { } committed && (!work.Plan.VerifyCommittedStroke ||
                committed.Scratch.MatchesPresentation(target, work.Baseline!.Pixels, regions, committed.Source));
            var result = new FrameOutput(work.Target, bands && full, committedOverlayMatches: matches);
            completed = true;
            return result;
        }
        finally
        {
            work.Capture.Dispose();
            if (!completed) work.Target?.Release();
            work.Baseline?.Release();
            work.Plan.StrokeTiles?.Scratch.Release();
            work.Plan.CommittedStroke?.Scratch.Release();
        }
    }

    private static void CopyFrameRows(SKBitmap source, SKBitmap target, SKRectI rectangle, SKPointI shift)
    {
        var from = source.GetPixelSpan(); var to = target.GetPixelSpan();
        for (var y = rectangle.Top; y < rectangle.Bottom; y++)
            from.Slice((y + shift.Y) * source.RowBytes + (rectangle.Left + shift.X) * 4, rectangle.Width * 4)
                .CopyTo(to.Slice(y * target.RowBytes + rectangle.Left * 4, rectangle.Width * 4));
    }

    private FramePlan PlanCanvasPan(FramePlan plan)
    {
        if (viewCache == null || viewStale || !viewDirty.IsEmpty || pendingVisibility != null ||
            publishedFrameVersion != frameVersion || publishedFrame is not { } previous ||
            previous.ViewStamp.Profile != plan.ViewStamp.Profile ||
            session?.CanReuseCanvasPan != true || plan.Grid.Scale != previous.Grid.Scale) return plan;

        float dx, dy;
        if (plan.Grid.Scale == 1 && plan.Mapping.OutputOffset == null && previous.Mapping.OutputOffset == null)
        {
            dx = plan.Grid.Origin.X - previous.Grid.Origin.X;
            dy = plan.Grid.Origin.Y - previous.Grid.Origin.Y;
        }
        else if (plan.Grid.Scale == .5f && plan.Mapping.OutputOffset is { } current && previous.Mapping.OutputOffset is { } old)
        {
            // Half scale reads the original planes. Their integral translations and its
            // binary-exact inverse preserve all sample coordinates across a device-pixel pan.
            // Other reduced scales can change Skia's float interpolation rounding on rebasing.
            dx = old.X - current.X;
            dy = old.Y - current.Y;
        }
        else return plan;
        if (dx != MathF.Round(dx) || dy != MathF.Round(dy)) return plan;
        var shift = new SKPointI((int)dx, (int)dy);
        var whole = new SKRectI(0, 0, plan.Grid.Width, plan.Grid.Height);
        var kept = Geometry.Intersect(whole, SKRectI.Create(-shift.X, -shift.Y, viewKey.Width, viewKey.Height));
        if (kept.IsEmpty || (long)kept.Width * kept.Height * 2 < (long)whole.Width * whole.Height) return plan;
        return plan with { Scroll = shift, Regions = CanvasFrameDamage.Except([whole], [kept]) };
    }

    private bool CanRenderSmallFrame(FramePlan plan)
    {
        var pixels = plan.Regions.Sum(r => (long)r.Width * r.Height);
        return session?.Transform != null && failedFrame != (frameVersion, plan.ViewStamp) && !viewStale && pendingVisibility == null && publishedFrame?.ViewStamp == plan.ViewStamp &&
            plan.Grid.Scale == 1 && plan.Mapping.OutputOffset == null && plan.Grid.Origin.X == MathF.Round(plan.Grid.Origin.X) &&
            plan.Grid.Origin.Y == MathF.Round(plan.Grid.Origin.Y) && pixels is > 0 and <= 16_384 &&
            pixels * 16 <= (long)plan.Grid.Width * plan.Grid.Height && (long)plan.Info.Width * plan.Info.Height * 4 <= 8 * 1024 * 1024;
    }

    private (SKBitmap? Cache, SKRect Source, SKRect Target) RenderSmallFrame(FramePlan plan, DocumentRenderer.CachedCanvasFrame snapshot)
    {
        if (frameWork is { Cancellation.IsCancellationRequested: false } running) { frameEpoch++; running.Cancellation.Cancel(); }
        if (RentFrameBuffer(plan) is not { } buffer) { RefreshFrameReaders(); return CachedFramePresentation(plan.View); }
        var adopted = false;
        try
        {
#if CANVAS_PERFORMANCE
            var started = Stopwatch.GetTimestamp();
#endif
            var copy = FrameRepairs(buffer, plan);
            buffer.Version = -1; buffer.Epoch = -1; buffer.Grid = null;
            var target = buffer.Pixels;
            if (viewCache != null) foreach (var rectangle in copy) CopyFrameRows(viewCache, target, rectangle, SKPointI.Empty);
            FrameCopiedPixels += copy.Sum(r => (long)r.Width * r.Height);
            var whole = new SKRectI(0, 0, plan.Grid.Width, plan.Grid.Height);
            foreach (var region in plan.Regions) snapshot.Render(target, region, plan.RenderMapping, whole);
            Pixels.Invalidate(target);
            FrameRenderedPixels += plan.Regions.Sum(r => (long)r.Width * r.Height);
            PublishCanvasFrame(buffer, plan, frameVersion, frameInputAt, fullBands: false);
            adopted = true; CachedLocalFrames++;
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("cached local canvas frame", started);
#endif
            return (viewCache, plan.Source, plan.Target);
        }
        catch (Exception error)
        {
            FrameError = error; failedFrame = (frameVersion, plan.ViewStamp);
            Problem?.Invoke("Couldn't prepare the canvas: " + error.Message);
            return CachedFramePresentation(plan.View);
        }
        finally { if (!adopted) buffer.Release(); }
    }

    private void PublishCanvasFrame(CanvasFrameBuffers.Buffer buffer, FramePlan plan, long version, long inputAt, bool fullBands)
    {
        AcknowledgeFrame(plan, version);
        ReleaseViewportImage();
        viewCache = buffer.Pixels;
        buffer.Version = version; buffer.Epoch = frameEpoch; buffer.Grid = plan.Grid;
        viewportImage = new ViewportImage(buffer.Pixels, released: buffer.Release);
        publishedFrame = plan.CommittedStroke == null ? plan : plan with { CommittedStroke = null, VerifyCommittedStroke = false };
        publishedFrameVersion = version; publishedFrameInputAt = inputAt;
        PublishedFrameAgeMs = Stopwatch.GetElapsedTime(inputAt).TotalMilliseconds;
        var grid = plan.Grid;
        viewKey = (grid.Scale, grid.Origin, grid.Width, grid.Height);
        reducedCacheOffset = plan.Mapping.OutputOffset is { } offset ? new Point(-offset.X, -offset.Y) : null;
        viewHasFullBands = fullBands;
        TrackArtboardFrame(plan, version);
    }

    private static async Task CompleteCanvasFrame(WeakReference<CanvasView> owner, Dispatcher dispatcher, FrameWork work, Task<FrameOutput> rendering)
    {
        FrameOutput? output = null;
        Exception? error = null;
        try { output = await rendering.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception exception) { error = exception; }
        if (!owner.TryGetTarget(out var canvas))
        { output?.Dispose(); work.Cancellation.Dispose(); return; }
        // The application can have torn down its global dispatcher while this worker
        // was finishing. Never initialize another global UIThread from this thread.
        // If the dispatcher stops before this callback runs, closing/cancelling
        // still returns worker-owned pixels without waiting for the UI.
        var delivery = output == null ? null : new FrameDelivery(output);
        var discard = delivery == null ? default
            : work.Cancellation.Token.Register(static state => ((FrameDelivery)state!).Take()?.Dispose(), delivery);
        dispatcher.Post(() =>
        {
            discard.Dispose();
            canvas.FinishCanvasFrame(work, delivery?.Take(), error);
        }, DispatcherPriority.Render);
    }

    private void FinishCanvasFrame(FrameWork work, FrameOutput? output, Exception? error)
    {
        if (ReferenceEquals(frameWork, work)) frameWork = null;
        var compatible = !frameDetached && !work.Cancellation.IsCancellationRequested && work.Epoch == frameEpoch &&
            work.Source.TryGetTarget(out var source) && ReferenceEquals(session, source) &&
            work.Document.TryGetTarget(out var document) && ReferenceEquals(session?.Document, document) &&
            session?.CanCaptureCanvasRenderFrame == true && work.Capture.IsCurrent(session) && work.Plan.ViewStamp == CurrentFrameView &&
            work.Version >= publishedFrameVersion && (work.Plan.StrokeTiles == null ||
                strokePreview.Ready && strokePreviewFrame == work.Plan.StrokeTiles && strokePreviewGeneration == work.Plan.StrokeGeneration);
        var tilesPublished = false;
        try
        {
            if (compatible && output?.Tiles is { } tiles)
            {
                work.Plan.StrokeTiles!.Scratch.RecordRender(work.Plan, work.TileTimeMs);
                StrokeTileFrames++;
                PublishStrokeTiles(work, tiles);
                output.Tiles = null;
                tilesPublished = true;
            }
            else if (compatible && output?.Buffer is { } buffer)
            {
                PublishCanvasFrame(buffer, work.Plan, work.Version, work.InputAt, output.FullBands);
                output.Buffer = null;
                if (output.CommittedOverlayMatches && work.Plan.CommittedStroke is { } preview)
                {
                    ReusedStrokeFrames++;
                    tilesPublished = PublishCommittedStroke(work, preview);
                }
            }
            else if (compatible && error != null)
            {
                FrameError = error;
                failedFrame = (work.Version, work.Plan.ViewStamp);
                Problem?.Invoke("Couldn't prepare the canvas: " + error.Message);
            }
        }
        finally { output?.Dispose(); work.Cancellation.Dispose(); }
        if (tilesPublished && work.Version == frameVersion && work.Plan.StrokeTiles != null) return;
        if (!frameDetached && session != null)
        {
            // Submit the latest pending state before painting this coherent prefix.
            // Avoid another dispatcher/compositor round-trip between consecutive jobs.
            PrepareRequestedFrame();
            if (!tilesPublished) InvalidateVisual();
        }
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

    private void MarkSynchronousFrame(FramePlan plan, bool conservative = true)
    {
        // Specialized synchronous renderers can write complete bands around damage.
        AcknowledgeFrame(conservative ? plan with { Regions = [new(0, 0, plan.Grid.Width, plan.Grid.Height)] } : plan, frameVersion);
        publishedFrame = plan;
        publishedFrameVersion = frameVersion;
        publishedFrameInputAt = frameInputAt;
        PublishedFrameAgeMs = Stopwatch.GetElapsedTime(frameInputAt).TotalMilliseconds;
        TrackArtboardFrame(plan, frameVersion);
    }

    private void RecordPresentedFrame(PresentedFrame frame)
    {
        frame = frame with { DrawnAt = Stopwatch.GetTimestamp() };
        var previous = Volatile.Read(ref presentedFrame);
        while (previous == null || previous.Order < frame.Order)
        {
            if (previous is { } shown && shown.Epoch == frame.Epoch && shown.View == frame.View && shown.Version > frame.Version) return;
            var observed = Interlocked.CompareExchange(ref presentedFrame, frame, previous);
            if (ReferenceEquals(observed, previous))
                return;
            previous = observed;
        }
    }
}
