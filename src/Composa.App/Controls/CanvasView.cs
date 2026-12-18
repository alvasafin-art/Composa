using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using Geometry = Composa.Model.Geometry;
using Composa.Selections;
using Composa.ColorManagement;
using SkiaSharp;

namespace Composa.App.Controls;

/// <summary>The editing surface: shows the flattened document with zoom and pan, draws tool overlays, and turns pointer input into edits.</summary>
public sealed partial class CanvasView : Decorator
{
    private EditorSession? session;
    private double zoom = 1;
    private Point origin; // Where the document's top-left sits, in control coordinates.
    private bool fitPending = true;
    private (double Zoom, Vector Offset)? fittedView;
    private Vector ViewOffset => new(origin.X - Bounds.Width / 2, origin.Y - Bounds.Height / 2);
    internal double FitBottomInset { get; set; }
    private double FitViewportHeight => Math.Max(1, Bounds.Height - FitBottomInset);
    private SKPath? selectionOutline;
    private SKBitmap? outlinedSelection;
    private bool outlineStale = true;
    private float antsPhase;
    private bool paintedReducedSource;
    private readonly DispatcherTimer antsTimer;
    /// <summary>A tick invalidated the view and the redraw has not happened yet; the next tick waits for it.</summary>
    private bool antsRedrawPending;

    // Marching ants level of detail. A Magic Wand outline on detailed artwork can have hundreds of thousands of edges,
    // one per pixel step. Stroked in full every tick while zoomed out, they pile into a few screen pixels and one
    // redraw took seconds, which froze the app while the timer queued redraws faster than they finished. Below 1:1 a
    // complex outline is drawn from one traced at screen resolution instead, cached per power-of-two zoom step.
    /// <summary>Outlines with at most this many points are always drawn in full; marquees and lassos stay exact.</summary>
    private const int FullDetailPoints = 20_000;
    private bool outlineComplex;
    private (SKPath Path, int Block)? antsLevel;
    private (SKPath Source, SelectionOutlineBatches? Batches)? antsBatches;

    // What is on screen, rendered straight from the layers at screen resolution. Its cost follows the window size,
    // not the document size, which keeps 24-megapixel documents as responsive as small ones.
    private SKBitmap? viewCache;
    private ViewportImage? viewportImage;
    private (float Scale, SKPoint Origin, int Width, int Height) viewKey;
    private Point? reducedCacheOffset; // Cache origin relative to the document origin, in device pixels.
    private SKRectI viewDirty;
    private EditorSession.VisibilityChange? pendingVisibility;
    private Guid? lastVisibilityLayer;
    private (Guid Id, bool Visible, SKBitmap Bitmap)? alternateVisibility;
    private const long MaxAlternateVisibilityBytes = 16 * 1024 * 1024;
    private bool viewHasFullBands;
    private bool viewStale = true;
    private RgbProfile displayProfile = RgbProfile.Srgb;
    public RgbProfile DisplayProfile
    {
        get => displayProfile;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (displayProfile.Equals(value)) return;
            displayProfile = value; ResetFrameScheduler(); ClearVisibilityFrames();
            ShowSceneModelGesture(null, invalidate: false);
            InvalidateCanvas();
        }
    }

    public CanvasView()
    {
        ActualThemeVariantChanged += (_, _) => InvalidateCanvas();
        brushCursorOverlay = new BrushCursorOverlay(this) { IsHitTestVisible = false };
        Child = new Panel { IsHitTestVisible = false, Children = { strokePreview, brushCursorOverlay } };
        Focusable = true;
        ClipToBounds = true;
        antsTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
        antsTimer.Tick += (_, _) =>
        {
            if (session?.Selection == null && polygon.Count == 0 && session?.TextEdit == null) return;
            // A redraw still pending skips this tick: a slow outline stutters rather than queuing redraws forever.
            if (antsRedrawPending || drag == Drag.SceneCamera || cameraGestureImage != null ||
                lightGestureImage != null || mockupGestureImage != null || modelGestureImage != null) return;
            antsPhase = (antsPhase + 1) % 8;
            antsRedrawPending = true;
            InvalidateCanvas();
        };
        AttachedToVisualTree += (_, _) => { frameDetached = false; antsTimer.Start(); };
        DetachedFromVisualTree += (_, _) =>
        {
            ResetFrameScheduler(detach: true);
            if (drag == Drag.Stroke) CancelInteraction();
            antsTimer.Stop();
            navigationPreview?.Stop();
            viewportSurface = new(); // Pending playback retains the old surface until its last operation finishes.
            antsRedrawPending = false;
            ReleaseNativeBrushCursor();
            ReleaseViewportImage();
            ShowCameraGestureImage(null);
            ShowSceneLightGesture(null);
            ShowMockupGesture(null);
            ShowSceneModelGesture(null);
            session?.DiscardPreparedBrushDab();
            brushPreparationRequested = false;
        };
        // The Space key-up that ends panning goes wherever focus went, so panning ends with the focus.
        LostFocus += (_, _) =>
        {
            if (!spaceDown) return;
            spaceDown = false;
            UpdateCursor();
        };
    }

    internal void InvalidateCanvas()
    {
        NoteFrameViewChange();
        RequestFramePreparation();
        InvalidateVisual();
        InvalidateBrushCursor();
    }

    public event Action? ViewChanged;
    public event Action<string>? Problem;
    /// <summary>Raised when a tool changed session state the chrome displays (colors, brush size, crop presence).</summary>
    public event Action? ToolStateChanged;
    internal event Action? TransformPreviewChanged;
    private HashSet<Guid>? transformSelection;

    internal void TargetTransformSelection()
    {
        transformSelection = session?.Document.SelectedLayerIds.ToHashSet();
        InvalidateCanvas();
    }
    /// <summary>The document pixel under the pointer, or null once it leaves the canvas.</summary>
    public event Action<SKPointI?>? PointerAt;

    public bool ShowPixelGrid { get; set; } = true;
    public bool ShowTransformControls { get; set; } = true;
    /// <summary>A Move-tool press selects the layer under the pointer. Off, it drags the active layer from anywhere and Ctrl-click picks.</summary>
    public bool AutoSelect { get; set; } = true;
    public double Zoom => zoom;
    private SKRectI? aiContextBounds;
    private (int Width, int Height) observedCanvasSize;
    public SKRectI? AiContextBounds
    {
        get => aiContextBounds;
        set { if (aiContextBounds == value) return; aiContextBounds = value; InvalidateCanvas(); }
    }

    private SKPoint? libraryDropPoint;
    internal SKPoint? LibraryDropPoint
    {
        get => libraryDropPoint;
        set { if (libraryDropPoint != value) { libraryDropPoint = value; InvalidateCanvas(); } }
    }

    public EditorSession? Session
    {
        get => session;
        set
        {
            if (session == value) return;
            if (session != null)
            {
                session.DiscardPreparedBrushDab();
                CancelInteraction();
                FinishPen(); ClearPenSelection(); PenMode = PenEditMode.Draw; EditVectorMask = false;
                session.ViewportInvalidated -= OnCanvasChanged;
                session.SelectionChanged -= OnSelectionChanged;
                session.PromptRegionsChanged -= OnPromptRegionsChanged;
                session.ColorRangeChanged -= OnColorRangeChanged;
                session.LayersChanged -= OnLayersChanged;
                session.ArtboardsChanged -= OnArtboardsChanged;
            }
            ClearArtboardPreview();
            artboardDrawing = false;
            ClearArtboardMove();
            transformSelection = null;
            moveGroupScope = moveHover = pendingAlignmentAnchor = null;
            libraryDropPoint = null;
            activePromptRegion = null;
            ReleaseViewportImage();
            navigationPreview?.Stop();
            lastMoveHover = null;
            dragUpdateQueued = false;
            session = value;
            ResetFrameScheduler();
            brushPreparationRequested = false;
            observedCanvasSize = value == null ? default : (value.Document.Width, value.Document.Height);
            if (session != null)
            {
                EditorSession.WarmBrushInputInBackground();
                session.ViewportInvalidated += OnCanvasChanged;
                session.SelectionChanged += OnSelectionChanged;
                session.PromptRegionsChanged += OnPromptRegionsChanged;
                session.ColorRangeChanged += OnColorRangeChanged;
                session.LayersChanged += OnLayersChanged;
                session.ArtboardsChanged += OnArtboardsChanged;
            }
            // A crop rectangle belongs to the document it was drawn on.
            cropRect = null;
            spaceDown = false;
            outlinedSelection = null;
            antsBatches = null;
            outlineStale = true;
            fitPending = true;
            fittedView = null;
            viewStale = true;
            reducedCacheOffset = null;
            paintedReducedSource = false;
            ClearVisibilityFrames();
            UpdateCursor();
            InvalidateCanvas();
            ViewChanged?.Invoke();
        }
    }

    private void OnCanvasChanged(SKRectI? area, EditorSession.VisibilityChange? visibility)
    {
        if (session is { IsStroking: true, ActiveLayer: { } painting })
        {
            static double Scale(SKMatrix m) => Math.Min(Math.Sqrt(m.ScaleX * m.ScaleX + m.SkewY * m.SkewY),
                Math.Sqrt(m.SkewX * m.SkewX + m.ScaleY * m.ScaleY));
            var sourceScale = Math.Min(Scale(painting.Matrix), painting.Mask == null ? double.PositiveInfinity : Scale(painting.MaskMatrix));
            paintedReducedSource |= sourceScale * viewKey.Scale < 1;
        }
        FrameDocumentChanged();
        if (scrolledReducedViewport)
        {
            scrolledReducedViewport = false;
            viewStale = true;
        }
        if (session != null && observedCanvasSize != (session.Document.Width, session.Document.Height))
        {
            reducedCacheOffset = null;
            observedCanvasSize = (session.Document.Width, session.Document.Height);
            if (session.Tool == Tool.Crop && cropRect != null)
            {
                cropRect = SKRect.Create(0, 0, observedCanvasSize.Width, observedCanvasSize.Height);
                cropFramePristine = true;
                FitCore();
                ToolStateChanged?.Invoke();
            }
        }
        if (visibility != null && !viewStale && viewDirty.IsEmpty && viewHasFullBands && pendingVisibility == null)
        {
            pendingVisibility = visibility;
            NoteFrameDamage(null);
        }
        else if (area is { } changed && !viewStale && pendingVisibility == null)
        {
            ClearVisibilityFrames();
            var (scale, shown, _, _) = viewKey;
            var fringe = session?.IsMovingPixels == true ? 4 : 1;
            var mapped = new SKRectI(
                (int)Math.Floor((changed.Left - shown.X) * scale) - fringe, (int)Math.Floor((changed.Top - shown.Y) * scale) - fringe,
                (int)Math.Ceiling((changed.Right - shown.X) * scale) + fringe, (int)Math.Ceiling((changed.Bottom - shown.Y) * scale) + fringe);
            viewDirty = Geometry.Union(viewDirty, mapped);
            NoteFrameDamage(mapped);
        }
        else
        {
            viewStale = true;
            NoteFrameDamage(null);
            ClearVisibilityFrames();
        }
        InvalidateCanvasPixels();
        if (area == null) ViewChanged?.Invoke();
    }

    private void ClearVisibilityFrames()
    {
        pendingVisibility = null;
        lastVisibilityLayer = null;
        alternateVisibility = null;
    }

    /// <summary>Color Range opening or closing changes what a click does, so the cursor says so.</summary>
    private void OnColorRangeChanged() => UpdateCursor();

    private void OnSelectionChanged()
    {
        outlineStale = true;
        InvalidateCanvas();
    }

    private void OnLayersChanged()
    {
        if (paintedReducedSource && session?.IsStroking == false)
        {
            // Reduced live paint uses an interactive patch (and bypasses mip
            // levels). Commit must replace it with the canonical sampler.
            paintedReducedSource = false;
            viewStale = true;
            FrameDocumentChanged(); NoteFrameDamage(null);
        }
        brushPreparationRequested = false;
        if (moveGroupScope is { } group && !SelectionInsideMoveGroup(group)) moveGroupScope = null;
        moveHover = null;
        if (transformSelection != null && session != null && !transformSelection.SetEquals(session.Document.SelectedLayerIds))
            transformSelection = null;
        if (session?.IsCompletingCanvasStroke == true) InvalidateCanvasPixels();
        else InvalidateCanvas();
    }

    // ---- Viewport -----------------------------------------------------------------------------------------------

    private double Scaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
    /// <summary>Control units per document pixel; at 100% one document pixel is one device pixel.</summary>
    private double UnitsPerPixel => zoom / Scaling;

    // Retain fractional pan input, but sample a reduced document on a stable
    // device-pixel phase even when a dock leaves the canvas an odd width.
    private Point DisplayOrigin => SnapOrigin(origin);

    private Point SnapOrigin(Point at)
    {
        if (zoom >= 1) return at;
        var scale = Scaling;
        return new Point(Math.Round(at.X * scale) / scale, Math.Round(at.Y * scale) / scale);
    }

    // Only the moving page pans. Pointer mapping, adjacent pages and rulers stay in
    // workspace coordinates. Feed the pan to the renderer before clipping the cache.
    private Point ActivePageOrigin => drag == Drag.ArtboardMove ? origin + ArtboardPreviewOffset : origin;
    private SKMatrix PageView(Point at)
    {
        var units = (float)UnitsPerPixel;
        return SKMatrix.CreateScale(units, units).PostConcat(SKMatrix.CreateTranslation((float)at.X, (float)at.Y));
    }

    public Point ToScreen(SKPoint p) => DisplayOrigin + new Vector(p.X * UnitsPerPixel, p.Y * UnitsPerPixel);

    internal bool FilterWorkspaceActive { get; set; }
    internal Action<DrawingContext>? DrawFilterHandles { get; set; }
    internal Func<SKPoint, bool>? StartFilterPointer { get; set; }
    internal Action<SKPoint>? MoveFilterPointer { get; set; }
    internal Action<SKPoint?>? HoverFilterPointer { get; set; }
    internal Action<bool>? EndFilterPointer { get; set; }
    internal SKPoint? FilterPointerPosition => cursorInside ? ToDocument(cursorScreen) : null;
    internal bool FilterPointerAlt { get; private set; }
    public SKPoint ToDocument(Point p)
    {
        var offset = p - DisplayOrigin;
        return new SKPoint((float)(offset.X / UnitsPerPixel), (float)(offset.Y / UnitsPerPixel));
    }

    /// <summary>The image area of the viewport, excluding rulers, in document coordinates.</summary>
    public SKRect VisibleDocumentRect
    {
        get
        {
            if (session == null) return SKRect.Empty;
            var a = ToDocument(new Point(RulerInset, RulerInset)); var b = ToDocument(new Point(Bounds.Width, Bounds.Height));
            return SKRect.Intersect(new(a.X, a.Y, b.X, b.Y), new(0, 0, session.Document.Width, session.Document.Height));
        }
    }
    public SKPoint ViewportCenter => ToDocument(new Point((RulerInset + Bounds.Width) / 2, (RulerInset + Bounds.Height) / 2));

    /// <summary>Navigator panning keeps as much of the image visible as the viewport permits; it is view state only.</summary>
    public void CenterOn(SKPoint point)
    {
        if (session == null || IsDragging || !float.IsFinite(point.X) || !float.IsFinite(point.Y)) return;
        var previous = DisplayOrigin;
        var w = Math.Max(1, Bounds.Width - RulerInset) / UnitsPerPixel; var h = Math.Max(1, Bounds.Height - RulerInset) / UnitsPerPixel;
        double Center(double value, double viewport, int size) => viewport >= size ? size / 2d : Math.Clamp(value, viewport / 2, size - viewport / 2);
        var x = Center(point.X, w, session.Document.Width); var y = Center(point.Y, h, session.Document.Height);
        origin = new Point((RulerInset + Bounds.Width) / 2 - x * UnitsPerPixel, (RulerInset + Bounds.Height) / 2 - y * UnitsPerPixel);
        ClampOrigin();
        if (DisplayOrigin == previous) return;
        PreviewDuringNavigation(); InvalidateCanvas(); ViewChanged?.Invoke();
    }

    public void Fit()
    {
        if (!FitCore()) return;
        PreviewDuringNavigation();
        InvalidateCanvas();
        ViewChanged?.Invoke();
    }

    // Only follow a workspace switch when the user was still looking at the fitted document.
    // Compare relative to the viewport centre, as ordinary dock resizing already preserves it.
    internal void PreserveFitForWorkspaceChange()
    {
        if (fittedView is not { } fit || fit.Zoom != zoom || (ViewOffset - fit.Offset).Length > .01) return;
        fitPending = true;
        InvalidateCanvas();
    }

    /// <summary>Computes the fitted zoom and origin without touching the visual tree, so it is safe during a render pass.</summary>
    private bool FitCore()
    {
        if (session == null || Bounds.Width < 10 || Bounds.Height < 10) { fitPending = true; return false; }
        fitPending = false;
        if (session.ActiveArtboard != null)
        {
            if (!FitArtboardBounds(session.Document.Bounds)) return false;
        }
        else
        {
            var document = session.Document;
            var inset = RulerInset;
            var available = new Size(Math.Max(50, Bounds.Width - inset - 48), Math.Max(50, FitViewportHeight - inset - 48));
            zoom = Math.Min(available.Width * Scaling / document.Width, available.Height * Scaling / document.Height);
            zoom = Math.Clamp(Math.Min(zoom, 1.0 * Math.Max(1, Scaling)), 0.01, 64);
            origin = new Point(inset + (Bounds.Width - inset - document.Width * UnitsPerPixel) / 2, inset + (FitViewportHeight - inset - document.Height * UnitsPerPixel) / 2);
        }
        fittedView = (zoom, ViewOffset);
        return true;
    }

    public void ZoomTo(double value, Point? anchor = null) => ZoomTo(value, anchor, rescale: false);

    private void ZoomTo(double value, Point? anchor, bool rescale)
    {
        if (session == null) return;
        fittedView = null;
        var around = anchor ?? new Point(Bounds.Width / 2, Bounds.Height / 2);
        var fixedPoint = ToDocument(around);
        zoom = Math.Clamp(value, 0.01, 64);
        origin = new Point(around.X - fixedPoint.X * UnitsPerPixel, around.Y - fixedPoint.Y * UnitsPerPixel);
        ClampOrigin();
        PreviewDuringNavigation(rescale);
        NoteFrameViewChange();
        if (!rescale && session.CanCaptureCanvasFrame)
        {
            frameViewDeferred = true;
            RequestFramePreparation(prioritizeInput: zoom < 1 && session.Document.WorkingDepth == ColorDepth.Sixteen);
        }
        else InvalidateCanvas();
        ViewChanged?.Invoke();
    }

    /// <summary>The stops Zoom In and Zoom Out step through, so ten steps in and ten out land back where they started.</summary>
    public static readonly double[] ZoomStops = [1 / 8.0, 1 / 6.0, 1 / 4.0, 1 / 3.0, 1 / 2.0, 2 / 3.0, 1, 1.25, 1.5, 2, 3, 4, 5, 6, 8, 12, 16];

    /// <summary>The next stop above (or below) a zoom; the zoom itself when there is none.</summary>
    public static double NextZoomStop(double current, bool up)
    {
        var tolerance = Math.Max(1e-9, Math.Abs(current) * 1e-9);
        if (up) return ZoomStops.FirstOrDefault(stop => stop > current + tolerance, current);
        return ZoomStops.LastOrDefault(stop => stop < current - tolerance, current);
    }

    /// <summary>Steps to the next zoom stop, keeping the point at the middle of the view where it is.</summary>
    public void ZoomIn() => ZoomStep(up: true);
    public void ZoomOut() => ZoomStep(up: false);

    private void ZoomStep(bool up)
    {
        var target = NextZoomStop(zoom, up);
        if (target != zoom) ZoomTo(target);
    }

    private void PanBy(Vector delta)
    {
        var previous = DisplayOrigin;
        origin += delta;
        ClampOrigin();
        if (DisplayOrigin == previous) return;
        PreviewDuringNavigation();
        InvalidateCanvas();
        ViewChanged?.Invoke();
    }

    private void ClampOrigin()
    {
        if (session == null) return;
        if (session.ActiveArtboard != null) return;
        // Keep at least a sliver of the canvas in view.
        double w = session.Document.Width * UnitsPerPixel, h = session.Document.Height * UnitsPerPixel;
        origin = new Point(Math.Clamp(origin.X, 40 - w, Math.Max(40 - w, Bounds.Width - 40)), Math.Clamp(origin.Y, 40 - h, Math.Max(40 - h, Bounds.Height - 40)));
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (fitPending) Fit();
        else if (session != null)
        {
            origin += new Vector((e.NewSize.Width - e.PreviousSize.Width) / 2, (e.NewSize.Height - e.PreviousSize.Height) / 2);
            ClampOrigin();
            ViewChanged?.Invoke();
        }
    }

    // ---- Rendering ----------------------------------------------------------------------------------------------

    internal sealed class DrawOperation(Rect bounds, Action<SKCanvas, GRContext?> draw, Action? release = null) : ICustomDrawOperation
    {
        public DrawOperation(Rect bounds, Action<SKCanvas> draw) : this(bounds, (canvas, _) => draw(canvas)) { }

        public Rect Bounds { get; } = bounds;
        public void Dispose() => release?.Invoke();
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => true;

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            using var lease = feature.Lease();
            var canvas = lease.SkCanvas;
            canvas.Save();
            canvas.ClipRect(new SKRect((float)Bounds.Left, (float)Bounds.Top, (float)Bounds.Right, (float)Bounds.Bottom));
            draw(canvas, lease.GrContext);
            canvas.Restore();
        }
    }

    // Overlay damage can draw the retained document operation many times. Keep
    // the same image (and texture identity) until the canvas publishes new pixels.
    private sealed class ViewportImage(SKBitmap pixels, bool ownsPixels = false, Action? released = null)
    {
        // A recorded Skia picture/GPU command can retain the native raster image
        // beyond the managed draw operation. Its release callback is the final
        // reader fence. The context must not retain the SKImage wrapper itself.
        private sealed class PixelLease(SKBitmap pixels, bool owns, Action? released)
        {
            private readonly SKBitmap keepAlive = pixels;
            private int references = 1;
            internal NativeLease Borrow() { Interlocked.Increment(ref references); return new(this); }
            internal void Release()
            {
                if (Interlocked.Decrement(ref references) != 0) return;
                if (owns) keepAlive.Dispose();
                released?.Invoke();
            }
        }
        private sealed class NativeLease(PixelLease pixels)
        {
            private int returned;
            internal void Release() { if (Interlocked.Exchange(ref returned, 1) == 0) pixels.Release(); }
        }
        private readonly PixelLease lease = new(pixels, ownsPixels, released);
        public SKBitmap Pixels => pixels;
        private SKImage? image, opaqueImage;
        private bool testedOpacity;
        private int references = 1;

        public SKImage Image
        {
            get
            {
                if (image != null) return image;
                return image = BorrowImage(pixels.Info);
            }
        }

        public SKImage? OpaqueImage(SKSizeI valid)
        {
            if (testedOpacity) return opaqueImage;
            var info = pixels.Info.WithSize(valid.Width, valid.Height);
            using var pixmap = new SKPixmap(info, pixels.GetPixels(), pixels.RowBytes);
            if (pixmap.ComputeIsOpaque()) opaqueImage = BorrowImage(info.WithAlphaType(SKAlphaType.Opaque));
            testedOpacity = true;
            return opaqueImage;
        }

        private SKImage BorrowImage(SKImageInfo info)
        {
            // The pixels already contain the display's RGB values.
            using var raw = new SKPixmap(info.WithColorSpace(null), pixels.GetPixels(), pixels.RowBytes);
            var native = lease.Borrow();
            try
            {
                return SKImage.FromPixels(raw, static (_, context) => ((NativeLease)context).Release(), native)
                    ?? throw new InvalidOperationException("The canvas image could not be created.");
            }
            catch { native.Release(); throw; }
        }

        public void Retain() => Interlocked.Increment(ref references);

        public void Release()
        {
            if (Interlocked.Decrement(ref references) != 0) return;
            image?.Dispose();
            opaqueImage?.Dispose();
            lease.Release();
        }
    }

    private void ReleaseViewportImage()
    {
        viewportImage?.Release();
        viewportImage = null;
    }

    private static readonly Lazy<SKBitmap> CheckerTile = new(CreateCheckerTile);

    public override void Render(DrawingContext context)
    {
#if CANVAS_PERFORMANCE
        var preparing = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        if (strokePreviewFrame != null && (publishedFrameVersion > strokePreviewVersion ||
            session?.IsStroking != true && strokePreviewDisplayed && publishedFrameVersion == strokePreviewVersion))
            ResetStrokePreview(viewportReplacingStroke: true);
        var backdrop = Palette.Pasteboard.Color.ToSkia();
        antsRedrawPending = false;
        if (fitPending && FitCore()) Dispatcher.UIThread.Post(() => ViewChanged?.Invoke());
        var size = Bounds.Size;
        if (session == null)
        {
            context.Custom(new DrawOperation(new Rect(size), (canvas, graphics) =>
            {
                DetectViewportGraphics(graphics);
                canvas.Clear(backdrop);
            }));
            return;
        }
        if (outlineStale || !ReferenceEquals(outlinedSelection, session.Selection))
        {
            outlinedSelection = session.Selection;
            selectionOutline = outlinedSelection != null ? SelectionMask.Outline(outlinedSelection) : null;
            outlineComplex = selectionOutline?.PointCount > FullDetailPoints;
            antsLevel = null;
            antsBatches = null;
            outlineStale = false;
        }
        // Everything the render thread needs is captured here, on the UI thread.
        var displayOrigin = SnapOrigin(ActivePageOrigin);
        var view = PageView(displayOrigin);
        var documentRect = new SKRect(0, 0, session.Document.Width, session.Document.Height);
        var onPasteboard = session.ActiveArtboard?.IsPasteboard == true;
        var artboardOverlay = session.ActiveArtboard == null && !HasCanvasTitle && drag != Drag.Artboard ? null : CaptureArtboards(view, size);
        SKRect previewSource = default, previewTarget = default;
        var gestureImage = cameraGestureImage ?? lightGestureImage ?? mockupGestureImage ?? modelGestureImage;
        var gestureSource = cameraGestureImage != null ? cameraGestureSource : lightGestureImage != null
            ? lightGestureSource : mockupGestureImage != null ? mockupGestureSource : modelGestureSource;
        var pinnedImage = cameraGesturePinned;
        var gesturePaint = cameraGesturePaint;
        var shadowPaint = LatestHarmonizePaint;
        var lightPaint = LatestSceneLightPaint;
        var mockupPaint = LatestMockupPaint;
        var modelPaint = LatestSceneModelPaint;
        modelPaint?.ModelPrepare();
        rescaledViewportVisible = gestureImage == null && TryRescaleViewport(view, documentRect, size, out previewSource, out previewTarget);
        var accelerated = gestureImage != null || rescaledViewportVisible ? null : CaptureAcceleratedViewport(size, displayOrigin);
        acceleratedViewportVisible = accelerated != null;
        modelPaint?.ModelCacheStart();
        var (cache, cacheSource, cacheTarget) = gestureImage != null ? (null, gestureSource, view.MapRect(documentRect))
            : accelerated != null ? (null, default(SKRect), default(SKRect))
            : rescaledViewportVisible ? (viewCache, previewSource, previewTarget) : UpdateViewCache(view, size);
        modelPaint?.ModelCacheEnd();
        var presentation = gestureImage ?? (cache == null ? null : viewportImage ??= new ViewportImage(cache));
        var frameReceipt = cache != null && !rescaledViewportVisible && publishedFrame is { } precise
            ? new PresentedFrame(++frameDrawOrder, publishedFrameVersion, frameEpoch, precise.ViewStamp, publishedFrameInputAt) : null;
        var renderEpoch = frameEpoch;
        var currentPresentation = frameReceipt?.View == CurrentFrameView;
        var frameObserver = FramePresentedForDiagnostics;
        var observerGrid = publishedFrame?.Grid;
        presentation?.Retain();
        pinnedImage?.Retain();
        var overlay = FilterWorkspaceActive ? null : CaptureOverlay(view);
        var rulers = CaptureRulers((float)Scaling);
        var grid = ShowPixelGrid && zoom >= 8;
        var nearest = gestureImage == null && zoom >= 1;
        var rescaled = rescaledViewportVisible;
        // While the selection is being dragged, the overlay draws it at its new place; the outline it left behind stays hidden.
        var outline = drag is Drag.MoveSelection or Drag.SceneCamera ? null : AntsOutline();
        // Reduced views expose more contours at once. Live brush previews also change before batches can be reused.
        var batches = zoom >= 1 && !session.IsPaintingSelection ? OutlineBatches(outline) : null;
        var phase = antsPhase;
        var scaling = (float)Scaling;
        if (cache != null && !rescaledViewportVisible && overlay == null && rulers == null && outline == null && !grid)
        {
            if (strokePreviewFrame == null) PrepareStrokePreview(size, view.MapRect(documentRect), cacheSource, cacheTarget, scaling, nearest);
        }
        else if (strokePreviewFrame != null) ResetStrokePreview(viewportReplacingStroke: true);

#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("canvas prepare", preparing);
#endif
        modelPaint?.ModelSubmit();
        context.Custom(new DrawOperation(new Rect(size), (canvas, graphics) =>
        {
            if (Volatile.Read(ref frameEpoch) != renderEpoch) { canvas.Clear(backdrop); return; }
            modelPaint?.ModelDraw();
            var canDrawTexture = DetectViewportGraphics(graphics);
#if CANVAS_PERFORMANCE
            var backdropStarted = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            var screenRect = view.MapRect(documentRect);
            var aligned = gestureImage == null && !rescaled && IsDevicePixelCopy(canvas, cacheSource, cacheTarget);
            var visible = SKRect.Create((float)size.Width, (float)size.Height);
            var covered = artboardOverlay == null && aligned && currentPresentation &&
                cacheTarget.Contains(visible) && screenRect.Contains(visible);
            var opaque = covered && observerGrid is { } gridExtent && presentation != null
                ? presentation.OpaqueImage(new(gridExtent.Width, gridExtent.Height)) : null;
            if (opaque == null)
            {
                canvas.Clear(backdrop);
                artboardOverlay?.Backdrop(canvas);
                if (artboardOverlay == null) DrawPageShadow(canvas, screenRect, size, backdrop.Red > 128 ? (byte)52 : (byte)90);
                if (!onPasteboard) DrawCheckerboard(canvas, screenRect);
            }
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("canvas backdrop", backdropStarted);
            var displaying = System.Diagnostics.Stopwatch.GetTimestamp();
#endif

            if (accelerated != null)
            {
                if (!accelerated.Draw(canvas, canDrawTexture ? graphics : null, screenRect) && canDrawTexture)
                {
                    rejectedViewportGraphics = graphics;
                    Volatile.Write(ref viewportGraphics, (int)ViewportGraphics.Software);
                }
            }
            else if (presentation != null)
            {
                canvas.Save();
                canvas.ClipRect(screenRect);
                // Reduced frames are already filtered on the device grid. Use the
                // direct sampler when Avalonia places that grid on exact pixel centers.
                canvas.DrawImage(opaque ?? presentation.Image, cacheSource, cacheTarget,
                    new SKSamplingOptions(nearest || aligned ? SKFilterMode.Nearest : SKFilterMode.Linear));
                if (pinnedImage != null)
                    canvas.DrawImage(pinnedImage.Image, screenRect, new SKSamplingOptions(SKFilterMode.Linear));
                canvas.Restore();
            }

            modelPaint?.ModelImageDrawn();
            if (frameReceipt != null)
            {
                RecordPresentedFrame(frameReceipt);
                if (presentation != null && observerGrid is { } gridSize)
                    frameObserver?.Invoke(frameReceipt.Version, presentation.Pixels, new(gridSize.Width, gridSize.Height));
            }
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("canvas image draw", displaying);
#endif
            if (grid) DrawPixelGrid(canvas, view, documentRect, new SKRect(0, 0, (float)size.Width, (float)size.Height));
            if (outline != null) DrawAnts(canvas, outline, view, phase, scaling, batches);
            overlay?.Invoke(canvas);
            artboardOverlay?.Labels(canvas);
            rulers?.Invoke(canvas);
            gesturePaint?.Mark();
            shadowPaint?.Mark();
            lightPaint?.Mark();
            mockupPaint?.Mark();
            modelPaint?.Mark();
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.FrameCompleted();
#endif
        }, presentation == null && artboardOverlay == null ? null : () =>
        {
            presentation?.Release();
            pinnedImage?.Release();
            artboardOverlay?.Release();
        }));
        if (ArtboardCopyPreviewBounds is { } copyBounds)
        {
            var frame = view.MapRect(copyBounds);
            var rect = new Rect(frame.Left, frame.Top, frame.Width, frame.Height);
            context.DrawRectangle(null, new Pen(Palette.Pasteboard, 3), rect);
            context.DrawRectangle(null, new Pen(Palette.Accent, 1.5, DashStyle.Dash), rect);
        }
        DrawFilterHandles?.Invoke(context);
    }

    /// <summary>What the ants stroke: the selection's outline, or when zoomed out on a complex one, the outline traced at screen resolution.</summary>
    private SKPath? AntsOutline()
    {
        if (selectionOutline == null || !outlineComplex || zoom >= 1 || session?.Selection is not { } selection) return selectionOutline;
        // Document pixels per screen pixel, rounded down to a power of two so zooming doesn't retrace on every frame.
        var block = 1 << (int)Math.Floor(Math.Log2(1 / Math.Max(zoom, 1 / 4096.0)));
        if (block <= 1) return selectionOutline;
        if (antsLevel?.Block != block) antsLevel = (SelectionMask.ReducedOutline(selection, block), block);
        return antsLevel.Value.Path;
    }

    /// <summary>Brings the on-screen render up to date and returns it with the rectangles to draw it from and to.</summary>
    private (SKBitmap? Cache, SKRect Source, SKRect Target) UpdateViewCache(SKMatrix view, Size size, bool asynchronousOnly = false)
    {
        if (session == null || !view.TryInvert(out var inverse)) return (null, default, default);
        var previousOffset = reducedCacheOffset;
        var shown = Geometry.Intersect(Geometry.RoundOut(inverse.MapRect(new SKRect(0, 0, (float)size.Width, (float)size.Height))), session.Document.Bounds);
        if (shown.IsEmpty) return (null, default, default);
        // Zoomed in, the cache holds document pixels that are then enlarged crisply, so the screen shows exactly what
        // an export would contain. Zoomed out, it holds device pixels, and its grid is snapped to the screen's own
        // pixel grid: drawn at a fractional offset it would be resampled, and fine detail would shimmer while panning.
        float scale;
        SKPoint viewOrigin;
        int width, height;
        SKRect target, source;
        if (zoom >= 1)
        {
            reducedCacheOffset = null;
            scale = 1;
            // During a pan, keep a small border of native document pixels around the view.
            // Dirty events are mapped into this entire rectangle, including its offscreen border.
            var cached = SKRectI.Create((int)viewKey.Origin.X, (int)viewKey.Origin.Y, viewKey.Width, viewKey.Height);
            var backing = shown;
            if (!viewStale && pendingVisibility == null && viewKey.Scale == 1)
            {
                if (cached.Contains(shown)) backing = cached;
                else
                {
                    // Bound speculative work even when a high zoom exposes very few document pixels.
                    backing.Inflate(Math.Min(64, shown.Width / 8), Math.Min(64, shown.Height / 8));
                    backing = Geometry.Intersect(backing, session.Document.Bounds);
                }
            }
            viewOrigin = new SKPoint(backing.Left, backing.Top);
            width = backing.Width;
            height = backing.Height;
            source = SKRect.Create(shown.Left - backing.Left, shown.Top - backing.Top, shown.Width, shown.Height);
            target = view.MapRect(new SKRect(shown.Left, shown.Top, shown.Right, shown.Bottom));
        }
        else
        {
            scale = (float)zoom;
            var scaling = Scaling;
            var displayOrigin = SnapOrigin(ActivePageOrigin);
            double deviceX = Math.Round(displayOrigin.X * scaling), deviceY = Math.Round(displayOrigin.Y * scaling);
            double left = Math.Floor(deviceX + shown.Left * zoom), top = Math.Floor(deviceY + shown.Top * zoom);
            double right = Math.Ceiling(deviceX + shown.Right * zoom), bottom = Math.Ceiling(deviceY + shown.Bottom * zoom);
            var oldOffset = reducedCacheOffset.GetValueOrDefault();
            var alignedLeft = deviceX + oldOffset.X;
            var alignedTop = deviceY + oldOffset.Y;
            // An integral device-pixel pan preserves the sampling phase. Keep a border so
            // these moves can display the same composite without reading the layer stack.
            // Keep the same bounds for a full refresh while they still cover the view.
            if (reducedCacheOffset != null && viewKey.Scale == scale
                && alignedLeft <= left && alignedTop <= top
                && alignedLeft + viewKey.Width >= right && alignedTop + viewKey.Height >= bottom)
            {
                (_, viewOrigin, width, height) = viewKey;
                source = new SKRect((float)(left - alignedLeft), (float)(top - alignedTop),
                    (float)(right - alignedLeft), (float)(bottom - alignedTop));
            }
            else
            {
                var padX = Math.Min(128, (int)((right - left) / 6));
                var padY = Math.Min(128, (int)((bottom - top) / 6));
                var backingLeft = Math.Max(Math.Floor(deviceX), left - padX);
                var backingTop = Math.Max(Math.Floor(deviceY), top - padY);
                var backingRight = Math.Min(Math.Ceiling(deviceX + session.Document.Width * zoom), right + padX);
                var backingBottom = Math.Min(Math.Ceiling(deviceY + session.Document.Height * zoom), bottom + padY);
                var backingOffset = new Point(backingLeft - deviceX, backingTop - deviceY);
                reducedCacheOffset = backingOffset;
                viewOrigin = new SKPoint((float)(backingOffset.X / zoom), (float)(backingOffset.Y / zoom));
                width = Math.Max(1, (int)(backingRight - backingLeft));
                height = Math.Max(1, (int)(backingBottom - backingTop));
                source = new SKRect((float)(left - backingLeft), (float)(top - backingTop),
                    (float)(right - backingLeft), (float)(bottom - backingTop));
            }
            target = new SKRect((float)(left / scaling), (float)(top / scaling), (float)(right / scaling), (float)(bottom / scaling));
        }
        var key = (scale, viewOrigin, width, height);
        var whole = new SKRectI(0, 0, width, height);
        var mapping = new RenderView(scale, viewOrigin)
        {
            OutputOffset = reducedCacheOffset is { } offset ? new SKPoint((float)-offset.X, (float)-offset.Y) : null
        };
        var currentFrameView = CurrentFrameView;
        var warpModeChanged = publishedFrame is { } oldFrame && (oldFrame.ViewStamp.WarpIdentity != currentFrameView.WarpIdentity ||
            oldFrame.ViewStamp.WarpMoving != currentFrameView.WarpMoving);
        var fullFrame = viewStale || key != viewKey || pendingVisibility != null || warpModeChanged || session.WarpEdit != null && !viewDirty.IsEmpty;
        var dirtyForFrame = fullFrame ? whole : Geometry.Intersect(viewDirty, whole);
        if (!dirtyForFrame.IsEmpty && (session.IsEditingAlphaChannel || session.VisibleRgbChannels != RgbChannels.All ||
            session.Document.SceneCamera is { HasMotion: true }))
        { fullFrame = true; dirtyForFrame = whole; }
        var plan = new FramePlan(new(scale, viewOrigin, width, height), mapping, source, target, view, CurrentFrameView,
            dirtyForFrame, Pixels.WorkingInfo(Math.Max(width + 64, viewCache?.Width ?? 0),
                Math.Max(height + 64, viewCache?.Height ?? 0), ColorDepth.Eight, displayProfile), FrameRegions(dirtyForFrame, whole, fullFrame))
        {
            TransientZoom = publishedFrame is { } previous && previous.Grid.Scale != scale && scale is >= .5f and < 1 &&
                session.ActiveArtboard == null && !session.IsInteracting && !viewStale && viewDirty.IsEmpty,
        };
        if (TryResumeArtboardFrame(plan)) return (viewCache, source, target);
        if (asynchronousOnly && TryRenderArtboardFocusFrame(plan)) return (viewCache, source, target);
        if (session.IsStroking && strokePreviewFrame != null && strokePreviewVersion == frameVersion
            && publishedFrame?.ViewStamp == plan.ViewStamp && publishedFrame.Grid == plan.Grid)
            return CachedFramePresentation(view);
        if (CanRenderSmallFrame(plan) && session.CaptureSmallCanvasFrame() is { } prepared) return RenderSmallFrame(plan, prepared);
        if (!dirtyForFrame.IsEmpty && publishedFrame != null && failedFrame != (frameVersion, plan.ViewStamp) &&
            !(key != viewKey && scale == viewKey.Scale && session.CanReuseCanvasPan) &&
            (long)width * height <= 1_750_000 &&
            (long)plan.Info.Width * plan.Info.Height * 4 <= 8 * 1024 * 1024 &&
            session.CaptureWarmCanvasFrame(scale) is { } warm)
        { using (warm) if (warm.FitsWarmBudget(new(width, height), session.Document.WorkingDepth == ColorDepth.Sixteen ? 16_000_000 : 6_000_000)) return RenderSmallFrame(plan, warm); }
        if (UseAsyncFrame(mapping, whole))
        {
            if (key != viewKey) plan = PlanCanvasPan(plan);
            if (plan.Regions.Length == 0 && key == viewKey && viewCache != null)
            {
                viewDirty = SKRectI.Empty; // Changes wholly outside the backing grid need no composition.
                MarkSynchronousFrame(plan, conservative: false); // A pan entirely inside the cached border needs no compositor.
                return (viewCache, source, target);
            }
            return QueueCanvasFrame(PlanStrokeTiles(plan), asynchronousOnly);
        }
        if (asynchronousOnly) return CachedFramePresentation(view);
        PrepareSynchronousFrame(!dirtyForFrame.IsEmpty);
        if (key != viewKey && TryScrollViewport(whole, mapping, previousOffset))
        {
            ClearVisibilityFrames();
            viewKey = key;
            MarkSynchronousFrame(plan);
            return (viewCache, source, target);
        }
        if (viewCache == null || viewCache.Width < width || viewCache.Height < height)
        {
            // The old bitmap may still be in use by the render thread, so it is left to the garbage collector.
            viewCache = Pixels.NewWorkingColor(Math.Max(width + 64, viewCache?.Width ?? 0), Math.Max(height + 64, viewCache?.Height ?? 0), ColorDepth.Eight, displayProfile);
            viewStale = true;
        }
        if (viewStale || key != viewKey) ClearVisibilityFrames();
        var dirty = viewStale || key != viewKey ? whole : Geometry.Intersect(viewDirty, whole);
        if (dirty == whole) scrolledReducedViewport = false;
        var changedVisibility = pendingVisibility;
        viewKey = key;
        viewStale = false;
        viewDirty = SKRectI.Empty;
        pendingVisibility = null;
        if (!dirty.IsEmpty || changedVisibility != null)
        {
            ReleaseViewportImage();
#if CANVAS_PERFORMANCE
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            if (changedVisibility is { } change)
            {
                if (!session.CanRetainVisibilityBands(mapping))
                {
                    ClearVisibilityFrames();
                    dirty = whole;
                }
                else if (alternateVisibility is { } alternate && alternate.Id == change.LayerId && alternate.Visible == change.Visible)
                {
                    alternateVisibility = (change.LayerId, !change.Visible, viewCache);
                    viewCache = alternate.Bitmap;
#if CANVAS_PERFORMANCE
                    CanvasPerformanceTrace.StageCompleted("cached visibility frame", started);
#endif
                }
                else
                {
                    alternateVisibility = null;
                    // Keep one alternate frame after the user toggles the same layer again. Each frame
                    // stays on its own bitmap so a compositor still borrowing it can finish drawing it.
                    if (lastVisibilityLayer == change.LayerId && (long)viewCache.RowBytes * viewCache.Height <= MaxAlternateVisibilityBytes)
                    {
                        alternateVisibility = (change.LayerId, !change.Visible, viewCache);
                        viewCache = Pixels.Clone(viewCache);
                    }
                    if (change.Bounds is not { } bounds || !session.TryRefreshVisibilityBands(viewCache, whole, mapping, bounds))
                        dirty = whole;
                    lastVisibilityLayer = change.LayerId;
                }
            }
            if (!dirty.IsEmpty)
            {
                var transformed = drag == Drag.Transform && session.TryRenderLayerMove(viewCache, whole, dirty, mapping);
                viewHasFullBands = !transformed && session.RenderViewportFrame(viewCache, dirty, mapping, interactiveWarp: drag == Drag.WarpNode) && dirty == whole;
            }
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("canvas composite", started);
#endif
        }
        MarkSynchronousFrame(plan);
        return (viewCache, source, target);
    }

    private static SKBitmap CreateCheckerTile()
    {
        const int cell = 8;
        var tile = new SKBitmap(cell * 2, cell * 2);
        tile.Erase(new SKColor(0xFF, 0xFF, 0xFF));
        using (var tileCanvas = new SKCanvas(tile))
        using (var gray = new SKPaint { Color = new SKColor(0xCC, 0xCC, 0xCC) })
        {
            tileCanvas.DrawRect(cell, 0, cell, cell, gray);
            tileCanvas.DrawRect(0, cell, cell, cell, gray);
        }
        tile.SetImmutable();
        return tile;
    }

    internal static void DrawPageShadow(SKCanvas canvas, SKRect page, Size size, byte opacity)
    {
        var viewport = SKRect.Create((float)size.Width, (float)size.Height);
        // The checkerboard covers the page interior. Rasterize only the four
        // disjoint strips that can expose the blur, leaving a pixel at the edge.
        var interior = page;
        interior.Inflate(-1, -1);
        if (interior.Contains(viewport)) return;
        const int sigma = 8;
        using var blur = SKImageFilter.CreateBlur(sigma, sigma);
        using var shadow = new SKPaint { Color = new SKColor(0, 0, 0, opacity), ImageFilter = blur };
        if (interior.IsEmpty)
        {
            canvas.DrawRect(page, shadow);
            return;
        }

        var extent = page;
        extent.Inflate(4 * sigma, 4 * sigma);
        extent.Intersect(viewport);
        if (extent.IsEmpty) return;
        DrawStrip(new SKRect(extent.Left, extent.Top, interior.Left, extent.Bottom));
        DrawStrip(new SKRect(interior.Right, extent.Top, extent.Right, extent.Bottom));
        DrawStrip(new SKRect(interior.Left, extent.Top, interior.Right, interior.Top));
        DrawStrip(new SKRect(interior.Left, interior.Bottom, interior.Right, extent.Bottom));

        void DrawStrip(SKRect strip)
        {
            strip.Intersect(extent);
            if (strip.IsEmpty) return;
            canvas.Save();
            canvas.ClipRect(strip);
            canvas.DrawRect(page, shadow);
            canvas.Restore();
        }
    }

    private static bool IsDevicePixelCopy(SKCanvas canvas, SKRect source, SKRect target)
    {
        var matrix = canvas.TotalMatrix;
        if (matrix.SkewX != 0 || matrix.SkewY != 0 || matrix.Persp0 != 0 || matrix.Persp1 != 0 ||
            matrix.ScaleX <= 0 || matrix.ScaleY <= 0) return false;
        var device = matrix.MapRect(target);
        return device.Width == source.Width && device.Height == source.Height &&
            IsIntegral(source.Left) && IsIntegral(source.Top) && IsIntegral(device.Left) && IsIntegral(device.Top);

        static bool IsIntegral(float value) => value == MathF.Round(value);
    }

    private static void DrawCheckerboard(SKCanvas canvas, SKRect rect)
    {
        using var shader = CheckerShader(rect);
        using var paint = new SKPaint { Shader = shader };
        canvas.DrawRect(rect, paint);
    }

    private static SKShader CheckerShader(SKRect rect) => SKShader.CreateBitmap(CheckerTile.Value,
        SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, SKMatrix.CreateTranslation(rect.Left, rect.Top));

    private static void DrawPixelGrid(SKCanvas canvas, SKMatrix view, SKRect document, SKRect viewport)
    {
        if (!view.TryInvert(out var inverse)) return;
        var visible = inverse.MapRect(viewport);
        visible.Intersect(document);
        using var paint = new SKPaint { Color = new SKColor(128, 128, 128, 90), StrokeWidth = 1, IsAntialias = false };
        for (var x = (int)Math.Floor(visible.Left); x <= Math.Ceiling(visible.Right); x++)
        {
            var top = view.MapPoint(x, visible.Top);
            var bottom = view.MapPoint(x, visible.Bottom);
            canvas.DrawLine(top.X, top.Y, bottom.X, bottom.Y, paint);
        }
        for (var y = (int)Math.Floor(visible.Top); y <= Math.Ceiling(visible.Bottom); y++)
        {
            var left = view.MapPoint(visible.Left, y);
            var right = view.MapPoint(visible.Right, y);
            canvas.DrawLine(left.X, left.Y, right.X, right.Y, paint);
        }
    }

    internal static void DrawAnts(SKCanvas canvas, SKPath documentPath, SKMatrix view, float phase, float scaling, SelectionOutlineBatches? batches = null)
    {
        var width = 1f / scaling;
        using var dash = SKPathEffect.CreateDash([4, 4], phase);
        using var white = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = width, IsAntialias = false };
        using var black = new SKPaint
        {
            Color = SKColors.Black, Style = SKPaintStyle.Stroke, StrokeWidth = width, IsAntialias = false,
            PathEffect = dash
        };
        if (batches != null)
        {
            batches.Draw(canvas, view, white, black);
            return;
        }
        using var path = new SKPath();
        documentPath.Transform(in view, path);
        canvas.DrawPath(path, white);
        canvas.DrawPath(path, black);
    }
}
