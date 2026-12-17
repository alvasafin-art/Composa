using Composa.Filters;
using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using Composa.Selections;
using SkiaSharp;

namespace Composa.Editing;

public sealed class ClipboardImage(SKBitmap pixels, SKPointI origin)
{
    public SKBitmap Pixels { get; } = pixels;
    public SKPointI Origin { get; } = origin;
}

/// <summary>
/// Whole layers copied with nothing selected. Paste brings them back complete (folder contents, masks, effects,
/// editable text and shapes, adjustments): in the project they came from as copies above the active layer, in
/// another project centered on its canvas. The layers are clones sharing the source's immutable bitmaps.
/// </summary>
public sealed class ClipboardLayers(IReadOnlyList<Layer> layers, EditorSession source, int canvasWidth, int canvasHeight)
{
    /// <summary>Bottom to top, roots only: a layer inside a copied folder comes with the folder.</summary>
    public IReadOnlyList<Layer> Layers { get; } = layers;
    public EditorSession Source { get; } = source;
    public int CanvasWidth { get; } = canvasWidth;
    public int CanvasHeight { get; } = canvasHeight;
    public Composa.ColorManagement.RgbProfile Profile { get; } = source.Document.Profile;
    public ColorDepth Depth { get; } = source.Document.WorkingDepth;
}

public sealed partial class EditorSession
{
    /// <summary>Pixels copied inside the app, shared by every open project.</summary>
    private static ClipboardImage? clipboard;
    public static ClipboardImage? Clipboard
    {
        get => clipboard;
        set { clipboard = value; CopiedLayers = null; }
    }
    /// <summary>Layers copied whole (Copy with nothing selected), shared by every open project. Set alongside <see cref="Clipboard"/> and cleared by a pixel copy.</summary>
    public static ClipboardLayers? CopiedLayers { get; set; }

    /// <summary>The active layer when it (or its mask) can take pixel edits.</summary>
    public Layer? EditableLayer => IsEditingAlphaChannel ? alphaChannelProxy : ActiveLayer is { } layer && !PixelsLocked(layer) && (IsEditingMask || (layer.Pixels != null && !layer.IsLive)) ? layer : null;

    public bool CanEditPixels => EditableLayer != null;

    /// <summary>Fill also recolors live text: a text layer with nothing selected takes the color as its own.</summary>
    public bool CanFill => CanEditPixels || (!IsEditingMask && !IsEditingComponent && document.Selection == null && ActiveLayer is { Text: not null } text && !PixelsLocked(text));

    private SKBitmap Target(Layer layer)
    {
        PreparePixelTarget(layer);
        return IsEditingMask ? MaskTarget(layer)! : layer.Pixels!;
    }

    private SKBitmap? MaskTarget(Layer layer) => EditingAlphaChannel is { } name ? document.AlphaChannels[name] : IsEditingSmartFilterMask ? layer.SmartFilterMask : layer.Mask;
    private byte MaskTargetDefault(Layer layer) => IsEditingAlphaChannel ? (byte)0 : IsEditingSmartFilterMask ? layer.SmartFilterMaskDefault : layer.MaskDefault;
    private void SetMaskTargetDefault(Layer layer, byte value)
    {
        if (IsEditingAlphaChannel) return;
        if (IsEditingSmartFilterMask) layer.SmartFilterMaskDefault = value; else layer.MaskDefault = value;
    }

    private SKBitmap SetTarget(Layer layer, SKBitmap bitmap, bool constrainChannels = true)
    {
        if (IsEditingComponent && constrainChannels && layer.Pixels is { } before && !ReferenceEquals(before, bitmap)) Pixels.ConstrainChannels(bitmap, before, EditingRgbChannels);
        if (!IsEditingMask && !IsEditingComponent && !IsStroking && layer.Pixels is { } original && EffectiveLocks(layer).HasFlag(LayerLocks.Transparency)
            && !ReferenceEquals(bitmap, original)) bitmap = Pixels.WithAlphaOf(bitmap, original);
        StoreTarget(layer, bitmap);
        return bitmap;
    }

    private void StoreTarget(Layer layer, SKBitmap bitmap)
    {
        if (EditingAlphaChannel is { } alpha) document.AlphaChannels[alpha] = bitmap;
        else if (IsEditingSmartFilterMask) layer.SmartFilterMask = bitmap;
        else if (IsEditingMask) layer.Mask = bitmap; else layer.Pixels = bitmap;
    }

    /// <summary>The matrix from the edit target's pixel grid to the document.</summary>
    public SKMatrix TargetMatrix(Layer layer) => IsEditingAlphaChannel ? SKMatrix.Identity : IsEditingSmartFilterMask ? layer.SmartFilterMaskMatrix : IsEditingMask ? DocumentRenderer.MaskMatrix(layer) : layer.Matrix;

    /// <summary>The selection resampled into the edit target's grid, or null when nothing is selected.</summary>
    private SKBitmap? SelectionInTargetSpace(Layer layer)
    {
        if (document.Selection == null) return null;
        if (IsEditingMask && MaskTarget(layer) is { } mask)
        {
            var result = Pixels.NewMask(mask.Width, mask.Height);
            if (TargetMatrix(layer).TryInvert(out var inverse))
            {
                using var canvas = new SKCanvas(result);
                canvas.SetMatrix(in inverse);
                canvas.DrawImage(Pixels.ImageOf(document.Selection), 0, 0, DocumentRenderer.SamplingFor(inverse));
            }
            return result;
        }
        if (layer.Pixels == null) return document.Selection;
        return SelectionInLayerSpace(layer);
    }

    /// <summary>Grows a pure-translation layer so its bitmap covers the whole canvas, making every canvas pixel paintable.</summary>
    public void EnsureCoversCanvas(Layer layer)
    {
        if (layer.Pixels is not { } pixels) return;
        if (!layer.Transform.IsPureTranslation(pixels.Width, pixels.Height)) { PadToCoverCanvas(layer); return; }
        int x = (int)layer.Transform.X, y = (int)layer.Transform.Y;
        var have = new SKRectI(x, y, x + pixels.Width, y + pixels.Height);
        var want = Geometry.Union(have, document.Bounds);
        if (want == have || (long)want.Width * want.Height > DocumentLimits.MaxSurfacePixels) return;
        var grown = Pixels.NewLike(pixels, want.Width, want.Height, layerStorage: true);
        using (var canvas = new SKCanvas(grown)) canvas.DrawImage(Pixels.ImageOf(pixels), have.Left - want.Left, have.Top - want.Top);
        var maskPlacement = layer.MaskTransform != null ? layer.MaskMatrix : (SKMatrix?)null;
        layer.Pixels = grown;
        if (maskPlacement == null && layer.Mask is { } mask) layer.Mask = GrownMask(mask, want.Width, want.Height, have.Left - want.Left, have.Top - want.Top);
        layer.Transform = LayerTransform.Identity(want.Width, want.Height) with { X = want.Left, Y = want.Top };
        if (layer.MaskLinked && maskPlacement is { } placement) layer.PlaceMask(placement);
    }

    /// <summary>
    /// Grows the layer to the canvas for an edit that may reach past the layer's own pixels. Editing a mask, the mask
    /// grows with its layer, as it shares the layer's grid; the mask of live text or a live shape stays as it is,
    /// because the layer's pixels are remade from the text or shape and would not keep the growth.
    /// </summary>
    private void GrowToCanvas(Layer layer)
    {
        if (IsEditingAlphaChannel || IsEditingComponent) return;
        PreparePixelTarget(layer);
        if (IsEditingSmartFilterMask) { GrowIndependentMask(layer, smartFilter: true); return; }
        if (IsEditingMask && layer.MaskTransform != null) { GrowIndependentMask(layer); return; }
        if (!IsEditingMask || !layer.IsLive) EnsureCoversCanvas(layer);
    }

    private void GrowIndependentMask(Layer layer, bool smartFilter = false)
    {
        var mask = smartFilter ? layer.SmartFilterMask! : layer.Mask!; var matrix = smartFilter ? layer.SmartFilterMaskMatrix : layer.MaskMatrix;
        if (!matrix.TryInvert(out var inverse)) return;
        var needed = inverse.MapRect(new SKRect(0, 0, document.Width, document.Height));
        if (!new[] { needed.Left, needed.Top, needed.Right, needed.Bottom }.All(float.IsFinite)) return;
        var want = Geometry.Union(new SKRectI(0, 0, mask.Width, mask.Height), Geometry.RoundOut(needed));
        if (want == new SKRectI(0, 0, mask.Width, mask.Height) || !DocumentLimits.FitsSurface(want.Width, want.Height)) return;
        var bytes = (long)want.Width * want.Height;
        if (document.RasterPixels() + (bytes - mask.ByteCount + 3) / 4 > DocumentLimits.DocumentPixelBudget) return;
        var grown = GrownMask(mask, want.Width, want.Height, -want.Left, -want.Top, smartFilter ? layer.SmartFilterMaskDefault : layer.MaskDefault);
        if (smartFilter)
        {
            layer.SmartFilterMask = grown; layer.SmartFilterMaskX += want.Left; layer.SmartFilterMaskY += want.Top;
        }
        else { layer.Mask = grown; layer.PlaceMask(SKMatrix.CreateTranslation(want.Left, want.Top).PostConcat(matrix)); }
    }

    /// <summary>
    /// The mask placed at (<paramref name="left"/>, <paramref name="top"/>) on a larger one. New area is the mask's
    /// background (<see cref="Pixels.MaskBackground"/>): a hide-all mask stays black, any other mask reveals it.
    /// </summary>
    private static SKBitmap GrownMask(SKBitmap mask, int width, int height, int left, int top, byte? outside = null)
    {
        var grown = Pixels.NewLayerMask(width, height, outside ?? Pixels.MaskBackground(mask));
        using var canvas = new SKCanvas(grown);
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
        canvas.DrawImage(Pixels.ImageOf(mask), new SKRect(left, top, left + mask.Width, top + mask.Height), paint);
        return grown;
    }

    /// <summary>
    /// The same for a scaled, flipped or rotated layer: transparent source pixels are added around the bitmap until the
    /// canvas is covered, and the placement is adjusted so that the existing pixels stay exactly where they are.
    /// </summary>
    private void PadToCoverCanvas(Layer layer)
    {
        var pixels = layer.Pixels!;
        var t = layer.Transform;
        if (t.Distort != null || !layer.Matrix.TryInvert(out var inverse)) return;
        var needed = inverse.MapRect(new SKRect(0, 0, document.Width, document.Height));
        int left = Math.Max(0, (int)Math.Ceiling(-needed.Left)), top = Math.Max(0, (int)Math.Ceiling(-needed.Top));
        int right = Math.Max(0, (int)Math.Ceiling(needed.Right - pixels.Width)), bottom = Math.Max(0, (int)Math.Ceiling(needed.Bottom - pixels.Height));
        if (left + top + right + bottom == 0) return;
        long width = pixels.Width + left + right, height = pixels.Height + top + bottom;
        if (!DocumentLimits.FitsSurface(width, height)) return;

        var grown = Pixels.NewLike(pixels, (int)width, (int)height, layerStorage: true);
        using (var canvas = new SKCanvas(grown)) canvas.DrawBitmap(pixels, left, top);
        var maskPlacement = layer.MaskTransform != null ? layer.MaskMatrix : (SKMatrix?)null;
        layer.Pixels = grown;
        if (maskPlacement == null && layer.Mask is { } mask) layer.Mask = GrownMask(mask, (int)width, (int)height, left, top);

        // In the unrotated frame the padding extends the box; flips swap which side it lands on.
        double sx = t.Width / pixels.Width, sy = t.Height / pixels.Height;
        double padLeft = (t.FlipHorizontal ? right : left) * sx, padTop = (t.FlipVertical ? bottom : top) * sy;
        double x = t.X - padLeft, y = t.Y - padTop, w = width * sx, h = height * sy;
        // The box turns about its center, which has just moved by delta; shifting the box by R·delta - delta keeps
        // every existing pixel where it was.
        double deltaX = x + w / 2 - (t.X + t.Width / 2), deltaY = y + h / 2 - (t.Y + t.Height / 2);
        double radians = t.Rotation * Math.PI / 180, cos = Math.Cos(radians), sin = Math.Sin(radians);
        x += deltaX * cos - deltaY * sin - deltaX;
        y += deltaX * sin + deltaY * cos - deltaY;
        layer.Transform = t with { X = x, Y = y, Width = w, Height = h };
        if (layer.MaskLinked && maskPlacement is { } placement) layer.PlaceMask(placement);
    }

    /// <summary>original + (modified - original) × selection, for both color and mask bitmaps. Takes ownership of <paramref name="modified"/>.</summary>
    public static unsafe SKBitmap MixBySelection(SKBitmap original, SKBitmap modified, SKBitmap? selection, CancellationToken cancellation = default)
    {
        if (selection == null) return modified;
        int width = original.Width, height = original.Height;
        int maskWidth = selection.Width, maskHeight = selection.Height, maskStride = selection.RowBytes;
        if (original.ColorType == SKColorType.RgbaF32)
        {
            if (modified.ColorType != SKColorType.RgbaF32) throw new InvalidOperationException("A high precision edit cannot use display pixels.");
            var before = new PixelBuffer(original); var after = new PixelBuffer(modified);
            var coverage = selection.GetPixelSpan();
            for (var y = 0; y < height; y++)
            {
                cancellation.ThrowIfCancellationRequested();
                for (var x = 0; x < width; x++)
                {
                    var amount = x < maskWidth && y < maskHeight ? coverage[y * maskStride + x] / 255f : 0;
                    after.Write(x, y, before.Read(x, y) * (1 - amount) + after.Read(x, y) * amount);
                }
            }
            Pixels.Invalidate(modified);
            return modified;
        }
        var bpp = original.BytesPerPixel;
        byte* o = (byte*)original.GetPixels(), m = (byte*)modified.GetPixels(), s = (byte*)selection.GetPixels();
        int originalStride = original.RowBytes, modifiedStride = modified.RowBytes;
        FilterExecution.For(0, height, y =>
        {
            byte* orow = o + (long)y * originalStride, mrow = m + (long)y * modifiedStride;
            for (var x = 0; x < width; x++)
            {
                var cover = x < maskWidth && y < maskHeight ? s[(long)y * maskStride + x] : 0;
                if (cover == 255) continue;
                for (var c = 0; c < bpp; c++)
                {
                    var i = x * bpp + c;
                    mrow[i] = (byte)(orow[i] + ((mrow[i] - orow[i]) * cover + 127) / 255);
                }
            }
        }, cancellation);
        return modified;
    }

    // ---- Fill and clear -----------------------------------------------------------------------------------------

    /// <summary>Connected foreground fill in target coordinates, intersected with the document selection.</summary>
    public void BucketFill(SKPoint point)
    {
        if (EditableLayer is not { } layer) { Problem?.Invoke("Select a raster layer or a layer mask to use Paint Bucket."); return; }
        Apply("Paint Bucket", () =>
        {
            GrowToCanvas(layer);
            if (!TargetMatrix(layer).TryInvert(out var inverse)) return;
            var local = inverse.MapPoint(point);
            var original = Target(layer);
            using var sample = IsEditingMask ? MaskToColor(original) : IsEditingComponent && Pixels.IsSingleChannel(EditingRgbChannels) ? Pixels.ExtractChannel(original, EditingRgbChannels) : Pixels.Clone(original);
            using var region = MagicWand.Select(sample, (int)Math.Floor(local.X), (int)Math.Floor(local.Y), WandTolerance, true, smooth: false);
            var selection = SelectionInTargetSpace(layer);
            try
            {
                if (selection != null)
                {
                    var r = region.GetPixelSpan(); var s = selection.GetPixelSpan();
                    for (var y = 0; y < region.Height; y++) for (var x = 0; x < region.Width; x++)
                        r[y * region.RowBytes + x] = (byte)(r[y * region.RowBytes + x] * (x < selection.Width && y < selection.Height ? s[y * selection.RowBytes + x] : 0) / 255);
                    Pixels.Invalidate(region);
                }
                var filled = Pixels.Clone(original);
                if (IsEditingMask) filled.GetPixelSpan().Fill((byte)((Foreground.Red * 54 + Foreground.Green * 183 + Foreground.Blue * 19) >> 8));
                else Pixels.FillWorking(filled, ChannelPaintColor(Foreground));
                SetTarget(layer, MixBySelection(original, filled, region));
            }
            finally { if (selection != document.Selection) selection?.Dispose(); }
        });
        Invalidate(AffectedArea(layer)); LayersChanged?.Invoke();
    }

    public void Fill(SKColor color, string name = "Fill")
    {
        if (!IsEditingMask && !IsEditingComponent && document.Selection == null && ActiveLayer is { Text: not null } text && RecolorText(text, color)) return;
        if (EditableLayer is not { } layer) return;
        Apply(name, () =>
        {
            // On a mask too, a fill covers the whole canvas, past the mask's own area, as the brush can.
            GrowToCanvas(layer);
            var original = Target(layer);
            var filled = Pixels.Clone(original);
            if (IsEditingMask) filled.GetPixelSpan().Fill((byte)((color.Red * 54 + color.Green * 183 + color.Blue * 19) >> 8));
            else Pixels.FillWorking(filled, ChannelPaintColor(color));
            var selection = SelectionInTargetSpace(layer);
            SetTarget(layer, MixBySelection(original, filled, selection));
            if (IsEditingMask && document.Selection == null) SetMaskTargetDefault(layer, filled.GetPixel(0, 0).Alpha);
            if (selection != document.Selection) selection?.Dispose();
        });
        Invalidate(AffectedArea(layer));
        LayersChanged?.Invoke();
    }

    /// <summary>Delete: erases the selected pixels (or paints the mask black).</summary>
    public void ClearSelection()
    {
        if (!IsEditingMask && !IsEditingComponent && ActiveLayer is { } locked && EffectiveLocks(locked).HasFlag(LayerLocks.Transparency)) return;
        if (EditableLayer is not { } layer || document.Selection == null) return;
        Apply("Clear", () =>
        {
            var original = Target(layer);
            var cleared = Pixels.Clone(original);
            cleared.Erase(SKColors.Transparent);
            var selection = SelectionInTargetSpace(layer);
            SetTarget(layer, MixBySelection(original, cleared, selection));
            if (selection != document.Selection) selection?.Dispose();
        });
        Invalidate(AffectedArea(layer));
        LayersChanged?.Invoke();
    }

    // ---- Previewed adjustments and filters ----------------------------------------------------------------------

    private Layer? previewLayer;
    private SKBitmap? previewOriginal;
    private SKBitmap? previewOriginalMask;
    private byte previewMaskDefault;
    private LayerTransform? previewTransform;
    private SKBitmap? previewSelection;

    public bool IsPreviewing => previewLayer != null;
    /// <summary>The untouched pixels behind the running preview, for histograms.</summary>
    public SKBitmap? PreviewOriginal => previewOriginal;
    /// <summary>The borrowed selection resampled to the preview's source grid.</summary>
    public SKBitmap? PreviewSelectionInPixels => previewSelection;

    /// <summary>Starts a live, cancellable change to the active layer's pixels or mask.</summary>
    /// <param name="coverCanvas">Grow the layer to the canvas first, for edits that may fill beyond the layer's own edges.</param>
    public bool BeginPreview(string name, bool coverCanvas = false)
    {
        if (EditableLayer is not { } layer) return false;
        Begin(name);
        if (coverCanvas && !IsEditingMask && !IsEditingComponent) EnsureCoversCanvas(layer);
        previewLayer = layer;
        previewOriginal = Target(layer);
        previewOriginalMask = IsEditingMask ? MaskTarget(layer) : layer.Mask;
        previewMaskDefault = MaskTargetDefault(layer);
        previewTransform = layer.Transform;
        previewSelection = SelectionInTargetSpace(layer);
        return true;
    }

    public void PreviewAdjustment(Adjustment adjustment) => Preview(source =>
    {
        if (source.ColorType != SKColorType.Alpha8)
        {
            var copy = Pixels.Clone(source);
            adjustment.Apply(copy, (int)(previewTransform?.X ?? 0), (int)(previewTransform?.Y ?? 0));
            return (copy, 0, 0);
        }
        using var color = MaskToColor(source);
        adjustment.Apply(color);
        if (previewSelection == null && previewLayer != null && adjustment is InvertAdjustment)
            SetMaskTargetDefault(previewLayer, (byte)(255 - previewMaskDefault));
        return (ColorToMask(color), 0, 0);
    });

    /// <summary>
    /// Starts a filter's live preview. Vignette also paints an empty layer, which has no pixels of its own yet: the
    /// layer is grown to the canvas first, and the vignette then frames and fills the whole canvas.
    /// </summary>
    public bool BeginFilter(FilterKind kind)
    {
        var fillsCanvas = kind == FilterKind.Vignette && !IsEditingMask && EditableLayer is { Pixels: { } pixels } && IsClear(pixels);
        if (!BeginPreview(FilterSettings.DisplayName(kind), coverCanvas: fillsCanvas)) return false;
        previewFillsClear = fillsCanvas;
        return true;
    }

    private bool previewFillsClear;

    private static unsafe bool IsClear(SKBitmap pixels)
    {
        if (pixels.ColorType == SKColorType.RgbaF32) return Pixels.ContentBounds(pixels).IsEmpty;
        var data = (byte*)pixels.GetPixels();
        for (var y = 0; y < pixels.Height; y++)
        {
            var row = data + (long)y * pixels.RowBytes;
            for (var x = 3; x < pixels.Width * 4; x += 4) if (row[x] != 0) return false;
        }
        return true;
    }

    public void PreviewFilter(FilterSettings settings)
    {
        var adjusted = FilterForPreview(settings);
        Preview(source => FilterPixels(source, adjusted));
    }

    /// <summary>Computes against the immutable preview input. Only the current request may publish its result.</summary>
    public Task<bool> PreviewFilterAsync(FilterSettings settings, Func<bool> current) =>
        PreviewFilterAsync(settings, current, default(CameraRawPreview));

    public Task<bool> PreviewFilterAsync(FilterSettings settings, Func<bool> current, (bool Shadows, bool Highlights) clipping) =>
        PreviewFilterAsync(settings, current, new CameraRawPreview(CameraRawPreviewMode.Grade, ShadowWarning: clipping.Shadows, HighlightWarning: clipping.Highlights));

    public async Task<bool> PreviewFilterAsync(FilterSettings settings, Func<bool> current, CameraRawPreview preview)
    {
        if (previewLayer is not { } layer || previewOriginal is not { } original || !current()) return false;
        var edit = pendingBefore;
        var adjusted = FilterForPreview(settings);
        var channels = EditingRgbChannels;
        var extract = IsEditingComponent && Pixels.IsSingleChannel(channels);
        var (result, growX, growY) = await Task.Run(() =>
        {
            using var component = extract ? Pixels.ExtractChannel(original, channels) : null;
            return FilterPixels(component ?? original, adjusted, preview);
        });
        if (!current() || pendingBefore != edit || previewOriginal != original || previewLayer != layer) { result.Dispose(); return false; }
        ApplyPreviewResult(layer, original, AffectedArea(layer), result, growX, growY, true);
        return true;
    }

    /// <summary>Converts document-space effect parameters to the active preview's unchanged source grid.</summary>
    public FilterSettings FilterForPreview(FilterSettings settings)
    {
        // Radii and distances are given in document pixels; a scaled-down photo has several source pixels to each.
        if (previewLayer is { } target)
        {
            var matrix = !IsEditingMask && previewTransform != null && previewOriginal != null
                ? previewTransform.Matrix(previewOriginal.Width, previewOriginal.Height) : TargetMatrix(target);
            var scale = Math.Sqrt(Math.Abs(matrix.ScaleX * matrix.ScaleY - matrix.SkewX * matrix.SkewY));
            if (scale > 1e-6 && Math.Abs(scale - 1) > 1e-3)
                settings = settings with { Radius = settings.Radius / scale, BloomRadius = settings.BloomRadius / scale, TonalRadius = settings.TonalRadius / scale, CameraRawScale = 1 / scale, Painterly = settings.Painterly with { BrushSize = settings.Painterly.BrushSize / scale } };
            if (settings.Kind == FilterKind.ProgressiveBlur && matrix.TryInvert(out var sourceMatrix))
            {
                var blur = settings.ProgressiveBlur;
                settings = settings with { ProgressiveBlur = blur with
                {
                    From = blur.From * settings.CameraRawScale, To = blur.To * settings.CameraRawScale,
                    Start = blur.Start is { } start ? sourceMatrix.MapPoint(start) : null,
                    End = blur.End is { } end ? sourceMatrix.MapPoint(end) : null
                } };
            }
            if (settings.Kind == FilterKind.RgbSplit && matrix.TryInvert(out var rgbSource))
            {
                var split = settings.RgbSplit;
                settings = settings with { RgbSplit = split with
                {
                    Distance = split.Distance * settings.CameraRawScale, Blur = split.Blur * settings.CameraRawScale,
                    Center = split.Center is { } center ? rgbSource.MapPoint(center) : null,
                    Reach = split.Reach * settings.CameraRawScale
                } };
            }
            // A floating layer's blur spreads past its edges; one that fills the canvas has nothing to spread into.
            var bounds = previewOriginal != null
                ? matrix.MapRect(SKRect.Create(previewOriginal.Width, previewOriginal.Height))
                : new SKRect(0, 0, document.Width, document.Height);
            settings = settings with { ClampEdges = bounds.Left <= 0.5f && bounds.Top <= 0.5f && bounds.Right >= document.Width - 0.5f && bounds.Bottom >= document.Height - 0.5f };
            if (settings.Kind == FilterKind.Vignette)
            {
                // An empty layer takes the vignette across the canvas; a layer with pixels is framed and recolored as it is.
                SKRect? frame = null;
                if (previewFillsClear && matrix.TryInvert(out var inverse)) frame = inverse.MapRect(new SKRect(0, 0, document.Width, document.Height));
                settings = settings with { VignetteFillsClear = previewFillsClear, VignetteFrame = frame };
            }
        }
        return settings;
    }

    private static (SKBitmap Result, int GrowX, int GrowY) FilterPixels(SKBitmap source, FilterSettings settings,
        CameraRawPreview preview = default, CameraRawPixels.DraftCache? cache = null, CancellationToken cancellation = default)
    {
        using var work = FilterExecution.Begin(cancellation);
        cancellation.ThrowIfCancellationRequested();
        (SKBitmap Result, int GrowX, int GrowY) Run(SKBitmap pixels) =>
            settings.Kind == FilterKind.CameraRaw
                ? (CameraRawPixels.Apply(pixels, settings.CameraRaw, settings.CameraRawScale, settings.Seed, preview, cache, cancellation), 0, 0)
                : ImageFilters.Run(pixels, settings);
        if (source.ColorType != SKColorType.Alpha8) return Run(source);
        using var color = MaskToColor(source);
        var (result, growX, growY) = Run(color);
        using (result) return (ColorToMask(result), growX, growY);
    }

    public void PreviewContentAwareFill(SKBitmap? donorExclusion = null) => Preview(source =>
    {
        if (previewSelection == null || source.ColorType == SKColorType.Alpha8) return (Pixels.Clone(source), 0, 0);
        return (Inpaint.Fill(source, previewSelection, donorExclusion), 0, 0);
    }, mix: false);

    public void PreviewComputedFill(SKBitmap bitmap) => Preview(_ => (Pixels.Clone(bitmap), 0, 0), mix: false);

    public void RestorePreviewSource() => Preview(source => (Pixels.Clone(source), 0, 0), mix: false);

    private void Preview(Func<SKBitmap, (SKBitmap Result, int GrowX, int GrowY)> run, bool mix = true)
    {
        if (previewLayer is not { } layer || previewOriginal is not { } original) return;
        var before = AffectedArea(layer);
        using var component = IsEditingComponent && Pixels.IsSingleChannel(EditingRgbChannels) ? Pixels.ExtractChannel(original, EditingRgbChannels) : null;
        var (result, growX, growY) = run(component ?? original);
        ApplyPreviewResult(layer, original, before, result, growX, growY, mix);
    }

    private void ApplyPreviewResult(Layer layer, SKBitmap original, SKRectI before, SKBitmap result, int growX, int growY, bool mix)
    {
        var canGrow = !IsEditingMask && !IsEditingComponent && previewSelection == null && previewOriginalMask == null
            && !EffectiveLocks(layer).HasFlag(LayerLocks.Transparency)
            && previewTransform!.IsPureTranslation(original.Width, original.Height);
        (result, growX, growY) = PreparePreviewPixels(original, result, growX, growY, canGrow, mix ? previewSelection : null);
        var previous = Target(layer);
        if (!ReferenceEquals(SetTarget(layer, result), result)) result.Dispose();
        if (!ReferenceEquals(previous, original)) { Pixels.Invalidate(previous); previous.Dispose(); }
        layer.Transform = FilterResultTransform(previewTransform!, result, growX, growY);
        Invalidate(Geometry.Union(before, AffectedArea(layer)));
    }

    private static LayerTransform FilterResultTransform(LayerTransform basis, SKBitmap result, int growX, int growY) =>
        growX == 0 && growY == 0 ? basis : LayerTransform.Identity(result.Width, result.Height) with { X = basis.X - growX, Y = basis.Y - growY };

    private static (SKBitmap Pixels, int GrowX, int GrowY) PreparePreviewPixels(SKBitmap original, SKBitmap result,
        int growX, int growY, bool canGrow, SKBitmap? selection, CancellationToken cancellation = default)
    {
        try
        {
            if ((growX > 0 || growY > 0) && !canGrow)
            {
                var cropped = AlignDraft(original, result, -growX, -growY);
                result.Dispose();
                result = cropped;
                growX = growY = 0;
            }
            if (growX == 0 && growY == 0) MixBySelection(original, result, selection, cancellation);
            return (result, growX, growY);
        }
        catch { result.Dispose(); throw; }
    }

    public void CommitPreview(bool smart = false)
    {
        if (previewLayer == null) return;
        if (smart) pendingName = "Add Smart Filter";
        EndPreview();
        Commit();
        LayersChanged?.Invoke();
    }

    public void CancelPreview()
    {
        if (previewLayer == null) return;
        EndPreview();
        Cancel();
    }

    private void EndPreview()
    {
        filterDraftFrame = null;
        if (previewSelection != null && previewSelection != document.Selection) previewSelection.Dispose();
        previewLayer = null;
        previewOriginal = previewOriginalMask = previewSelection = null;
        previewTransform = null;
    }

    /// <summary>Applies an adjustment in one step (Invert, Auto Levels).</summary>
    public void Adjust(Adjustment adjustment)
    {
        if (!BeginPreview(adjustment.DisplayName)) return;
        PreviewAdjustment(adjustment);
        CommitPreview();
    }

    public void ApplyFilter(FilterSettings settings)
    {
        if (!BeginFilter(settings.Kind)) return;
        PreviewFilter(settings);
        CommitPreview();
    }

    public void ContentAwareFill()
    {
        if (document.Selection == null || IsEditingMask) return;
        if (Selections.SelectionMask.Bounds(document.Selection) is var hole && (long)hole.Width * hole.Height > Inpaint.MaxArea)
            throw new InvalidOperationException($"The selection is too large for Content-Aware Fill. Select a smaller area (up to about {DocumentLimits.MaxRetouchPixels / 1_000_000} megapixels).");
        // Growing the layer to the canvas lets a selection past the image's edge extend the image.
        if (!BeginPreview("Content-Aware Fill", coverCanvas: true)) return;
        PreviewContentAwareFill();
        CommitPreview();
    }

    private static unsafe SKBitmap MaskToColor(SKBitmap mask)
    {
        var color = Pixels.NewColor(mask.Width, mask.Height);
        byte* s = (byte*)mask.GetPixels(), d = (byte*)color.GetPixels();
        for (var y = 0; y < mask.Height; y++)
        for (var x = 0; x < mask.Width; x++)
        {
            var v = s[(long)y * mask.RowBytes + x];
            var p = d + (long)y * color.RowBytes + x * 4;
            p[0] = p[1] = p[2] = v; p[3] = 255;
        }
        return color;
    }

    private static unsafe SKBitmap ColorToMask(SKBitmap color)
    {
        var mask = Pixels.NewMask(color.Width, color.Height);
        byte* s = (byte*)color.GetPixels(), d = (byte*)mask.GetPixels();
        for (var y = 0; y < color.Height; y++)
        for (var x = 0; x < color.Width; x++)
        {
            // Filters that spread past the edges leave partly transparent pixels there; the mask keeps their straight
            // value, otherwise a blurred mask would fade out along its whole border.
            var p = s + (long)y * color.RowBytes + x * 4;
            d[(long)y * mask.RowBytes + x] = p[3] == 0 ? (byte)0 : (byte)Math.Min(255, (p[0] * 255 + p[3] / 2) / p[3]);
        }
        return mask;
    }

    // ---- Gradient and shapes ------------------------------------------------------------------------------------

    /// <summary>
    /// Opens the edit a gradient drag will draw into and returns the pixels (or mask) it starts from, for
    /// <see cref="DrawGradient"/>. The layer is grown to the canvas first, so the gradient can cover all of it; a mask
    /// grows too, as the brush can paint a mask anywhere on the canvas.
    /// </summary>
    public SKBitmap BeginGradient(Layer layer)
    {
        Begin("Gradient");
        GrowToCanvas(layer);
        return Target(layer);
    }

    /// <summary>Draws a gradient between two document points onto the pending edit's original pixels (call <see cref="BeginGradient"/> first).</summary>
    public void DrawGradient(Layer layer, SKBitmap original, SKPoint from, SKPoint to)
    {
        if (!IsInteracting || (IsEditingAlphaChannel ? layer != alphaChannelProxy : document.Find(layer.Id) != layer)) return; // The edit this drag belonged to is over.
        var matrix = TargetMatrix(layer);
        if (!matrix.TryInvert(out var inverse)) return;
        var start = ChannelPaintColor(Foreground);
        var end = GradientToTransparent ? start.WithAlpha(0) : ChannelPaintColor(Background);
        if (IsEditingMask)
        {
            byte Gray(SKColor c) => (byte)((c.Red * 54 + c.Green * 183 + c.Blue * 19) >> 8);
            // Alpha8 targets keep only alpha, so the gray value travels in the alpha channel.
            start = new SKColor(0, 0, 0, Gray(Foreground));
            end = new SKColor(0, 0, 0, Gray(Background));
        }
        var painted = Pixels.Clone(original);
        var colors = GradientRamp?.ShaderColors() ?? [start, end];
        if (IsEditingComponent && GradientRamp != null) colors = colors.Select(ChannelPaintColor).ToArray();
        if (IsEditingMask && GradientRamp != null) colors = colors.Select(c => new SKColor(0, 0, 0, (byte)((c.Red * 54 + c.Green * 183 + c.Blue * 19) / 256 * c.Alpha / 255))).ToArray();
        using (var canvas = new SKCanvas(painted))
        {
            canvas.SetMatrix(in inverse);
            using var shader = Pixels.WorkingGradient(painted, from, to, colors, GradientRadial);
            using var paint = new SKPaint { Shader = shader, IsDither = true };
            if (IsEditingMask) paint.BlendMode = SKBlendMode.Src;
            paint.Color = paint.Color.WithAlpha((byte)Math.Round(Math.Clamp(GradientOpacity, 0, 1) * 255));
            canvas.DrawPaint(paint);
        }
        var selection = SelectionInTargetSpace(layer);
        var previous = Target(layer);
        SetTarget(layer, MixBySelection(original, painted, selection));
        if (selection != document.Selection) selection?.Dispose();
        if (!ReferenceEquals(previous, original)) { Pixels.Invalidate(previous); previous.Dispose(); }
        Invalidate(AffectedArea(layer));
    }

    public static SKBitmap RenderShape(ShapeStyle style, int width, int height, ColorDepth depth = ColorDepth.Eight, Composa.ColorManagement.RgbProfile? profile = null)
    {
        style = style.Clamped();
        var pixels = Pixels.NewWorkingColor(width, height, depth, profile ?? Composa.ColorManagement.RgbProfile.Srgb);
        using var canvas = new SKCanvas(pixels);
        using var paint = new SKPaint { IsAntialias = true };
        // Draw aligned strokes from exactly the same curve the node editor presents.
        if (style.StrokeOptions != null && style.Kind is not (ShapeKind.Line or ShapeKind.Path))
            style = style with { Kind = ShapeKind.Path, Path = ShapeOutline(style, pixels), Corners = null };
        using var gradientPath = style.FillGradient?.Angular == true || style.StrokeGradient?.Angular == true
            ? style.Path?.Build(width, height) : null;
        var gradientBounds = gradientPath?.TightBounds;
        using var fillShader = style.FillGradient?.Shader(pixels, gradientBounds);
        using var strokeShader = style.StrokeEnabled && style.Stroke != null ? style.StrokeGradient?.Shader(pixels, gradientBounds) : null;
        var strokeWidth = style.Kind == ShapeKind.Line ? (float)style.LineWidth
            : style.StrokeEnabled && style.Stroke != null ? (float)Math.Min(style.StrokeWidth, Math.Min(width, height)) : 0;
        using var dash = style.StrokeEnabled && strokeWidth > 0 ? style.Dash?.CreateEffect(strokeWidth) : null;
        paint.SetColor((SKColorF)new SKColor(style.Fill), pixels.ColorSpace);
        paint.Shader = fillShader;
        if (style.Kind == ShapeKind.Line)
        {
            var thickness = (float)style.LineWidth;
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = thickness;
            paint.StrokeCap = SKStrokeCap.Round;
            paint.PathEffect = dash;
            var inset = new SKPoint(Math.Min(thickness, width) / 2, Math.Min(thickness, height) / 2);
            var from = style.StartX is { } sx && style.StartY is { } sy ? new SKPoint((float)(sx * width), (float)(sy * height)) : inset;
            var to = style.EndX is { } ex && style.EndY is { } ey ? new SKPoint((float)(ex * width), (float)(ey * height)) : new SKPoint(width - inset.X, height - inset.Y);
            if (style.StrokeEnabled && style.StrokeOptions != null)
            {
                using var centerline = VectorStrokeGeometry.Line(style, width, height);
                using var ink = VectorStrokeGeometry.Build(centerline, style, thickness);
                paint.Style = SKPaintStyle.Fill; paint.PathEffect = null;
                canvas.DrawPath(ink, paint);
            }
            else if (style.StrokeEnabled) canvas.DrawLine(from, to, paint);
        }
        else
        {
            var inset = strokeWidth / 2;
            var rect = new SKRect(inset, inset, width - inset, height - inset);
            void Draw()
            {
                if ((style.IsRadial() || style.Corners != null ? style.ParametricOutline(width, height, inset) : style.Path) is { } geometry)
                {
                    using var path = gradientPath == null ? geometry.Build(width, height) : null;
                    canvas.DrawPath(gradientPath ?? path!, paint);
                }
                else if (style.Kind == ShapeKind.Ellipse) canvas.DrawOval(rect, paint);
                else if (style.Kind == ShapeKind.RoundedRectangle)
                {
                    var radius = (float)Math.Max(0, Math.Min(style.CornerRadius, Math.Min(width, height) / 2.0) - inset);
                    canvas.DrawRoundRect(rect, radius, radius, paint);
                }
                else canvas.DrawRect(rect, paint);
            }
            if (style.FillEnabled && style.Path is { Closed: true, IsFullyClosed: false } mixed)
            {
                using var closedContours = mixed.Build(width, height, closedOnly: true);
                canvas.DrawPath(closedContours, paint);
            }
            else if (style.FillEnabled) Draw();
            if (style.StrokeEnabled && style.Stroke is { } stroke && strokeWidth > 0)
            {
                paint.Shader = strokeShader;
                paint.SetColor((SKColorF)new SKColor(stroke), pixels.ColorSpace);
                paint.Style = SKPaintStyle.Stroke;
                paint.StrokeWidth = strokeWidth;
                paint.PathEffect = dash;
                if (style.RoundCaps) paint.StrokeCap = SKStrokeCap.Round;
                if (style.StrokeOptions != null && style.Path is { } path)
                {
                    using var centerline = path.Build(width, height);
                    using var ink = VectorStrokeGeometry.Build(centerline, style, (float)style.StrokeWidth);
                    paint.Style = SKPaintStyle.Fill; paint.PathEffect = null;
                    canvas.DrawPath(ink, paint);
                }
                else Draw();
            }
        }
        return pixels;
    }

    private SKBitmap RenderWorkingShape(ShapeStyle style, int width, int height) => RenderShape(style, width, height, document.WorkingDepth, document.Profile);

    /// <summary>Adds a live shape layer covering a document rectangle (a line runs corner to corner).</summary>
    public Layer? AddShape(SKRect rect) =>
        ShapeKind == ShapeKind.Line ? AddLine(new SKPoint(rect.Left, rect.Top), new SKPoint(rect.Right, rect.Bottom))
                                    : AddShape(CurrentShapeStyle, rect);

    /// <summary>Adds a live shape with the specified appearance and bounds.</summary>
    public Layer? AddShape(ShapeStyle style, SKRect rect, double opacity = 1)
    {
        if (style.Kind == ShapeKind.Line) throw new ArgumentException("A line is added with AddLine.", nameof(style));
        rect = SKRect.Create((float)Math.Round(rect.Left), (float)Math.Round(rect.Top), (float)Math.Round(rect.Width), (float)Math.Round(rect.Height));
        if (rect.Width < 1 || rect.Height < 1) return null;
        return AddShapeLayer(style, rect, style.IsRectangle() ? "Rectangle" : ShapeStyle.DisplayName(style.Kind), opacity);
    }

    /// <summary>Adds a live line between two document points, <see cref="ShapeLineWidth"/> thick with round ends, in the foreground color.</summary>
    public Layer? AddLine(SKPoint from, SKPoint to) =>
        AddLine(from, to, CurrentShapeStyle with { Kind = ShapeKind.Line, StrokeEnabled = lineEnabled });

    /// <summary>Adds a live line between two document points with its own color and thickness, whatever the tool is set to.</summary>
    public Layer? AddLine(SKPoint from, SKPoint to, SKColor color, double width) =>
        AddLine(from, to, new ShapeStyle(ShapeKind.Line, (uint)color, 0) { LineWidth=width });
    public Layer? AddLine(SKPoint from, SKPoint to, ShapeStyle appearance, double opacity = 1)
    {
        var width = appearance.LineWidth;
        var thickness = Math.Clamp(width, 1, 5000);
        if (!float.IsFinite(from.X) || !float.IsFinite(from.Y) || !float.IsFinite(to.X) || !float.IsFinite(to.Y)) return null;
        // The layer is the box around the two ends with room for the stroke's thickness (and its round ends).
        var half = (float)(thickness * (appearance.StrokeOptions is { } options &&
            (options.Start != StrokeMarker.None || options.End != StrokeMarker.None) ? 4 : 0.5));
        var box = new SKRect(Math.Min(from.X, to.X) - half, Math.Min(from.Y, to.Y) - half, Math.Max(from.X, to.X) + half, Math.Max(from.Y, to.Y) + half);
        box = SKRect.Create(MathF.Floor(box.Left), MathF.Floor(box.Top), MathF.Ceiling(box.Width), MathF.Ceiling(box.Height));
        if (box.Width < 1 || box.Height < 1 || (from.X == to.X && from.Y == to.Y)) return null;
        var style = appearance with
        {
            LineWidth = thickness,
            StartX = (from.X - box.Left) / box.Width, StartY = (from.Y - box.Top) / box.Height,
            EndX = (to.X - box.Left) / box.Width, EndY = (to.Y - box.Top) / box.Height
        };
        return AddShapeLayer(style, box, "Line", opacity);
    }

    private Layer? AddShapeLayer(ShapeStyle style, SKRect rect, string stem, double opacity = 1)
    {
        style = style.Clamped();
        if (!DocumentLimits.FitsSurface((long)rect.Width, (long)rect.Height, document.WorkingDepth == ColorDepth.Sixteen ? 16 : 4)) { Problem?.Invoke($"That shape is too large. A shape can cover up to {DocumentLimits.MaxSurfaceMegapixels} megapixels."); return null; }
        var layer = Layer.Raster(document.UniqueName(stem), RenderWorkingShape(style, (int)rect.Width, (int)rect.Height), rect.Left, rect.Top);
        layer.Shape = style;
        layer.Opacity = Math.Clamp(opacity, 0, 1);
        Apply(stem, () => InsertAndReflow(layer));
        Invalidate(AffectedArea(layer));
        LayersChanged?.Invoke();
        return layer;
    }

    /// <summary>Changes a live shape's fill without rasterizing it.</summary>
    public void SetShapeColor(Layer layer, SKColor color)
    {
        if (layer.Shape is not { } style) throw new InvalidOperationException("Choose a live shape layer to change its fill color.");
        ChangeShapeStyle(layer, style with { Fill = (uint)color });
    }

    private (Guid LayerId, int Revision)? shapeStyleEdit;

    /// <summary>Rebuilds a live shape from editable properties; color pickers preview inside one open edit and bar fields can fold consecutive changes.</summary>
    public void ChangeSelectedShapes(Func<ShapeStyle, ShapeStyle> change, bool preview = false)
    {
        var selection = SelectedRoots();
        if (selection.Count == 0 || selection.Any(l => l.Shape == null || PixelsLocked(l))) return;
        var changes = selection.Select(l => (Layer: l, Style: change(l.Shape!).Clamped()))
            .Where(item => item.Style != item.Layer.Shape).ToArray();
        if (changes.Length == 0) return;
        var planned = changes.Select(item => (item.Layer, Plan: PlanShapeStyle(item.Layer, item.Style))).ToArray();
        if (planned.Any(item => item.Plan == null)) { ReportShapeSize(); return; }
        void Update()
        {
            foreach (var item in planned) ApplyShapeStyle(item.Layer, item.Plan!.Value, preview: true, merge: false);
        }
        if (preview) Update();
        else Apply("Shape Properties", Update);
    }

    public void ChangeShapeStyle(Layer layer, ShapeStyle style, bool preview = false, bool merge = false)
    {
        if (layer.Shape == null || layer.Pixels is not { } pixels || PixelsLocked(layer)) return;
        style = style.Clamped();
        if (layer.Shape == style) return;
        if (PlanShapeStyle(layer, style) is not { } plan) { ReportShapeSize(); return; }
        ApplyShapeStyle(layer, plan, preview, merge);
    }

    private void ReportShapeSize() =>
        Problem?.Invoke($"That shape is too large. A shape can cover up to {DocumentLimits.MaxSurfaceMegapixels} megapixels.");

    private (ShapeStyle Style, int Width, int Height, int Pad)? PlanShapeStyle(Layer layer, ShapeStyle style)
    {
        var pixels = layer.Pixels!;
        var width = pixels.Width; var height = pixels.Height;
        var pad = 0;
        if (style.Kind == ShapeKind.Line)
        {
            var oldThickness = layer.Shape!.LineWidth;
            var from = new SKPoint((float)(style.StartX * width ?? Math.Min(oldThickness, width) / 2), (float)(style.StartY * height ?? Math.Min(oldThickness, height) / 2));
            var to = new SKPoint((float)(style.EndX * width ?? width - Math.Min(oldThickness, width) / 2), (float)(style.EndY * height ?? height - Math.Min(oldThickness, height) / 2));
            var gap = Math.Min(Math.Min(from.X, to.X), Math.Min(width - Math.Max(from.X, to.X), Math.Min(Math.Min(from.Y, to.Y), height - Math.Max(from.Y, to.Y))));
            pad = Math.Max(0, (int)Math.Ceiling(style.LineWidth / 2 - gap));
            if (pad > 0 || style.StrokeOptions != null)
                style = style with { StartX = from.X / width, StartY = from.Y / height, EndX = to.X / width, EndY = to.Y / height };
        }
        if (style.StrokeOptions != null)
        {
            bool primitive = style.Kind is not (ShapeKind.Line or ShapeKind.Path);
            if (primitive) style = style with { ContourMargin = layer.Shape!.OutlineInset(width, height) };
            var outline = primitive ? style with { Kind = ShapeKind.Path, Path = ShapeOutline(style, pixels) } : style;
            var ink = VectorStrokeGeometry.InkBounds(outline, width, height);
            pad = Math.Max(pad, (int)Math.Ceiling(Math.Max(Math.Max(-ink.Left, ink.Right - width), Math.Max(-ink.Top, ink.Bottom - height))));
            if (primitive && pad > 0) style = style with { ContourMargin = style.ContourMargin + pad };
        }
        if (pad > 0)
        {
            width += pad * 2; height += pad * 2;
            if (!DocumentLimits.FitsSurface(width, height, document.WorkingDepth == ColorDepth.Sixteen ? 16 : 4))
                return null;
            if (style.Kind == ShapeKind.Line)
                style = style with { StartX = (style.StartX * pixels.Width + pad) / width, StartY = (style.StartY * pixels.Height + pad) / height,
                    EndX = (style.EndX * pixels.Width + pad) / width, EndY = (style.EndY * pixels.Height + pad) / height };
            if (style.Path is { } path) style = style with { Path = RemapVectorGrid(path, pixels.Width, pixels.Height, -pad, -pad, width, height) };
        }
        return (style, width, height, pad);
    }

    private void ApplyShapeStyle(Layer layer, (ShapeStyle Style, int Width, int Height, int Pad) plan, bool preview, bool merge)
    {
        var (style, width, height, pad) = plan;
        var pixels = layer.Pixels!;
        var before = AffectedArea(layer);
        void Change()
        {
            var maskPlacement = layer.MaskTransform != null ? layer.MaskMatrix : (SKMatrix?)null;
            if (pad > 0)
            {
                var t = layer.Transform;
                var sx = t.Width / pixels.Width; var sy = t.Height / pixels.Height;
                var grown = t with { X = t.X - pad * sx, Y = t.Y - pad * sy, Width = width * sx, Height = height * sy };
                if (t.Distort != null)
                {
                    var matrix = (t with { Rotation = 0, FlipHorizontal = false, FlipVertical = false }).Matrix(pixels.Width, pixels.Height);
                    var corners = new[] { matrix.MapPoint(-pad, -pad), matrix.MapPoint(pixels.Width + pad, -pad), matrix.MapPoint(pixels.Width + pad, pixels.Height + pad), matrix.MapPoint(-pad, pixels.Height + pad) };
                    grown = grown with { Distort = [(float)(corners[0].X - grown.X), (float)(corners[0].Y - grown.Y), (float)(corners[1].X - grown.X - grown.Width), (float)(corners[1].Y - grown.Y), (float)(corners[2].X - grown.X - grown.Width), (float)(corners[2].Y - grown.Y - grown.Height), (float)(corners[3].X - grown.X), (float)(corners[3].Y - grown.Y - grown.Height)] };
                }
                layer.Transform = grown;
                if (maskPlacement == null && layer.Mask is { } mask)
                {
                    var expanded = Pixels.NewMask(width, height);
                    using var canvas = new SKCanvas(expanded);
                    canvas.DrawBitmap(mask, pad, pad);
                    layer.Mask = expanded;
                }
                if (layer.VectorMask is { } vectorMask)
                    layer.VectorMask = RemapVectorGrid(vectorMask, pixels.Width, pixels.Height, -pad, -pad, width, height);
            }
            layer.Pixels = RenderWorkingShape(style, width, height); layer.Shape = style;
            if (layer.MaskLinked && maskPlacement is { } placement) layer.PlaceMask(placement);
            if (pad > 0) ReflowLayoutAncestors(layer);
        }
        if (preview)
        {
            if (!IsInteracting) throw new InvalidOperationException("A shape preview needs an open edit.");
            Change();
        }
        else
        {
            Apply("Shape Properties", Change);
            if (merge && shapeStyleEdit is { } last && last.LayerId == layer.Id && last.Revision == Revision - 1) FoldLastStep("Shape Properties");
            shapeStyleEdit = merge ? (layer.Id, Revision) : null;
        }
        Invalidate(Geometry.Union(before, AffectedArea(layer)));
        LayersChanged?.Invoke();
    }

    public void RasterizeShape(Layer layer)
    {
        if (PixelsLocked(layer) || !layer.IsLive) return;
        Apply("Rasterize Layer", () =>
        {
            var appearance = layer.WarpAppearance();
            var maskPlacement = appearance.MaskMatrix;
            layer.Pixels = appearance.RenderFilterPixels(); layer.Transform = appearance.Transform;
            layer.Mask = appearance.Mask; layer.MaskTransform = appearance.MaskTransform; layer.VectorMask = appearance.VectorMask; layer.Warp = null; layer.MaskFollowsWarp = layer.VectorMaskFollowsWarp = true;
            if (layer.Mask != null && !ReferenceEquals(appearance, layer)) layer.PlaceMask(maskPlacement);
            layer.SmartFilterMask = null;
            layer.Shape = null; layer.Text = null; layer.SmartObject = null; layer.FilterSource = null; layer.SmartFilters = []; layer.FilterPaddingX = layer.FilterPaddingY = 0;
            PreparePixelTarget(layer);
        });
        LayersChanged?.Invoke();
    }

    // ---- Clipboard ----------------------------------------------------------------------------------------------

    private ClipboardImage? Grab(SKBitmap source, SKRectI sourceArea, bool recoverForeground = false)
    {
        // `source` covers `sourceArea` of the document; the result is trimmed to the selection.
        var area = document.Selection != null ? Geometry.Intersect(SelectionMask.Bounds(document.Selection), sourceArea) : sourceArea;
        if (area.IsEmpty) return null;
        if (recoverForeground && HasForegroundSelection)
        {
            var context = area;
            context.Inflate(24, 24);
            context = SKRectI.Intersect(SKRectI.Intersect(context, sourceArea), document.Bounds);
            var local = context;
            local.Offset(-sourceArea.Left, -sourceArea.Top);
            using var rgb = Pixels.Subset(source, local);
            using var mask = Pixels.Subset(document.Selection!, context);
            using var cleaned = MaskRefinement.DecontaminateColors(rgb, mask, 1);
            return Grab(cleaned, context);
        }
        var pixels = Pixels.NewLike(source, area.Width, area.Height);
        using var canvas = new SKCanvas(pixels);
        canvas.DrawBitmap(source, sourceArea.Left - area.Left, sourceArea.Top - area.Top);
        if (document.Selection != null)
        {
            using var paint = new SKPaint { BlendMode = SKBlendMode.DstIn };
            canvas.DrawBitmap(document.Selection, -area.Left, -area.Top, paint);
        }
        return new ClipboardImage(pixels, new SKPointI(area.Left, area.Top));
    }

    private ClipboardImage? GrabLayer(Layer layer)
    {
        var copy = layer.Clone();
        copy.Visible = true; copy.Opacity = 1; copy.Blend = BlendMode.Normal; copy.Clipped = false;
        copy.BlendIf = new();
        var area = document.Selection != null ? document.Bounds : Geometry.Union(document.Bounds, Geometry.RoundOut(layer.Bounds));
        using var rendered = DocumentRenderer.RenderLayers(document, [copy], area);
        return Grab(rendered, area, recoverForeground: !IsEditingMask);
    }

    /// <summary>Copy takes pixels from a pixel layer (or a mask); with nothing selected it also takes the layers themselves, folders and adjustments included.</summary>
    public bool CanCopy => IsEditingAlphaChannel || ActiveLayer is { } layer && (layer.Pixels != null || CanCopyLayers);

    /// <summary>Copy with no selection copies the selected layers whole, for Paste here or in another project.</summary>
    public bool CanCopyLayers => ActiveLayer != null && document.Selection == null && !IsEditingMask && !IsEditingComponent;

    public bool Copy()
    {
        if (EditingAlphaChannel is { } alpha)
        {
            using var grayscale = MaskToColor(document.AlphaChannels[alpha]); Clipboard = Grab(grayscale, document.Bounds); return Clipboard != null;
        }
        if (IsEditingComponent && ActiveLayer is { } componentLayer)
        {
            using var sampled = ComponentLayerSample(componentLayer);
            using var grayscale = Pixels.IsSingleChannel(EditingRgbChannels) ? Pixels.ExtractChannel(sampled, EditingRgbChannels) : Pixels.Clone(sampled);
            if (!Pixels.IsSingleChannel(EditingRgbChannels)) HideChannelComponents(grayscale, EditingRgbChannels);
            Clipboard = Grab(grayscale, document.Bounds); return Clipboard != null;
        }
        var copied = CanCopyLayers
            ? new ClipboardLayers(SelectedRoots().Select(l => l.Clone()).ToList(), this, document.Width, document.Height)
            : null;
        if (ActiveLayer is not { Pixels: not null } layer || GrabLayer(layer) is not { } image)
        {
            // A folder or an adjustment layer has no pixels of its own; other apps get its rendering when it has one.
            if (copied == null) { CopiedLayers = null; return false; }
            Clipboard = ActiveLayer is { IsGroup: true } group && GrabLayer(group) is { } rendered ? rendered : null;
            CopiedLayers = copied;
            return true;
        }
        Clipboard = image;
        CopiedLayers = copied;
        return true;
    }

    /// <summary>Copies the merged picture: the selected part of it, or all of it with nothing selected or when <paramref name="whole"/> asks for all of it regardless.</summary>
    public bool CopyMerged(bool whole = false)
    {
        var rendered = CompositePixels();
        ClipboardImage? image;
        if (whole) image = new ClipboardImage(rendered, new SKPointI(0, 0));
        else using (rendered) image = Grab(rendered, document.Bounds, recoverForeground: true);
        if (image == null) return false;
        Clipboard = image;
        return true;
    }

    public void Cut()
    {
        if (!Copy()) return;
        if (document.Selection != null) ClearSelection(); else if (IsEditingAlphaChannel || IsEditingComponent) Fill(SKColors.Black, "Clear Channel"); else DeleteSelectedLayers();
    }

    /// <summary>
    /// Pastes as a new layer: where it was copied from when that still fits the canvas, otherwise centered. Layers
    /// copied whole come back complete instead; an image handed in from another app always pastes as pixels.
    /// </summary>
    public Layer? Paste(ClipboardImage? image = null, string name = "Pasted Layer") => Paste(image, name, inPlace: false);

    /// <summary>
    /// Paste in Place: keeps the source position as long as some pasted content lands on the canvas.
    /// Content entirely outside the canvas, or an image from another app without a position, is centered.
    /// </summary>
    public Layer? PasteInPlace(ClipboardImage? image = null) => Paste(image, "Pasted Layer", inPlace: true);

    private Layer? Paste(ClipboardImage? image, string name, bool inPlace)
    {
        if (IsEditingAlphaChannel || IsEditingComponent) return PasteChannelPixels(image ?? Clipboard, inPlace);
        if (image == null && CopiedLayers is { } layers) return PasteLayers(layers, inPlace);
        image ??= Clipboard;
        if (image == null) return null;
        var pixels = PastePixels(image.Pixels);
        var placed = new SKRectI(image.Origin.X, image.Origin.Y, image.Origin.X + pixels.Width, image.Origin.Y + pixels.Height);
        var fits = inPlace ? document.Bounds.IntersectsWith(placed) : document.Bounds.Contains(placed);
        var layer = Layer.Raster(document.UniqueName(name), pixels,
            fits ? placed.Left : Math.Round((document.Width - pixels.Width) / 2.0),
            fits ? placed.Top : Math.Round((document.Height - pixels.Height) / 2.0));
        var content = layer.ControlBounds;
        var canvas = (SKRect)document.Bounds;
        if (!content.IsEmpty && !content.IntersectsWith(canvas))
            layer.TranslateContent(MathF.Round(canvas.MidX - content.MidX), MathF.Round(canvas.MidY - content.MidY));
        Apply("Paste", () => InsertAndReflow(layer));
        EditingMask = false;
        Invalidate(AffectedArea(layer));
        LayersChanged?.Invoke();
        return layer;
    }

    /// <summary>
    /// Layers copied whole, pasted above the active layer as one undo step. Layers are placed together,
    /// preserving their relative positions. The topmost pasted layer becomes active with every copy selected.
    /// </summary>
    private Layer? PasteLayers(ClipboardLayers copied, bool inPlace)
    {
        if (copied.Layers.Count == 0) return null;
        var pasted = copied.Layers.Select(l => l.Clone(newIds: true)).ToList();
        if (copied.Source != this)
            foreach (var layer in Document.Flatten(pasted))
            {
                // Bindings are document-local. The clipboard already carries the effective appearance.
                layer.SharedTextStyle = null;
                layer.SharedStrokeStyle = layer.SharedFillStyle = layer.SharedAppearanceStyle = null;
            }
        if (!copied.Profile.Equals(document.Profile))
        {
            // The source session can change its profile after Copy. Interpret live colors using the
            // immutable clipboard snapshot, not that session's current document.
            var content = new Document(copied.CanvasWidth, copied.CanvasHeight) { Depth = copied.Depth, Profile = copied.Profile };
            content.Layers.AddRange(pasted);
            var conversion = new EditorSession(content); conversion.ConvertColorProfile(document.Profile, flatten: false);
            pasted = conversion.Document.Layers;
        }
        var nodes = Document.Flatten(pasted).ToArray();
        var pictured = nodes.Select(layer => layer.ControlBounds).Where(bounds => !bounds.IsEmpty).ToArray();
        var canvas = (SKRect)document.Bounds;
        if (copied.Source != this && !inPlace || pictured.Length > 0 && !pictured.Any(bounds => bounds.IntersectsWith(canvas)))
        {
            var covered = pictured.Length > 0 ? pictured.Aggregate(SKRect.Union) : new SKRect(0, 0, copied.CanvasWidth, copied.CanvasHeight);
            var dx = MathF.Round(canvas.MidX - covered.MidX);
            var dy = MathF.Round(canvas.MidY - covered.MidY);
            // Widely spaced layers can leave the canvas in an empty gap after centering.
            var sourceWindow = canvas;
            sourceWindow.Offset(-dx, -dy);
            if (pictured.Length > 0 && !pictured.Any(bounds => bounds.IntersectsWith(sourceWindow)))
            {
                var nearest = pictured.MinBy(bounds => new SKPoint(bounds.MidX - covered.MidX, bounds.MidY - covered.MidY).LengthSquared);
                dx = MathF.Round(canvas.MidX - nearest.MidX);
                dy = MathF.Round(canvas.MidY - nearest.MidY);
            }
            foreach (var layer in nodes) layer.TranslateContent(dx, dy);
        }
        Apply(pasted.Count > 1 ? "Paste Layers" : "Paste Layer", () =>
        {
            if (ActiveLayer is { } active)
            {
                Layer? copiedRoot = null;
                var copiedIds = copied.Layers.Select(root => root.Id).ToHashSet();
                if (copied.Source == this)
                    for (Layer? ancestor = active; ancestor != null; ancestor = document.ParentOf(ancestor.Id))
                        if (copiedIds.Contains(ancestor.Id)) copiedRoot = ancestor;
                // If the active layer is part of the copy, paste beside the copied roots at that stack level.
                var intoGroup = copiedRoot == null && active.IsGroup && !active.Collapsed;
                var siblings = intoGroup ? active.Children : document.SiblingsOf((copiedRoot ?? active).Id)!;
                var index = intoGroup ? siblings.Count : copiedRoot == null ? siblings.IndexOf(active) + 1
                    : siblings.FindLastIndex(layer => copiedIds.Contains(layer.Id)) + 1;
                siblings.InsertRange(index, pasted);
            }
            else document.Layers.AddRange(pasted);
            document.SetActive(pasted[^1].Id);
            foreach (var layer in pasted) document.SelectedLayerIds.Add(layer.Id);
            document.SelectionOrder.Clear(); document.SelectionOrder.AddRange(pasted.Select(l => l.Id));
            document.SelectionAnchorId = pasted[0].Id;
        });
        EditingMask = false;
        InvalidateAll();
        LayersChanged?.Invoke();
        return pasted[^1];
    }

    /// <summary>
    /// Paste Into: the clipboard's pixels on a new layer centered on the selection and masked by it, as Photoshop's
    /// Paste Into, so the picture shows only inside the selection. Layers copied whole paste as the pixels they showed.
    /// The mask moves with the layer, since Composa's masks are not unlinked.
    /// </summary>
    public Layer? PasteInto(ClipboardImage? image = null)
    {
        if (IsEditingAlphaChannel || IsEditingComponent) return PasteChannelPixels(image ?? Clipboard, inPlace: false);
        image ??= Clipboard;
        if (document.Selection is not { } selection || image == null) return null;
        var bounds = SelectionMask.Bounds(selection);
        var pixels = PastePixels(image.Pixels);
        var layer = Layer.Raster(document.UniqueName("Pasted Layer"), pixels,
            Math.Round((bounds.Left + bounds.Right - pixels.Width) / 2.0), Math.Round((bounds.Top + bounds.Bottom - pixels.Height) / 2.0));
        Apply("Paste Into", () =>
        {
            document.InsertAboveActive(layer);
            layer.Mask = SelectionInLayerSpace(layer);
            layer.MaskEnabled = true;
            document.Selection = null;
        });
        EditingMask = false;
        Invalidate(AffectedArea(layer));
        LayersChanged?.Invoke();
        SelectionChanged?.Invoke();
        return layer;
    }

    private SKBitmap PastePixels(SKBitmap image) => Pixels.ProfileOf(image).Equals(document.Profile) ? Pixels.Clone(image)
        : Pixels.ConvertWorking(image, Pixels.DepthOf(image), document.Profile);

    /// <summary>Ctrl+J: the selected pixels on a new layer, or a duplicate of the layer when nothing is selected.</summary>
    public void LayerViaCopy()
    {
        if (document.Selection == null) { DuplicateSelectedLayers(); return; }
        if (ActiveLayer is not { Pixels: not null } source || GrabLayer(source) is not { } image) return;
        var layer = Layer.Raster(document.UniqueName("Layer"), image.Pixels, image.Origin.X, image.Origin.Y);
        Apply("Layer via Copy", () =>
        {
            document.InsertAboveActive(layer);
            document.Selection = null;
        });
        EditingMask = false;
        Invalidate(AffectedArea(layer));
        LayersChanged?.Invoke();
        SelectionChanged?.Invoke();
    }
}
