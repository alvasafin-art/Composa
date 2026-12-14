using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    private BrushStroke? stroke;
    private SKBitmap? checkedBrushTarget;
    private LayerPixelStorage.PreparedStroke? preparedBrushCopy;
    private static int warmedBrushInput;

    /// <summary>Compiles the first-dab path off the input thread when a canvas is opened.</summary>
    public static void WarmBrushInputInBackground()
    {
        if (Interlocked.Exchange(ref warmedBrushInput, 1) == 0)
            _ = Task.Run(WarmBrushInput);
    }

    /// <summary>Reserves a private copy-on-write view while the brush is idle. No document pixels are changed.</summary>
    public void PrepareFirstBrushDab()
    {
        if (IsInteracting || Tool is not (Tool.Brush or Tool.Eraser or Tool.SpotHealing or Tool.HealingBrush or Tool.CloneStamp)
            || EditableLayer is not { } layer) return;
        WarmBrushInputInBackground();
        var source = IsEditingMask ? MaskTarget(layer) : layer.Pixels;
        if (source == null || ReferenceEquals(source, checkedBrushTarget)) return;
        DiscardPreparedBrushDab();
        checkedBrushTarget = source;
        preparedBrushCopy = LayerPixelStorage.PrepareStroke(source);
    }

    private static void WarmBrushInput()
    {
        // Run the same cold path on a small, private raster so the first real press does not compile it.
        var sample = NewCanvas(384, 384);
        try
        {
            foreach (var hardness in new[] { .5, 1d })
            {
                sample.Brush = new BrushSettings { Size = 420, Hardness = hardness, Flow = .65, Opacity = .82 };
                if (!sample.BeginStroke(new SKPoint(192, 192), out _, mode: BrushMode.Paint)) continue;
                var working = sample.stroke!.Working;
                sample.CancelStroke();
                working.Dispose();
            }
        }
        finally { sample.ReleaseClosedResources([]); }
    }

    public void DiscardPreparedBrushDab()
    {
        if (preparedBrushCopy != null) _ = preparedBrushCopy.Discard();
        preparedBrushCopy = null;
        checkedBrushTarget = null;
    }

    private LayerPixelStorage.PreparedStroke? TakePreparedStroke(SKBitmap target)
    {
        if (!ReferenceEquals(target, checkedBrushTarget)) DiscardPreparedBrushDab();
        var ready = preparedBrushCopy;
        preparedBrushCopy = null;
        checkedBrushTarget = null;
        return ready;
    }
    private Layer? strokeLayer;
    private SKBitmap? strokeOriginal;
    private (Document Document, RenderOptions? Options)? retouchDonor;
    private LayerEffectsRenderer.StrokeBase? strokeEffectBase;
    private LayerEffectsRenderer.PatchGrid? strokeEffectGrid;
    private Guid? finishingStrokeEffect;
    private SKMatrix strokeToLayer;
    private BrushMode strokeMode;
    private int strokeSamplingMargin;
    private SKPoint? cloneSource;
    private SKPoint? cloneOffset;
    private SKPoint? lastStrokeEnd;
    private SKPoint? smoothingAnchor;
    private SKPoint? smoothingPointer;
    private float strokePressure = 1;
    public SKPoint? BrushPosition => IsStroking ? smoothingAnchor : null;
    public float BrushPressure => IsStroking && PressureSensitive ? strokePressure : 1;

    public bool IsStroking => stroke != null;

    /// <summary>The invalidation ends a paint or erase stroke whose native raster sampling stays identical at commit.</summary>
    public bool IsCommittingNativeRasterStroke { get; private set; }
    public bool IsCompletingCanvasStroke { get; private set; }
    /// <summary>Screen pixels per document pixel, told by the canvas, so Smoothing feels the same at any zoom.</summary>
    public double ViewZoom { get; set; } = 1;
    /// <summary>Lets a pen's pressure vary the brush size.</summary>
    public bool PressureSensitive { get; set; } = true;
    /// <summary>Where the Clone Stamp samples from, in document space.</summary>
    public SKPoint? CloneSource => cloneSource;
    /// <summary>Where the clone source currently is while painting, for the crosshair overlay.</summary>
    public SKPoint? CloneSamplePoint(SKPoint cursor) =>
        cloneSource == null ? null : cloneOffset is { } o && (CloneAligned || stroke != null) ? new SKPoint(cursor.X + o.X, cursor.Y + o.Y) : cloneSource;
    /// <summary>Where the previous stroke ended, so Shift-click can draw a straight line from it.</summary>
    public SKPoint? LastStrokeEnd => lastStrokeEnd;

    public void SetCloneSource(SKPoint documentPoint)
    {
        if (ActiveArtboard != null && !document.Bounds.Contains((int)MathF.Floor(documentPoint.X), (int)MathF.Floor(documentPoint.Y))) return;
        cloneSource = documentPoint;
        cloneOffset = null;
    }

    /// <summary>The brush mode the current tool paints with.</summary>
    public BrushMode CurrentBrushMode => Tool switch
    {
        Tool.Eraser => BrushMode.Erase,
        Tool.SpotHealing => BrushMode.Heal,
        Tool.HealingBrush => BrushMode.Healing,
        Tool.CloneStamp => BrushMode.Clone,
        Tool.Smear => SmearMode switch
        {
            SmearMode.Liquify => BrushMode.Liquify, SmearMode.Smudge => BrushMode.Smudge, SmearMode.Dodge => BrushMode.Dodge, SmearMode.Burn => BrushMode.Burn, _ => BrushMode.Blur
        },
        _ => EraserMode ? BrushMode.Erase : BrushMode.Paint
    };

    /// <summary>
    /// Paints one whole stroke through the given points with its own brush and color, as an agent or a script does,
    /// leaving the tool, brush and colors as they were. Returns the reason when the active layer can't be painted.
    /// </summary>
    public string? PaintStroke(IReadOnlyList<SKPoint> points, BrushSettings brush, SKColor color, BrushMode mode = BrushMode.Paint)
    {
        if (points.Count == 0) return "A stroke needs at least one point.";
        var (savedBrush, savedForeground) = (Brush, Foreground);
        Brush = brush with { Smoothing = 0 };                             // The points are the stroke; nothing to smooth.
        Foreground = color;
        try
        {
            if (!BeginStroke(points[0], out var problem, mode: mode)) return problem;
            foreach (var point in points.Skip(1)) ContinueStroke(point);
            EndStroke();
            return null;
        }
        finally { (Brush, Foreground) = (savedBrush, savedForeground); }
    }

    /// <summary>
    /// Paints many strokes as one undoable step, "Brush Strokes", for an agent blocking in a picture or drawing every
    /// line it traced. Stops at the first stroke that cannot be painted and says why, with how many landed before it.
    /// </summary>
    public (int Painted, string? Problem) PaintStrokes(IReadOnlyList<PlannedStroke> strokes)
    {
        var painted = 0;
        foreach (var stroke in strokes)
        {
            var entries = History.Count;
            var problem = PaintStroke(stroke.Points, stroke.Brush, stroke.Color, stroke.Mode);
            if (problem != null) return (painted, problem);
            painted++;
            // A stroke that touched nothing left no entry; every other one folds into the first.
            if (painted > 1 && History.Count == entries + 1) FoldLastStep("Brush Strokes");
        }
        return (painted, null);
    }

    /// <summary>Starts painting at a document point. Returns false (with a reason) when the active layer can't be painted.</summary>
    /// <param name="mode">The brush to use; the current tool's when left out.</param>
    public bool BeginStroke(SKPoint point, out string? problem, bool lineFromLast = false, BrushMode? mode = null, float pressure = 1,
        bool backgroundFrames = false)
    {
        problem = null;
        if (PixelEditLayer is not { } layer) { problem = "Select a layer to paint on."; return false; }
        if (PixelsLocked(layer)) { problem = "Unlock the layer's pixels before painting."; return false; }
        if (!IsEditingMask && layer.Pixels == null) { problem = layer.IsGroup ? "Folders can't be painted on. Select a layer inside." : "Adjustment layers have no pixels. Add a mask to paint on."; return false; }
        if (!IsEditingMask && layer.IsLive) { problem = layer.IsSmartObject ? "Open the smart object's contents to paint, or rasterize it (Layer menu)." : $"This is live {(layer.Text != null ? "text" : "shape")}. Rasterize it (Layer menu) to paint on it."; return false; }
        if (!document.IsEffectivelyVisible(layer)) { problem = "The layer is hidden."; return false; }
        mode ??= CurrentBrushMode;
        var channelErase = IsEditingComponent && mode == BrushMode.Erase;
        if (channelErase) mode = BrushMode.Paint;
        if (mode is BrushMode.Clone or BrushMode.Healing && cloneSource == null) { problem = "Alt-click to set the source first."; return false; }
        if (mode is BrushMode.Heal or BrushMode.Healing && IsEditingMask) { problem = "Healing brushes work on pixels, not masks."; return false; }

        // The retouch veil needs live styles, but its effect cache cannot be reused
        // for the healed pixels installed at the end of the stroke.
        var effectBase = (backgroundFrames || ViewZoom < 1) && document.WorkingDepth == ColorDepth.Eight &&
            mode is (BrushMode.Paint or BrushMode.Erase) && (!backgroundFrames || !IsEditingMask && layer.Mask == null)
            ? LayerEffectsRenderer.CaptureStrokeBase(layer) : null;
        Begin(channelErase ? "Eraser" : mode.Value switch
        {
            BrushMode.Erase => "Eraser", BrushMode.Clone => "Clone Stamp", BrushMode.Heal => "Spot Healing Brush", BrushMode.Healing => "Healing Brush",
            BrushMode.Liquify => "Liquify", BrushMode.Blur => "Blur", BrushMode.Smudge => "Smudge", BrushMode.Dodge => "Dodge", BrushMode.Burn => "Burn", _ => "Brush"
        });
        // A brush on a mask can paint anywhere on the canvas, as Photoshop's does, growing the mask past its layer. The
        // smearing brushes work the mask's own pixels and stay within it.
        SKBitmap target;
        try
        {
#if CANVAS_PERFORMANCE
            var preparing = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            if ((!IsEditingMask || mode is BrushMode.Paint or BrushMode.Erase) && !EffectiveLocks(layer).HasFlag(LayerLocks.Transparency)) GrowToCanvas(layer);
            target = Target(layer);
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("brush target preparation", preparing);
#endif
        }
        catch (InvalidOperationException error) { Cancel(); problem = error.Message; return false; }
        var matrix = TargetMatrix(layer);
        if (!matrix.TryInvert(out strokeToLayer)) { Cancel(); problem = "The layer is too small to paint on."; return false; }
        var scale = Math.Sqrt(Math.Abs(matrix.ScaleX * matrix.ScaleY - matrix.SkewX * matrix.SkewY));

        SKBitmap? source = null;
        var offset = SKPointI.Empty;
        var fraction = SKPoint.Empty;
        void SetOffset(SKPoint delta)
        {
            if (mode == BrushMode.Clone)
            {
                offset = new((int)MathF.Floor(delta.X), (int)MathF.Floor(delta.Y));
                fraction = new(delta.X - offset.X, delta.Y - offset.Y);
            }
            else offset = new((int)Math.Round(delta.X), (int)Math.Round(delta.Y));
        }
        if (mode is BrushMode.Clone or BrushMode.Healing)
        {
            if (!CloneAligned || cloneOffset == null) cloneOffset = new SKPoint(cloneSource!.Value.X - point.X, cloneSource.Value.Y - point.Y);
            var o = cloneOffset.Value;
            if (RetouchSampleAllLayers && !IsEditingMask && matrix.ScaleX == 1 && matrix.ScaleY == 1 && matrix.SkewX == 0 && matrix.SkewY == 0)
            {
                source = CompositePixels();
                SetOffset(new SKPoint(o.X + matrix.TransX, o.Y + matrix.TransY));
            }
            else if (RetouchSampleAllLayers && !IsEditingMask)
            {
                // Sample doc = ToDocument(target pixel) + source offset. Baking the translation
                // here also allows a donor outside the active layer's transformed bounds.
                source = CompositeInStrokeSpace(target, o);
            }
            else
            {
                source = target;
                var v = strokeToLayer.MapVector(o.X, o.Y);
                SetOffset(v);
            }
        }
        var color = mode == BrushMode.Paint ? ChannelPaintColor(channelErase ? Background : Foreground) : SKColors.Black;
#if CANVAS_PERFORMANCE
        var snapshotting = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        var prepared = TakePreparedStroke(target);
        var earlyDab = prepared != null && !prepared.Completion.IsCompleted && !lineFromLast &&
            mode is BrushMode.Paint or BrushMode.Erase && Brush.TipRoundness == 1;
        var firstPoint = strokeToLayer.MapPoint(point);
        if (earlyDab)
        {
            var radius = (float)Math.Max(1, Brush.Size / (2 * Math.Max(scale, 1e-6))) + 4;
            prepared!.Ensure(Geometry.RoundOut(new SKRect(firstPoint.X - radius, firstPoint.Y - radius, firstPoint.X + radius, firstPoint.Y + radius)));
        }
        else prepared?.Completion.GetAwaiter().GetResult();
        stroke = new BrushStroke(target, Brush, mode.Value, color, scale, prepared?.Bitmap ?? LayerPixelStorage.CopyForStroke(target))
        {
            Selection = document.Selection, ToDocument = matrix, CloneSource = source, CloneOffset = offset, CloneFraction = fraction,
            DocumentClip = ActiveArtboard != null ? document.Bounds : null,
            LockTransparency = !IsEditingMask && (IsEditingComponent || EffectiveLocks(layer).HasFlag(LayerLocks.Transparency))
        };
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("brush snapshot and setup", snapshotting);
        CanvasPerformanceTrace.SurfaceAllocated("stroke working surface", stroke.Working);
#endif
        strokeLayer = layer;
        strokeOriginal = target;
        strokeFramePixels = new(target, backgroundFrames);
        if (backgroundFrames) stroke.TrackDamage = strokeFramePixels.Damage;
        strokeEffectBase = effectBase;
        if (mode is BrushMode.Heal or BrushMode.Healing && RetouchSampleAllLayers && !IsEditingMask)
        {
            // Retain the pre-stroke scene for the repair boundary and composite it after the first dab.
            retouchDonor = (document.Clone(), CurrentOptions());
        }
        strokeMode = mode.Value;
        strokeSamplingMargin = DamageMargin;
        var firstDamage = earlyDab ? stroke.AddPoint(firstPoint, PressureSensitive ? pressure : 1) : SKRectI.Empty;
        prepared?.Completion.GetAwaiter().GetResult();
        SetTarget(layer, stroke.Working, constrainChannels: false);
        Pixels.SetLive(stroke.Working, true);
        if (lineFromLast && lastStrokeEnd is { } from)
        {
            var changed = stroke.AddPoint(strokeToLayer.MapPoint(from));
            strokeEffectBase?.AddDamage(changed);
        }
        // The first dab always lands; from here on Smoothing decides how the brush follows.
        smoothingAnchor = smoothingPointer = point;
        strokePressure = pressure;
        if (earlyDab)
        {
            lastStrokeEnd = point;
            PublishStrokeDamage(stroke, firstDamage);
        }
        else Paint(point, pressure);
        if (lineFromLast) Invalidate(AffectedArea(layer));
        return true;
    }

    private SKBitmap CompositeInStrokeSpace(SKBitmap target, SKPoint documentOffset)
    {
        // This synchronous draw owns its destination and does not retain the display composite.
        var useDisplay = document.WorkingDepth == ColorDepth.Eight && document.Profile.Equals(Composa.ColorManagement.RgbProfile.Srgb);
        using var working = useDisplay ? null : DocumentRenderer.Flatten(document, CurrentOptions());
        return MapStrokeSample(working ?? Composite(), target, documentOffset);
    }

    private SKBitmap MapStrokeSample(SKBitmap visible, SKBitmap target, SKPoint documentOffset)
    {
        var sample = Pixels.NewLike(target);
        using var canvas = new SKCanvas(sample);
        canvas.SetMatrix(strokeToLayer);
        canvas.DrawImage(Pixels.ImageOf(visible), -documentOffset.X, -documentOffset.Y, new SKSamplingOptions(SKFilterMode.Linear));
        return sample;
    }

    public void ContinueStroke(SKPoint point, float pressure = 1)
    {
        if (stroke == null || strokeLayer == null) return;
        if (TrackStrokePointer(point, pressure) is { } painted) Paint(painted, pressure);
    }

    /// <summary>Applies the ordered samples delivered together in a pointer event.</summary>
    public void ContinueStrokeSamples(ReadOnlySpan<(SKPoint Point, float Pressure)> points)
    {
        if (stroke is not { } current || strokeLayer == null) return;
        if (points.Length < 2 || !current.CanBatchSamples)
        {
            foreach (var (point, pressure) in points) ContinueStroke(point, pressure);
            return;
        }

        Span<(SKPoint Point, float Pressure)> paintedPoints = points.Length <= 64
            ? stackalloc (SKPoint, float)[points.Length] : new (SKPoint, float)[points.Length];
        var count = 0;
        foreach (var (point, pressure) in points)
        {
            if (TrackStrokePointer(point, pressure) is not { } painted) continue;
            lastStrokeEnd = painted;
            paintedPoints[count++] = (strokeToLayer.MapPoint(painted), PressureSensitive ? pressure : 1);
        }
        if (count == 0) return;
#if CANVAS_PERFORMANCE
        var dabbing = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        var changed = current.AddPoints(paintedPoints[..count]);
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("brush dabs", dabbing);
#endif
        PublishStrokeDamage(current, changed);
    }

    private SKPoint? TrackStrokePointer(SKPoint point, float pressure)
    {
        strokePressure = pressure;
        smoothingPointer = point;
        if (!IsSmoothing) smoothingAnchor = point;
        return Smoothed(point);
    }

    /// <summary>
    /// Where the brush actually is with Smoothing on: it trails the pointer on a string and only moves once the
    /// pointer pulls that string taut, the model Photoshop uses. The string's length is in screen points, so it feels
    /// the same however far the canvas is zoomed in. Null while the string is still slack, which is the whole point:
    /// those jitters never reach the stroke.
    /// </summary>
    private SKPoint? Smoothed(SKPoint point)
    {
        if (!IsSmoothing || smoothingAnchor is not { } anchor) return point;
        var radius = Brush.Smoothing / Math.Max(0.01, ViewZoom);
        float dx = point.X - anchor.X, dy = point.Y - anchor.Y;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        if (distance <= radius) return null;
        var step = (float)((distance - radius) / distance);
        var moved = new SKPoint(anchor.X + dx * step, anchor.Y + dy * step);
        smoothingAnchor = moved;
        return moved;
    }

    /// <summary>Smoothing is offered for Paint and Erase; healing, cloning and smearing keep their own feel.</summary>
    private bool IsSmoothing => strokeMode is BrushMode.Paint or BrushMode.Erase && Brush.Smoothing > 0;

    private void Paint(SKPoint point, float pressure)
    {
        if (stroke is not { } current) return;
#if CANVAS_PERFORMANCE
        var dabbing = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        var changed = current.AddPoint(strokeToLayer.MapPoint(point), PressureSensitive ? pressure : 1);
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("brush dabs", dabbing);
#endif
        if (!ReferenceEquals(stroke, current)) return;
        lastStrokeEnd = point;
        PublishStrokeDamage(current, changed);
    }

    private void PublishStrokeDamage(BrushStroke current, SKRectI changed)
    {
        if (changed.IsEmpty || !ReferenceEquals(stroke, current) || strokeLayer is not { } layer) return;
        if (IsEditingComponent)
        {
            Pixels.ConstrainChannels(current.Working, strokeOriginal!, EditingRgbChannels, changed);
            if (!ReferenceEquals(stroke, current)) return;
        }
        strokeEffectBase?.AddDamage(changed);
        strokeEffectGrid?.MarkDirty(changed);
        // A clipping base or a folder/adjustment mask can affect other layers within this area.
        Invalidate(StrokeDamageArea(current, layer, changed));
    }

    private SKRectI StrokeDamageArea(BrushStroke current, Layer layer, SKRectI changed)
    {
        var area = Geometry.RoundOut(current.ToDocument.MapRect(SKRect.Create(changed.Left, changed.Top, changed.Width, changed.Height)));
        if (StrokeCanUsePatch(layer) is { } effects)
        {
            // A reduced view can sample over the changed source pixels from an adjacent pixel.
            var m = layer.Matrix;
            var halo = (int)Math.Ceiling(LayerEffectsRenderer.PatchHalo(effects) * Math.Max(m.ScaleX, m.ScaleY)
                + 2 / Math.Clamp(ViewZoom, .001, 1));
            area.Inflate(halo, halo);
        }
        else if (layer.Effects?.Visible().IsEmpty == false || layer.HasWarp)
            area = Geometry.Union(area, AffectedArea(layer));
        area.Inflate(strokeSamplingMargin, strokeSamplingMargin);
        return area;
    }

    private static bool CanPatchStroke(BrushMode mode) => mode is BrushMode.Paint or BrushMode.Erase or BrushMode.Heal;

    private LayerEffects? StrokeCanUsePatch(Layer layer) =>
        CanPatchStroke(strokeMode) ? LayerEffectsRenderer.PatchEffects(layer, allowScaled: document.WorkingDepth == ColorDepth.Eight) : null;

    private LayerEffectsRenderer.Patch? StrokeEffectPatch(SKRectI targetArea, RenderView view)
    {
        var finishing = finishingStrokeEffect;
        finishingStrokeEffect = null;
        var layer = strokeLayer ?? (finishing is { } id ? document.Find(id) : null);
        if (document.WorkingDepth != ColorDepth.Eight || layer == null
            || StrokeCanUsePatch(layer) is not { } effects)
            return null;
        var matrix = layer.Matrix;
        var x = view.Origin.X - matrix.TransX;
        var y = view.Origin.Y - matrix.TransY;
        var halo = (int)Math.Ceiling(DocumentRenderer.SamplingMargin(document) * view.Scale);
        targetArea.Inflate(halo, halo);
        var local = new SKRect(
            x + targetArea.Left / view.Scale, y + targetArea.Top / view.Scale,
            x + targetArea.Right / view.Scale, y + targetArea.Bottom / view.Scale);
        var scaled = matrix.ScaleX != 1 || matrix.ScaleY != 1;
        // The effect kernel operates in layer pixels. Keep the full image origin for
        // fractional sampling and choose the same pyramid level as DrawBitmap.
        var localArea = Geometry.RoundOut(new SKRect(local.Left / matrix.ScaleX, local.Top / matrix.ScaleY,
            local.Right / matrix.ScaleX, local.Bottom / matrix.ScaleY));
        var nativeGrid = !scaled && view.Scale == 1 && x == MathF.Round(x) && y == MathF.Round(y);
        var scale = scaled ? (float)Math.Sqrt((double)(view.Scale * matrix.ScaleX) * (view.Scale * matrix.ScaleY)) : view.Scale;
        var grid = strokeEffectGrid ?? (stroke != null ? strokeEffectGrid = new() : null);
        return LayerEffectsRenderer.RenderPatch(layer, localArea, effects, scale, nativeGrid, strokeEffectBase, grid);
    }

    public void EndStroke()
    {
        if (stroke is not { } current || strokeLayer == null) return;
        var layer = strokeLayer;
        // Smoothing leaves the brush short of the pointer; the stroke ends where the hand did.
        if (IsSmoothing && smoothingPointer is { } pointer && smoothingAnchor is { } anchor && pointer != anchor) Paint(pointer, strokePressure);
        if (!ReferenceEquals(stroke, current)) return;
        if (stroke.Touched.IsEmpty)
        {
            SetTarget(layer, strokeOriginal!, constrainChannels: false);
            CloseStroke();
            Cancel();
            PrepareFirstBrushDab();
            return;
        }
        if (strokeMode is BrushMode.Heal or BrushMode.Healing)
        {
            var touched = stroke.Touched;
            using var mask = stroke.CoverageMask();
            if (strokeMode == BrushMode.Healing)
            {
                var coverage = mask.GetPixelSpan();
                var opacity = Math.Clamp(Brush.Opacity, 0, 1);
                var stride = mask.RowBytes;
                for (var y = touched.Top; y < touched.Bottom; y++)
                {
                    var row = coverage.Slice(y * stride + touched.Left, touched.Width);
                    for (var x = 0; x < row.Length; x++) row[x] = (byte)(row[x] * opacity);
                }
            }
            if ((long)stroke.Touched.Width * stroke.Touched.Height > Inpaint.MaxArea)
            {
                CloseStroke();
                Cancel();
                Problem?.Invoke("That area is too large to heal in one stroke. Heal it in smaller strokes.");
                return;
            }
            var selection = SelectionInTargetSpace(layer);
            using var donorExclusion = selection != null && strokeMode == BrushMode.Heal ? Pixels.Clone(mask) : null;
            if (selection != null)
            {
                // Search for donors for the ACTUAL repair area, not the entire brush footprint
                // outside a selection. Keep partial coverage for the final selection mix, once.
                var coverage = mask.GetPixelSpan(); var allowed = selection.GetPixelSpan();
                int maskStride = mask.RowBytes, selectionStride = selection.RowBytes;
                for (var y = touched.Top; y < touched.Bottom; y++)
                for (var x = touched.Left; x < touched.Right; x++)
                    if (allowed[y * selectionStride + x] == 0) coverage[y * maskStride + x] = 0;
                Pixels.Invalidate(mask);
            }
            // A single translated donor serves a dab. A long stroke may cross several different materials.
            bool singleDab = Math.Max(touched.Width, touched.Height) <= Brush.Size * 2;
            SKBitmap repair;
            if (retouchDonor is { } donor)
            {
                using var visible = DocumentRenderer.Flatten(donor.Document, donor.Options);
                using var sample = MapStrokeSample(visible, strokeOriginal!, SKPoint.Empty);
                using var hard = Pixels.Clone(mask);
                var coverage = hard.GetPixelSpan();
                var stride = hard.RowBytes;
                for (var y = touched.Top; y < touched.Bottom; y++)
                {
                    var row = coverage.Slice(y * stride + touched.Left, touched.Width);
                    for (var x = 0; x < row.Length; x++) if (row[x] > 0) row[x] = 255;
                }
                Pixels.Invalidate(hard);
                repair = strokeMode == BrushMode.Healing
                    ? PatchBlend.Blend(sample, stroke.CloneSource!, hard, stroke.CloneOffset)
                    : Inpaint.Fill(sample, hard, donorExclusion, coherentSpot: singleDab);
                // Write only the stroke onto the retouch layer. Coverage is applied once,
                // not first to the composite and then again when transferring its pixels.
                repair = MixBySelection(strokeOriginal!, repair, mask);
            }
            else if (strokeMode == BrushMode.Healing) repair = PatchBlend.Blend(strokeOriginal!, stroke.CloneSource!, mask, stroke.CloneOffset);
            else repair = Inpaint.Fill(strokeOriginal!, mask, donorExclusion, coherentSpot: singleDab);
            var healed = MixBySelection(strokeOriginal!, repair, selection);
            if (EffectiveLocks(layer).HasFlag(LayerLocks.Transparency))
            {
                var locked = Pixels.WithAlphaOf(healed, strokeOriginal!); healed.Dispose(); healed = locked;
            }
            if (selection != document.Selection) selection?.Dispose();
            SetTarget(layer, healed);
            Invalidate(AffectedArea(layer));
        }
        var background = strokeFramePixels is { PreferWorker: true } or { HasCapture: true };
        var effectBase = strokeEffectBase;
        strokeEffectBase = null;
        if (background && effectBase != null && ReferenceEquals(layer.Pixels, current.Working))
        {
            committedStrokeEffect?.Basis.Dispose();
            committedStrokeEffect = new(layer.Id, current.Working, layer.Matrix, effectBase);
            effectBase = null;
        }
        using var synchronousEffect = effectBase;
        CloseStroke(reuseLevels: strokeMode is not (BrushMode.Heal or BrushMode.Healing));
        if (strokeMode != BrushMode.Heal && document.WorkingDepth == ColorDepth.Eight && StrokeCanUsePatch(layer) != null
            && (background || synchronousEffect == null || !LayerEffectsRenderer.CacheStroke(layer, synchronousEffect)))
            finishingStrokeEffect = layer.Id;
        Commit();
        IsCompletingCanvasStroke = background;
        try
        {
            // Replace any interactive sampling with canonical committed pixels.
            if (background)
            {
                var matrix = layer.Matrix;
                IsCommittingNativeRasterStroke = strokeMode is BrushMode.Paint or BrushMode.Erase &&
                    document.WorkingDepth == ColorDepth.Eight && document.SceneCamera == null &&
                    !IsEditingChannel && !IsEditingMask && ReferenceEquals(layer.Pixels, current.Working) &&
                    layer is { Kind: LayerKind.Raster, Effects: null, Mask: null, VectorMask: null, FilterSource: null, HasWarp: false } &&
                    matrix == SKMatrix.CreateTranslation(matrix.TransX, matrix.TransY) &&
                    matrix.TransX == MathF.Round(matrix.TransX) && matrix.TransY == MathF.Round(matrix.TransY);
                Invalidate(StrokeDamageArea(current, layer, current.Touched));
            }
            NotifyLayerChange(LayerChangeKind.Stroke, layer);
        }
        finally
        {
            IsCommittingNativeRasterStroke = false;
            IsCompletingCanvasStroke = false;
        }
        PrepareFirstBrushDab();
    }

    public void CancelStroke()
    {
        if (stroke == null) return;
        finishingStrokeEffect = null;
        CloseStroke();
        Cancel();
        PrepareFirstBrushDab();
    }

    private void CloseStroke(bool reuseLevels = false)
    {
        if (stroke != null)
        {
            Pixels.SetLive(stroke.Working, false);
            Pixels.InvalidateCaches(stroke.Working);
            if (reuseLevels && strokeOriginal != null)
                Pixels.SeedStrokeLevels(strokeOriginal, stroke.Working, stroke.Touched);
        }
        if (stroke?.CloneSource != null && !ReferenceEquals(stroke.CloneSource, strokeOriginal)) stroke.CloneSource.Dispose();
        stroke?.Dispose();
        stroke = null;
        strokeFramePixels?.Release();
        strokeFramePixels = null;
        strokeLayer = null;
        strokeOriginal = null;
        strokeEffectBase?.Dispose();
        strokeEffectBase = null;
        strokeEffectGrid?.Dispose();
        strokeEffectGrid = null;
        retouchDonor = null;
        smoothingAnchor = smoothingPointer = null;
    }
}
