using Composa.ColorManagement;
using Composa.Filters;
using Composa.Model;
using Composa.Rendering;
using Composa.Selections;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Editing;

/// <summary>A temporary depth operation. Applying it makes one ordinary layer edit in the parent session.</summary>
public sealed class SceneDepthDraft
{
    private readonly Guid? original;
    private readonly int revision;
    private readonly SceneDepthControls initialControls;
    private readonly SceneDepthEffect? initialEffect;
    private readonly bool initialBackgroundOnly;
    private bool sourceFresh = true;
    private SKBitmap? depthGestureBackdrop;
    private (Adjustment Settings, SKBitmap Pixels)? depthGestureGrade;

    public EditorSession Parent { get; }
    public SceneDepthKind Kind { get; }
    public Guid? Source { get; private set; }
    public bool BackgroundOnly { get; private set; }
    public SceneDepthEffect? Effect { get; private set; }
    public SceneDepthControls Controls { get; private set; }
    public bool IsCurrent => Parent.Revision == revision;
    public bool MatchesSource => sourceFresh && Effect is { } effect && effect.Registration.SourceLayer == Source &&
        effect.MatchesGeometry(Parent.Document);
    public void ConfirmSourceFingerprint(bool matches) => sourceFresh = matches;
    public bool CanApply => IsCurrent && MatchesSource && Effect != null;
    public bool HasOriginal => original.HasValue;
    public bool UsesRelativeDepth => Kind is SceneDepthKind.Fog or SceneDepthKind.FocusBlur;
    public SceneDepthDetail Detail { get; private set; }
    public void SetDetail(SceneDepthDetail detail) => Detail = detail;

    public bool DirectionalLight => Kind == SceneDepthKind.SceneLight && Controls.Light?.Directional == true;

    public SceneDepthDraft(EditorSession parent, SceneDepthKind kind, Layer? originalLayer = null, bool directionalLight = false)
    {
        Parent = parent;
        Kind = kind;
        original = originalLayer?.Id;
        revision = parent.Revision;
        Effect = originalLayer?.SceneDepth;
        Detail = RelativeSceneDepth.DetailOf(Effect?.Map) ?? SceneDepthDetail.Standard;
        Controls = Effect?.Controls ?? new SceneDepthControls
        {
            Light = kind == SceneDepthKind.SceneLight ? new SceneLightControls
            {
                Directional = directionalLight, Intensity = directionalLight ? 1.85f : .85f
            } : null
        };
        if (Effect == null && UsesRelativeDepth)
            Controls = Controls with { FocusRange = .15, Radius = Math.Min(96, .008 * Math.Max(parent.Document.Width, parent.Document.Height)),
                EdgeSmoothing = .50, FogStart = .20, Density = 2, AutoFogColor = true, FogColor = 0xffc9d3dd };
        Source = Effect?.Registration.SourceLayer;
        BackgroundOnly = originalLayer?.Clipped == true && kind == SceneDepthKind.FocusBlur;
        initialControls = Controls;
        initialEffect = Effect;
        initialBackgroundOnly = BackgroundOnly;
    }

    public static bool IsPhoto(Layer layer) => layer is { Kind: LayerKind.Raster, Pixels: not null, Text: null, Shape: null, HasWarp: false };

    public void SetSource(Guid? layer, bool backgroundOnly)
    {
        if (layer.HasValue && (Parent.Document.Find(layer.Value) is not { } source || !IsPhoto(source)))
            throw new InvalidOperationException("Choose a photographic layer as the depth source.");
        Source = layer;
        BackgroundOnly = backgroundOnly && Kind == SceneDepthKind.FocusBlur && layer.HasValue;
    }

    public void Reset()
    {
        Source = initialEffect?.Registration.SourceLayer;
        BackgroundOnly = initialBackgroundOnly;
        Controls = initialControls;
        Detail = RelativeSceneDepth.DetailOf(initialEffect?.Map) ?? SceneDepthDetail.Standard;
        Effect = Effect is { } current && current.Registration.SourceLayer == Source
            ? current with { Controls = Controls, Brush = initialEffect?.Brush, BrushPlacement = initialEffect?.BrushPlacement }
            : initialEffect;
    }

    public void SetControls(SceneDepthControls value)
    {
        Controls = value.Validated();
        if (Effect != null) Effect = Effect with { Controls = Controls };
    }

    public void ClearBrush(int lightIndex = 0)
    {
        if (lightIndex > 0 && DirectionalLight)
            SetControls(Controls.WithLight(lightIndex, Controls.LightAt(lightIndex) with { Mask = null, MaskPlacement = null }));
        else if (Effect != null) Effect = Effect with { Brush = null, BrushPlacement = null };
    }

    public void Restore(SceneDepthEffect originalEffect)
    {
        Effect = originalEffect;
        Controls = originalEffect.Controls;
    }

    public void Paint(SKPoint start, SKPoint end, float radius, bool reveal, int lightIndex = 0, float hardness = 1)
    {
        if (Effect == null || !IsCurrent || !MatchesSource) return;
        if (lightIndex == 0 || !DirectionalLight) Effect = Effect.Paint(start, end, radius, reveal, hardness);
        else
        {
            var painted = Effect.ForLight(lightIndex).Paint(start, end, radius, reveal, hardness);
            SetControls(Controls.WithLight(lightIndex, Controls.LightAt(lightIndex) with
                { Mask = painted.Brush, MaskPlacement = painted.BrushPlacement }));
        }
    }

    /// <summary>Captures the source before this operation. Merged analysis ignores installed depth effects
    /// on the stack; this keeps the same MoGe input when several depth tools share the document.</summary>
    public SceneDepthInput CaptureInput()
    {
        if (!IsCurrent) throw new InvalidOperationException("The document changed. Close this depth edit and reopen it.");
        var doc = Parent.Document;
        var selection = WideBandDepthCoverage.Enabled ? doc.Selection : null;
        if (Source is { } id && doc.Find(id) is { Pixels: { } image } photo)
            return new(image, null, photo.Matrix, image.Width, image.Height, doc.Width, doc.Height, id, revision, selection);
        if (Source.HasValue) throw new InvalidOperationException("The analyzed layer was removed. Choose a new source.");
        var snapshot = doc.Clone();
        snapshot.SceneCamera = null;
        foreach (var layer in snapshot.AllLayers())
            if (layer.SceneDepth != null || layer.SceneModel != null || layer.Id == original) layer.Visible = false;
        return new(null, snapshot, SKMatrix.Identity, doc.Width, doc.Height, doc.Width, doc.Height, null, revision, selection);
    }

    public bool Adopt(SceneDepthInput input, MoGeMap map, SceneDepthCoverage? coverage = null)
    {
        if (!IsCurrent || input.Revision != revision || input.Source != Source) return false;
        if (Kind == SceneDepthKind.Fog && UsesRelativeDepth)
            Controls = Controls with { SampledAirColor = input.SampleAir(map) };
        var next = SceneDepthEffect.Capture(Kind, Controls, map, Source, input.SourceWidth, input.SourceHeight,
            input.CanvasWidth, input.CanvasHeight, revision, input.ToDocument) with { Coverage = coverage };
        // Manual strokes are already in document coordinates. Keep them when refreshing the same canvas.
        if (Effect is { } previous && previous.Registration.CanvasWidth == input.CanvasWidth &&
            previous.Registration.CanvasHeight == input.CanvasHeight)
            next = next with { Brush = previous.Brush, BrushPlacement = previous.BrushPlacement };
        Effect = next;
        sourceFresh = true;
        return true;
    }

    public Document Preview(bool before, bool interactiveLight = false)
    {
        var copy = Parent.Document.Clone();
        copy.SceneCamera = null;
        if (Kind == SceneDepthKind.SceneLight) copy.CameraCpuSurface = true;
        if (!before && CanApply) Install(copy, interactiveLight);
        else if (Kind == SceneDepthKind.SceneLight && before && original is { } id && copy.Find(id) is { } prior)
            prior.Visible = false;
        return copy;
    }

    public static void PreparePreview(Document preview)
    {
        foreach (var layer in preview.AllLayers())
            if (layer.Visible && layer.SceneDepth is { Kind: SceneDepthKind.SceneLight } light)
                SceneLightRenderer.Prepare(light);
    }

    public SKBitmap RenderGesture(Document preview, RgbProfile profile)
    {
        var edge = Kind == SceneDepthKind.SceneLight ? 496f : 432f;
        var scale = Math.Min(1f, edge / Math.Max(preview.Width, preview.Height));
        var width = Math.Max(1, (int)MathF.Round(preview.Width * scale));
        var height = Math.Max(1, (int)MathF.Round(preview.Height * scale));
        var image = Pixels.NewWorkingColor(width, height, ColorDepth.Eight, profile);
        try
        {
            var view = new RenderView(scale, SKPoint.Empty);
            if (DocumentRenderer.HasMultipleSceneLightLayers(preview.Layers) ||
                preview.Layers.LastOrDefault() is not { Opacity: 1, FillOpacity: 1, Blend: BlendMode.Normal, Clipped: false,
                    Mask: null, VectorMask: null, Visible: true, SceneDepth: { } depth } layer || depth.Kind != Kind ||
                !layer.BlendIf.IsIdentity || layer.Adjustment is { SamplingMargin: > 0 } || depth.SamplingMargin > 0)
            {
                DocumentRenderer.Render(preview, image, image.Info.Rect, view);
                return image;
            }
            if (depthGestureBackdrop == null)
            {
                var unlit = preview.Clone();
                unlit.Layers.RemoveAt(unlit.Layers.Count - 1);
                var backdrop = Pixels.NewWorkingColor(width, height, preview.WorkingDepth, preview.Profile);
                try { DocumentRenderer.Render(unlit, backdrop, backdrop.Info.Rect, view); }
                catch { backdrop.Dispose(); throw; }
                depthGestureBackdrop = backdrop;
            }
            var basis = depthGestureBackdrop;
            var step = 1d / scale;
            var range = step > 1.35 && depth.Kind == SceneDepthKind.RangeMask && depth.Coverage is { IsCurrent: true }
                && depth.Sampler().HasCoverage && layer.Adjustment != null;
            using var working = range ? Pixels.NewLike(basis) : Pixels.Clone(basis);
            if (range)
            {
                // The range and brush change during the gesture; the underlying
                // adjustment result is unchanged and can be reused.
                var settings = layer.Adjustment!;
                if (depthGestureGrade is not { } cached || !ReferenceEquals(cached.Settings, settings))
                {
                    var graded = Pixels.Clone(basis);
                    try { settings.Apply(graded, graded.Info.Rect, 0, 0, step, parallel: true); }
                    catch { graded.Dispose(); throw; }
                    depthGestureGrade?.Pixels.Dispose();
                    depthGestureGrade = (settings, graded);
                }
                SceneDepthRenderer.ApplyRangeGesture(depth, basis, depthGestureGrade.Value.Pixels, working, step);
            }
            else
            {
                layer.Adjustment?.Apply(working, working.Info.Rect, 0, 0, step, parallel: true);
                SceneDepthRenderer.Apply(depth, basis, working, 0, 0, step, parallel: true);
            }
            Pixels.Invalidate(working);
            using (var canvas = new SKCanvas(image)) canvas.DrawImage(Pixels.ImageOf(working), 0, 0);
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    public void ReleaseLightGesture()
    {
        depthGestureBackdrop?.Dispose();
        depthGestureBackdrop = null;
        depthGestureGrade?.Pixels.Dispose();
        depthGestureGrade = null;
    }

    internal void Commit()
    {
        if (!CanApply) throw new InvalidOperationException("Analyze the current depth source before applying.");
        var candidate = Parent.Document.Clone();
        Install(candidate);
        if (candidate.RasterPixels() > DocumentLimits.DocumentPixelBudget)
            throw new InvalidOperationException("The depth brush would exceed the project pixel budget.");
        Parent.Apply(Effect!.Label, () => Install(Parent.Document));
        Parent.EditingMask = false;
        Parent.InvalidateAll();
        Parent.NotifyLayersChanged();
    }

    private void Install(Document document, bool interactiveLight = false)
    {
        var old = original is { } id ? document.Find(id) : null;
        if (Kind == SceneDepthKind.RangeMask)
        {
            if (old?.Adjustment == null) throw new InvalidOperationException("Select an editable adjustment layer.");
            old.SceneDepth = Effect;
            document.SetActive(old.Id);
            return;
        }
        var priorSource = old?.SceneDepth?.Registration.SourceLayer;
        var placed = old ?? new Layer { Kind = LayerKind.Adjustment, Name = document.UniqueName(DirectionalLight ? "Scene Light" : Effect!.Label) };
        placed.SceneDepth = interactiveLight && Kind == SceneDepthKind.SceneLight ? Effect! with { InteractiveLight = true } : Effect;
        if (old != null && old.Clipped == BackgroundOnly && (!BackgroundOnly || Source == priorSource))
            return;

        var previous = original is { } actual ? document.SiblingsOf(actual) : null;
        previous?.Remove(placed);
        placed.Clipped = BackgroundOnly;
        if (BackgroundOnly && Source is { } photo && document.SiblingsOf(photo) is { } siblings)
        {
            var index = siblings.FindIndex(layer => layer.Id == photo);
            // Do not move the independent foreground above this adjustment or make it part of this clipping group.
            siblings.Insert(index + 1, placed);
            document.SetActive(placed.Id);
        }
        else
        {
            document.Layers.Add(placed);
            document.SetActive(placed.Id);
        }
    }
}

/// <summary>The immutable source read by the async analyzer without reaching back into the live document.</summary>
public sealed class SceneDepthInput
{
    private readonly SKBitmap? pixels;
    private readonly Document? snapshot;
    private readonly SKBitmap? foregroundSelection;
    public SKMatrix ToDocument { get; }
    public Guid? Source { get; }
    public int SourceWidth { get; }
    public int SourceHeight { get; }
    public int CanvasWidth { get; }
    public int CanvasHeight { get; }
    public int Revision { get; }
    public bool UsesNeuralCoverage => WideBandDepthCoverage.Enabled;

    internal SceneDepthInput(SKBitmap? pixels, Document? snapshot, SKMatrix matrix, int width, int height,
        int canvasWidth, int canvasHeight, Guid? source, int revision, SKBitmap? foregroundSelection = null)
    {
        this.pixels = pixels; this.snapshot = snapshot;
        this.foregroundSelection = foregroundSelection;
        ToDocument = matrix; Source = source; SourceWidth = width; SourceHeight = height;
        CanvasWidth = canvasWidth; CanvasHeight = canvasHeight; Revision = revision;
    }

    public async Task<MoGeMap> Analyze(MoGeDepth analyzer, CancellationToken cancellation)
    {
        var detailed = UsesNeuralCoverage;
        if (pixels != null) return await analyzer.Analyze(pixels, cancellation, detailed).ConfigureAwait(false);
        var resolution = detailed ? Math.Min(1, (double)MoGeDepth.DetailedAnalysisEdge / Math.Max(SourceWidth, SourceHeight)) : (double?)null;
        using var reduced = await Task.Run(() => RenderSource(cancellation, resolution), cancellation).ConfigureAwait(false);
        var map = await analyzer.Analyze(reduced, cancellation, detailed).ConfigureAwait(false);
        if (!detailed) return map;
        var stamp = await Fingerprint(cancellation).ConfigureAwait(false);
        return new MoGeMap(map.Width, map.Height, map.Focal, map.Depth, map.Normal)
        {
            ModelSha256 = map.ModelSha256, SourceSha256 = stamp.Sha256, SourceWitness = stamp.Witness, Validity = map.Validity,
        };
    }

    public Task<MoGeMap> AnalyzeRelative(SceneDepthDetail detail, CancellationToken cancellation, bool? preferGpu = null) => Task.Run(() =>
    {
        if (pixels != null) return RelativeSceneDepth.Analyze(pixels, detail, MoGeDepth.Stamp(pixels), cancellation, preferGpu);
        using var fingerprint = RenderSource(cancellation);
        var scale = Math.Min(1d, (double)MoGeDepth.DetailedAnalysisEdge / Math.Max(SourceWidth, SourceHeight));
        using var original = RenderSource(cancellation, scale);
        return RelativeSceneDepth.Analyze(original, detail, MoGeDepth.Stamp(fingerprint), cancellation, preferGpu);
    }, cancellation);

    internal uint SampleAir(MoGeMap map)
    {
        if (pixels != null) return RelativeDepthRenderer.AirFromPhoto(map, pixels);
        using var photo = RenderSource(CancellationToken.None, Math.Min(1d, 256d / Math.Max(SourceWidth, SourceHeight)));
        return RelativeDepthRenderer.AirFromPhoto(map, photo);
    }

    public Task<MoGeSourceStamp> Fingerprint(CancellationToken cancellation) => Task.Run(() =>
    {
        if (pixels != null) return MoGeDepth.Stamp(pixels);
        using var reduced = RenderSource(cancellation);
        return MoGeDepth.Stamp(reduced);
    }, cancellation);

    public async Task<MoGeMap> AnalyzeLight(SceneLightNormalModel model, string cache, bool preferGpu,
        CancellationToken cancellation, GeometryBackend? backend = null, bool? preferOnnxGpu = null,
        string? externalPython = null)
    {
        var stamp = await Fingerprint(cancellation).ConfigureAwait(false);
        if (pixels != null)
            return await SceneLightAnalysis.Analyze(pixels, stamp, model, cache, preferGpu, cancellation, backend, preferOnnxGpu, externalPython).ConfigureAwait(false);
        var scale = Math.Min(1, (double)SceneLightAnalysis.AnalysisEdge / Math.Max(SourceWidth, SourceHeight));
        using var image = await Task.Run(() => RenderSource(cancellation, scale), cancellation).ConfigureAwait(false);
        return await SceneLightAnalysis.Analyze(image, stamp, model, cache, preferGpu, cancellation, backend, preferOnnxGpu, externalPython).ConfigureAwait(false);
    }

    public Task<SceneDepthCoverage> Refine(MoGeMap map, CancellationToken cancellation, bool neural = true) => Task.Run(() =>
    {
        var (near, far) = SceneDepthEffect.DepthBounds(map);
        if (pixels != null) return Build(pixels, 1);
        var doc = snapshot!;
        var scale = SceneDepthCoverage.WorkingScale(doc.Width, doc.Height);
        using var original = RenderSource(cancellation, scale);
        return Build(original, scale);

        SceneDepthCoverage Build(SKBitmap image, double renderScale) => neural
            ? WideBandDepthCoverage.Build(image, map, near, far, SubjectBounds(renderScale), cancellation)
            : SceneDepthCoverage.Build(image, map, near, far, cancellation);
    }, cancellation);

    private SKRectI? SubjectBounds(double scale)
    {
        if (foregroundSelection == null || !ToDocument.TryInvert(out var toSource)) return null;
        var selection = SelectionMask.Bounds(foregroundSelection);
        if (selection.IsEmpty || selection == new SKRectI(0, 0, CanvasWidth, CanvasHeight)) return null;
        var box = toSource.MapRect(SKRect.Create(selection.Left, selection.Top, selection.Width, selection.Height));
        return new SKRectI((int)Math.Floor(box.Left * scale), (int)Math.Floor(box.Top * scale),
            (int)Math.Ceiling(box.Right * scale), (int)Math.Ceiling(box.Bottom * scale));
    }

    private SKBitmap RenderSource(CancellationToken cancellation, double? resolution = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var doc = snapshot!;
        var scale = resolution ?? Math.Min(1, (double)MoGeDepth.AnalysisEdge / Math.Max(doc.Width, doc.Height));
        var w = Math.Max(1, (int)Math.Round(doc.Width * scale));
        var h = Math.Max(1, (int)Math.Round(doc.Height * scale));
        var small = Pixels.NewWorkingColor(w, h, doc.WorkingDepth, doc.Profile);
        try
        {
            DocumentRenderer.Render(doc, small, small.Info.Rect, new RenderView((float)scale, SKPoint.Empty));
            return small;
        }
        catch { small.Dispose(); throw; }
    }
}

public sealed partial class EditorSession
{
    public void ApplySceneDepth(SceneDepthDraft draft)
    {
        if (draft.Parent != this) throw new InvalidOperationException("The depth edit belongs to another document.");
        draft.Commit();
    }

    public void RemoveSceneDepthMask(Layer layer)
    {
        if (Document.Find(layer.Id) != layer || layer.SceneDepth?.Kind != SceneDepthKind.RangeMask || PixelsLocked(layer)) return;
        Apply("Remove Depth Range Mask", () => layer.SceneDepth = null);
        InvalidateAll();
        NotifyLayersChanged();
    }
}
