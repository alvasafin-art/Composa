using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using Composa.Selections;
using SkiaSharp;

namespace Composa.Editing;

public enum Tool { Move, Marquee, Lasso, Wand, SelectionBrush, Crop, Brush, SpotHealing, CloneStamp, Smear, Gradient, Shape, Text, Eyedropper, Hand, Zoom, ObjectSelectionAi, RemoveObject, Bucket, HealingBrush, Patch, Pen, Eraser, TextOnPath, VerticalText, PromptRegion, Artboard }

public enum MarqueeKind { Rectangle, Ellipse }
public enum LassoKind { Freehand, Polygonal }
/// <summary>The Magic tool's modes: Wand selects pixels of a similar color, Object traces the object under the click.</summary>
public enum WandMode { Wand, Object }
public enum SmearMode { Liquify, Blur, Smudge, Dodge, Burn }

/// <summary>
/// One open project: the document, its undo history, the flattened preview, and every editing command. It has no
/// UI dependencies, so the whole editor can be driven from tests.
/// </summary>
public sealed partial class EditorSession
{
    public readonly record struct VisibilityChange(Guid LayerId, bool Visible, SKRect? Bounds);

    private Document document;
    private Document? pendingBefore;
    private Document? PendingCanvas => pendingBefore?.ActiveArtboardId is { } id
        ? pendingBefore.Surfaces.FirstOrDefault(board => board.Id == id)?.Contents : pendingBefore;
    private string pendingName = "";
    private SKBitmap? composite;
    private SKRectI dirty;
    private int transactionDepth;

    public EditorSession(Document document)
    {
        this.document = OpenProjectDocument(document);
        dirty = this.document.Bounds;
        savedState = History.CurrentId;
    }

    public static EditorSession NewCanvas(int width, int height, SKColor? background = null)
        => NewCanvas(width, height, background, ColorDepth.Eight);

    public static EditorSession NewCanvas(int width, int height, SKColor? background, ColorDepth depth)
        => NewCanvas(width, height, background, depth, artboardName: null);

    public static EditorSession NewCanvas(int width, int height, SKColor? background, ColorDepth depth, string? artboardName)
    {
        var document = new Document(width, height) { Depth = depth };
        ValidateCanvasDepth(document.Width, document.Height, depth);
        Guid? backgroundLayerId = null;
        if (artboardName != null && background is { Alpha: > 0 } artboardColor)
        {
            var backgroundLayer = CreateArtboardBackground(document, artboardColor);
            document.Layers.Add(backgroundLayer);
            backgroundLayerId = backgroundLayer.Id;
        }
        var pixels = Pixels.NewLayerColor(document.Width, document.Height, depth, document.Profile);
        if (artboardName == null && background is { } color) pixels.Erase(color);
        var layer = Layer.Raster(artboardName == null && background != null ? "Background" : "Layer 1", pixels);
        document.Layers.Add(layer);
        document.SetActive(layer.Id);
        var session = new EditorSession(document);
        session.History.BaseName = "New Canvas";
        if (artboardName != null)
        {
            session.StartArtboards(artboardName, backgroundLayerId: backgroundLayerId);
            session.History.BaseName = "New Artboard";
        }
        return session;
    }

    public Document Document => document;
    public History History { get; } = new();
    public string? FilePath { get; set; }
    /// <summary>
    /// Whether the document differs from its file: true in any state but the one saved, so undoing back to where the
    /// document was saved makes it unmodified again. A new canvas starts unmodified; a recovered copy never is until
    /// it is saved.
    /// </summary>
    public bool IsModified => History.CurrentId != savedState;
    /// <summary>The history state that is on disk, or null when none is.</summary>
    private long? savedState;
    /// <summary>Counts every change to the document, so autosave can tell whether anything happened since its last copy.</summary>
    public int Revision { get; private set; }
    /// <summary>The name shown for a project that has not been saved yet.</summary>
    public string? SuggestedName { get; set; }
    public string Title => FilePath != null ? Path.GetFileNameWithoutExtension(FilePath) : SuggestedName ?? "Untitled";

    // Tool state shared with the UI.
    private Tool tool = Tool.Move;
    /// <summary>The current tool. Leaving the Type tool finishes any text being typed.</summary>
    public Tool Tool
    {
        get => tool;
        set
        {
            // Older preferences and integrations may still request the separate rectangle tool.
            if (value == Tool.ObjectSelectionAi) { value = Tool.Wand; WandMode = WandMode.Object; }
            if (value is Tool.Brush or Tool.Eraser) eraserMode = value == Tool.Eraser;
            if (value != tool && WarpEdit != null) CommitWarp();
            if (value != tool && TextEdit != null) FinishText();
            tool = value;
        }
    }
    private SKColor layerForeground = SKColors.Black, layerBackground = SKColors.White;
    private SKColor maskForeground = SKColors.Black, maskBackground = SKColors.White;
    public void CopyBrushColorsFrom(EditorSession source)
    {
        layerForeground = source.layerForeground;
        layerBackground = source.layerBackground;
        maskForeground = source.maskForeground;
        maskBackground = source.maskBackground;
    }

    public SKColor Foreground
    {
        get => IsEditingMask ? maskForeground : layerForeground;
        set { if (IsEditingMask) maskForeground = value; else layerForeground = value; }
    }
    public SKColor Background
    {
        get => IsEditingMask ? maskBackground : layerBackground;
        set { if (IsEditingMask) maskBackground = value; else layerBackground = value; }
    }
    public Dictionary<string, BrushSettings> ToolBrushes { get; set; } = [];
    public BrushSettings PaintBrush { get => BrushFor(nameof(Tool.Brush)); set => ToolBrushes[nameof(Tool.Brush)] = value; }
    public BrushSettings EraserBrush { get => BrushFor(nameof(Tool.Eraser)); set => ToolBrushes[nameof(Tool.Eraser)] = value; }
    public double HealingBrushHardness
    {
        get => BrushFor(nameof(Tool.HealingBrush)).Hardness;
        set => ToolBrushes[nameof(Tool.HealingBrush)] = BrushFor(nameof(Tool.HealingBrush)) with
        {
            Hardness = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 1
        };
    }

    private static readonly BrushSettings DefaultBrush = new();
    private static readonly BrushSettings DefaultHealingBrush = new() { Hardness = 1 };

    private string BrushKey => Tool == Tool.Smear ? $"{Tool.Smear}.{SmearMode}" : Tool.ToString();
    private BrushSettings BrushFor(string key) => ToolBrushes.TryGetValue(key, out var brush) ? brush :
        key switch
        {
            nameof(Tool.Brush) or nameof(Tool.Eraser) => BrushSettings.PaintDefaults,
            nameof(Tool.HealingBrush) => DefaultHealingBrush,
            _ => DefaultBrush
        };
    public BrushSettings Brush { get => BrushFor(BrushKey); set => ToolBrushes[BrushKey] = value; }
    private bool eraserMode;
    public bool EraserMode
    {
        get => eraserMode;
        set
        {
            eraserMode = value;
            if (Tool is Tool.Brush or Tool.Eraser) Tool = value ? Tool.Eraser : Tool.Brush;
        }
    }
    public SmearMode SmearMode { get; set; } = SmearMode.Blur;
    public MarqueeKind MarqueeKind { get; set; }
    public LassoKind LassoKind { get; set; }
    public Dictionary<Tool, double> FeatherByTool { get; set; } = [];
    public double Feather { get => FeatherByTool.GetValueOrDefault(Tool); set => FeatherByTool[Tool] = value; }
    public int WandTolerance { get; set; } = 32;
    public bool WandContiguous { get; set; } = true;
    public WandMode WandMode { get; set; }
    /// <summary>Object mode: positive values tighten the detected outline inward, negative ones loosen it, in pixels.</summary>
    public int ObjectEdgeOffset { get; set; }
    public bool SampleAllLayers { get; set; }
    public Dictionary<Tool, bool> RetouchSampleAllLayersByTool { get; set; } = [];
    public bool RetouchSampleAllLayers { get => RetouchSampleAllLayersByTool.GetValueOrDefault(Tool); set => RetouchSampleAllLayersByTool[Tool] = value; }
    public bool PromptRegionsVisible { get; set; } = true;
    public int? RevealedPromptRegion { get; set; }
    public Dictionary<Tool, bool> CloneAlignedByTool { get; set; } = [];
    public bool CloneAligned { get => CloneAlignedByTool.GetValueOrDefault(Tool, true); set => CloneAlignedByTool[Tool] = value; }
    /// <summary>Pixels the selection bar's Expand, Contract and Feather buttons work by.</summary>
    public int SelectionExpandAmount { get; set; } = 1;
    public int SelectionContractAmount { get; set; } = 1;
    public int SelectionFeatherAmount { get; set; } = 2;
    /// <summary>The crop bar's ratio: one of <see cref="CropRatios"/>. Free lets the box take any shape.</summary>
    public string CropRatio { get; set; } = "Free";
    public static readonly string[] CropRatios = ["Free", "Original", "1:1", "4:3", "3:4", "16:9", "9:16"];
    /// <summary>Width over height for the chosen crop ratio, or null for Free.</summary>
    public double? CropAspect => CropRatio switch
    {
        "Original" => (double)document.Width / document.Height,
        "1:1" => 1,
        "4:3" => 4 / 3.0,
        "3:4" => 3 / 4.0,
        "16:9" => 16 / 9.0,
        "9:16" => 9 / 16.0,
        _ => null
    };
    public ShapeKind ShapeKind { get; set; } = ShapeKind.Rectangle;
    public double ShapeCornerRadius { get; set; }
    public int ShapePoints { get; set; } = 5;
    public double StarInnerRatio { get; set; } = .5;
    // Tool defaults contain no document geometry. A line uses the foreground as its ink,
    // independently of whether the outline of a closed shape is enabled.
    private ShapeStyle shapeDefaults = new(ShapeKind.Rectangle, 0, 0);
    private bool lineEnabled = true;

    public void CopyShapeDefaultsFrom(EditorSession source)
    {
        shapeDefaults = source.shapeDefaults;
        lineEnabled = source.lineEnabled;
        ShapeKind = source.ShapeKind;
        ShapeCornerRadius = source.ShapeCornerRadius;
        ShapePoints = source.ShapePoints;
        StarInnerRatio = source.StarInnerRatio;
        ShapeLineWidth = source.ShapeLineWidth;
    }

    public ShapeStyle CurrentShapeStyle
    {
        get => (shapeDefaults with
        {
            Kind = ShapeKind, Fill = (uint)Foreground, Points = ShapePoints, InnerRatio = StarInnerRatio,
            LineWidth = ShapeLineWidth, StrokeEnabled = ShapeKind == ShapeKind.Line ? lineEnabled : shapeDefaults.StrokeEnabled
        }).WithRadius(ShapeCornerRadius);
        set
        {
            Foreground = new SKColor(value.Fill);
            ShapeCornerRadius = value.CornerRadius;
            ShapePoints = value.Points;
            StarInnerRatio = value.InnerRatio;
            ShapeLineWidth = value.LineWidth;
            if (value.Kind == ShapeKind.Line) lineEnabled = value.StrokeEnabled;
            shapeDefaults = shapeDefaults with
            {
                FillGradient = value.FillGradient, FillEnabled = value.FillEnabled, Stroke = value.Stroke,
                StrokeGradient = value.StrokeGradient, StrokeWidth = value.StrokeWidth,
                StrokeEnabled = value.Kind == ShapeKind.Line ? shapeDefaults.StrokeEnabled : value.StrokeEnabled
            };
        }
    }
    public GradientRamp? GradientRamp { get; set; }
    /// <summary>A Line shape's thickness in document pixels.</summary>
    public double ShapeLineWidth { get; set; } = 4;
    /// <summary>The settings new text starts with; the color follows the foreground color.</summary>
    public TextStyle TextDefaults { get; set; } = new() { CompactFrame = true };
    public bool GradientToTransparent { get; set; }
    public bool GradientRadial { get; set; }
    public double GradientOpacity { get; set; } = 1;
    /// <summary>When the active layer has a mask: paint, fill and filter the mask instead of the pixels.</summary>
    private bool editingMask, editingSmartFilterMask;
    public bool EditingMask { get => editingMask; set { if (channelTransform != null) CommitTransform(); editingMask = value; editingSmartFilterMask = false; if (value || editingAlphaChannel != null) ResetChannelTarget(); } }
    public bool EditingSmartFilterMask { get => editingSmartFilterMask; set { if (channelTransform != null) CommitTransform(); editingSmartFilterMask = value; if (value) { editingMask = false; ResetChannelTarget(); } } }
    public Guid? SoloLayerId { get; set; }

    /// <summary>Raised after pixels changed; the rectangle is in document space (null means everything, including size).</summary>
    public event Action<SKRectI?>? CanvasChanged;
    /// <summary>Canvas damage and the visibility edit that caused it, when a retained viewport can use it.</summary>
    public event Action<SKRectI?, VisibilityChange?>? ViewportInvalidated;
    /// <summary>Raised when layers were added, removed, reordered or had their properties changed.</summary>
    public event Action? LayersChanged;
    public event Action? SelectionChanged;
    public event Action? HistoryChanged;
    /// <summary>Raised when an edit could not be carried out, with a message for the user.</summary>
    public event Action<string>? Problem;

    public Layer? ActiveLayer => document.ActiveLayer;
    public bool IsEditingSmartFilterMask => editingSmartFilterMask && ActiveLayer is { SmartFilterMask: not null, FilterSource: not null };
    public bool IsEditingMask => IsEditingAlphaChannel || IsEditingSmartFilterMask || editingMask && ActiveLayer?.Mask != null;
    public SKBitmap? EditingMaskBitmap => IsEditingMask && PixelEditLayer is { } layer ? MaskTarget(layer) : null;
    public bool HasPendingEdit => pendingBefore != null;

    // ---- Undo ---------------------------------------------------------------------------------------------------

    /// <summary>Starts an edit that may be previewed live and later committed or cancelled.</summary>
    public void Begin(string name)
    {
        if (transactionDepth > 0) return; // Scripted strokes/text belong to the enclosing transaction.
        FinishInteraction();
        pendingBefore = CaptureProject();
        pendingName = name;
        canvasPropertyEdit = false;
    }

    /// <summary>
    /// Completes whatever live edit is still open. A new edit must never start while a stroke, preview, transform or
    /// pixel move is in flight: those keep replacing (and disposing) bitmaps, which must not end up in a snapshot.
    /// </summary>
    private void FinishInteraction()
    {
        // Color Range's panel is not modal, so another edit can begin while it is open; that keeps what it shows.
        if (ColorRange != null) CommitColorRange();
        if (WarpEdit != null) CommitWarp();
        if (TextEdit != null) FinishText();
        else if (stroke != null) EndStroke();
        else if (IsPaintingSelection) EndSelectionBrush();
        else if (floatLayer != null) EndMovePixels(keep: true);
        else if (previewLayer != null) CommitPreview();
        else if (Transform != null) CommitTransform();
        else if (pendingBefore != null) Commit();
    }

    /// <summary>True while a drag, preview or other uncommitted edit is open.</summary>
    public bool IsInteracting => pendingBefore != null;
    /// <summary>Automation owns the open edit and awaits its AI work with the document locked.</summary>
    public bool IsInTransaction => transactionDepth > 0;

    public void Commit() => Commit(null);

    private void Commit(Guid? variantVisibility)
    {
        if (transactionDepth > 0) return;
        if (pendingBefore == null) return;
        var source = ActiveArtboard;
        if (source != null)
        {
            try { RouteCanvasObjects(); }
            catch (InvalidOperationException error) { Cancel(); Problem?.Invoke(error.Message); return; }
        }
        History.Push(pendingName, pendingBefore, variantVisibility);
        pendingBefore = null;
        canvasPropertyEdit = false;
        Revision++;
        if (source != ActiveArtboard) FinishArtboardChange(source);
        HistoryChanged?.Invoke();
    }

    public void Cancel()
    {
        if (transactionDepth > 0) return; // A no-op inner stroke must not discard the outer edit.
        if (pendingBefore == null) return;
        canvasPropertyEdit = false;
        Restore(pendingBefore);
        pendingBefore = null;
    }

    /// <summary>Runs a complete, undoable edit.</summary>
    public void Apply(string name, Action edit) => Apply(name, edit, null);

    private void Apply(string name, Action edit, Guid? variantVisibility)
    {
        if (transactionDepth > 0) { edit(); return; }
        Begin(name);
        try { edit(); }
        catch { Cancel(); throw; }
        Commit(variantVisibility);
    }

    /// <summary>Runs multiple ordinary editor commands as one history entry for automation, scripts and assistants.</summary>
    public void RunTransaction(string name, Action<EditorSession> commands)
    {
        if (transactionDepth > 0) { commands(this); return; }
        Begin(name);
        transactionDepth++;
        try { commands(this); }
        catch
        {
            transactionDepth--;
            Cancel();
            throw;
        }
        transactionDepth--;
        Commit();
    }

    /// <summary>Runs editor commands and awaited AI work as one history entry.</summary>
    public async Task RunTransactionAsync(string name, Func<EditorSession, Task> commands)
    {
        if (transactionDepth > 0) { await commands(this); return; }
        Begin(name);
        transactionDepth++;
        try { await commands(this); }
        catch
        {
            transactionDepth--;
            Cancel();
            throw;
        }
        transactionDepth--;
        Commit();
    }

    /// <summary>A failed automation command restores its own changes without losing the enclosing transaction.</summary>
    public async Task<T> RunSavepointAsync<T>(Func<Task<T>> command)
    {
        if (transactionDepth == 0) throw new InvalidOperationException("A savepoint requires an enclosing transaction.");
        var before = CaptureProject();
        try { return await command(); }
        catch { FinishInteraction(); Restore(before); throw; }
    }

    public bool CanUndo => History.CanUndo && pendingBefore == null;
    public bool CanRedo => History.CanRedo && pendingBefore == null;

    public void Undo()
    {
        if (!CanUndo) return;
        if (History.Undo(CaptureProject()) is { } state) Restore(state);
        Revision++;
        HistoryChanged?.Invoke();
    }

    public void Redo()
    {
        if (!CanRedo) return;
        if (History.Redo(CaptureProject()) is { } state) Restore(state);
        Revision++;
        HistoryChanged?.Invoke();
    }

    /// <summary>Folds the step just committed into the one before it, and says so, since the list of steps changed after the commit announced it.</summary>
    private void FoldLastStep(string name)
    {
        // Inner commands have not committed a step; folding here would merge the user's older history.
        if (transactionDepth > 0) return;
        History.MergeLast(name);
        HistoryChanged?.Invoke();
    }

    /// <summary>
    /// Goes to the state at <paramref name="index"/> in <see cref="History.Steps"/> in one move, however many steps
    /// away it is, as a click in the History panel does. What is still open is finished first, as a new command would
    /// finish it; text being typed then adds its step, and an index past what is left goes nowhere.
    /// </summary>
    public void GoToHistory(int index)
    {
        FinishInteraction();
        if (History.GoTo(index, CaptureProject()) is not { } state) return;
        Restore(state);
        Revision++;
        HistoryChanged?.Invoke();
    }

    private void Restore(Document state)
    {
        var alpha = EditingAlphaChannel is { } name ? document.AlphaChannels[name] : null;
        var before = ActiveArtboard;
        var hadArtboards = project != null;
        var restored = OpenProjectDocument(state);
        var resized = restored.Width != document.Width || restored.Height != document.Height;
        var regionsChanged = !document.PromptRegions.SequenceEqual(restored.PromptRegions);
        document = restored;
        if (before?.Id != ActiveArtboard?.Id) ResetArtboardTargets();
        if (hadArtboards || project != null) NotifyArtboardChange(before);
        channelControls = null;
        if (editingAlphaChannel != null && !document.AlphaChannels.ContainsKey(editingAlphaChannel))
            editingAlphaChannel = alpha == null ? null : document.AlphaChannels.FirstOrDefault(pair => ReferenceEquals(pair.Value, alpha)).Key;
        if (editingAlphaChannel == null) AlphaChannelOverlay = false;
        if (resized) composite = null;
        if (hadArtboards || project != null) InvalidateArtboardView();
        else InvalidateAll();
        LayersChanged?.Invoke();
        SelectionChanged?.Invoke();
        ChannelsChanged?.Invoke();
        if (regionsChanged) PromptRegionsChanged?.Invoke();
    }

    /// <summary>Marks a document that did not come from a saved file (a recovered copy) as needing a save.</summary>
    public void MarkModified()
    {
        savedState = null;
        Revision++;
        HistoryChanged?.Invoke();
    }

    /// <summary>
    /// Image > Duplicate: a copy of the document as a new session named after this one, with a history of its own. The
    /// copy shares the committed bitmaps, which never change. It needs saving only when this document did: a copy of
    /// a file as it is on disk loses nothing when it is closed. Its History panel starts from a row named Duplicate.
    /// </summary>
    public EditorSession Duplicate()
    {
        if (IsEditingText) FinishText();
        var copy = new EditorSession(CaptureProject()) { SuggestedName = Title + " copy" };
        copy.History.BaseName = "Duplicate";
        if (IsModified) copy.MarkModified();
        return copy;
    }

    public void MarkSaved(string path) => MarkSaved(path, History.CurrentId);

    /// <summary>Records contents applied to their parent, without inventing a filesystem path.</summary>
    public void MarkEmbeddedSaved(long? state = null)
    {
        savedState = state ?? History.CurrentId;
        HistoryChanged?.Invoke();
    }

    /// <summary>
    /// Records that the document in history state <paramref name="state"/> (<see cref="History.CurrentId"/> when the
    /// snapshot was taken) is on disk at <paramref name="path"/>. A save writes a snapshot off the UI thread, so an
    /// edit made while it was writing keeps the document modified, and undoing that edit makes it saved again.
    /// </summary>
    public void MarkSaved(string path, long state)
    {
        FilePath = path;
        savedState = state;
        HistoryChanged?.Invoke();
    }

    /// <summary>Whether <paramref name="state"/> is the one on disk, for the History panel's mark.</summary>
    public bool IsSavedState(long state) => savedState == state && FilePath != null;

    // ---- Flattened preview --------------------------------------------------------------------------------------

    public void Invalidate(SKRectI area)
    {
        ArtboardPixelsChanged();
        dirty = Geometry.Union(dirty, Geometry.Intersect(area, document.Bounds));
        NotifyCanvasChanged(area);
    }

    public void Invalidate(SKRect area) => Invalidate(Geometry.RoundOut(area));

    public void InvalidateAll() => InvalidateAll(null);

    private void InvalidateAll(VisibilityChange? visibility)
    {
        ArtboardPixelsChanged();
        dirty = document.Bounds;
        NotifyCanvasChanged(null, visibility);
    }

    private void NotifyCanvasChanged(SKRectI? area, VisibilityChange? visibility = null)
    {
        CanvasChanged?.Invoke(area);
        ViewportInvalidated?.Invoke(area, visibility);
    }

    public void NotifyLayersChanged() => NotifyLayerChange(LayerChangeKind.General);

    /// <summary>Releases the closed tab's document, history and caches. Captured snapshots keep their own bitmaps.</summary>
    public void ReleaseClosedResources(IEnumerable<EditorSession> remaining)
    {
        committedStrokeEffect?.Basis.Dispose();
        committedStrokeEffect = null;
        inactiveRasters = null;
        artboardContents.Clear();
        ArtboardLayoutChanged();
        var closed = new HashSet<SKBitmap>(ReferenceEqualityComparer.Instance);
        var inUse = new HashSet<SKBitmap>(ReferenceEqualityComparer.Instance);
        DiscardPreparedBrushDab();
        Volatile.Write(ref filterPrefix, null);
        (project ?? document).CollectBitmaps(closed);
        History.CollectBitmaps(closed);
        foreach (var other in remaining)
        {
            (other.project ?? other.document).CollectBitmaps(inUse);
            other.History.CollectBitmaps(inUse);
        }
        closed.ExceptWith(inUse);
        LayerEffectsRenderer.Forget(closed);
        foreach (var bitmap in closed) Pixels.ForgetDisplayLevels(bitmap);
        History.Clear();
        composite = null;
        pendingBefore = null;
        // Asynchronous UI work can still hold the session after the tab is gone.
        // Drop its ownership without changing a document or pixels a reader already captured.
        project = null;
        ActiveArtboard = null;
        document = new Document(document.Width, document.Height)
        {
            Depth = document.Depth,
            Profile = document.Profile,
            Resolution = document.Resolution
        };
    }

    /// <summary>The flattened document, brought up to date. Call from the UI thread.</summary>
    public SKBitmap Composite()
    {
        if (composite == null || composite.Width != document.Width || composite.Height != document.Height)
        {
#if CANVAS_PERFORMANCE
            var allocationStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            composite = Pixels.NewColor(document.Width, document.Height);
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("Display composite allocation", allocationStart);
#endif
            dirty = document.Bounds;
        }
        if (!dirty.IsEmpty)
        {
            DocumentRenderer.Render(document, composite, dirty, CurrentOptions());
            dirty = SKRectI.Empty;
        }
        return composite;
    }

    private RenderOptions SoloOptions(Guid solo)
    {
        // Showing one layer alone: its ancestors and descendants stay, everything else renders hidden.
        var overrides = new Dictionary<Guid, Layer>();
        var keep = new HashSet<Guid> { solo };
        for (var parent = document.ParentOf(solo); parent != null; parent = document.ParentOf(parent.Id)) keep.Add(parent.Id);
        if (document.Find(solo) is { } target) foreach (var child in Document.Flatten(target.Children)) keep.Add(child.Id);
        foreach (var layer in document.AllLayers())
        {
            if (keep.Contains(layer.Id)) continue;
            var hidden = layer.Clone();
            hidden.Visible = false;
            overrides[layer.Id] = hidden;
        }
        return new RenderOptions { Overrides = overrides };
    }

    /// <summary>
    /// Renders what a view shows straight from the layers, at the view's own resolution. The canvas uses this rather
    /// than <see cref="Composite"/>, so its cost follows the screen size and not the document size.
    /// </summary>
    private Guid? comparisonGroup;

    public void CompareWithoutVariants(Guid? groupId)
    {
        if (comparisonGroup == groupId) return;
        comparisonGroup = groupId;
        NotifyCanvasChanged(null);
    }

    private bool CanUseRegularViewport => mockupViewport == null && !IsInteracting && strokeLayer == null && finishingStrokeEffect == null &&
        SoloLayerId == null && comparisonGroup == null && fontSample == null &&
        !IsEditingAlphaChannel && VisibleRgbChannels == RgbChannels.All;

    public bool CanRetainVisibilityBands(RenderView view) => CanUseRegularViewport && view.Scale > 0 && view.Scale <= 1;

    public bool CanReuseCanvasPan => CanUseRegularViewport && DocumentRenderer.CanReuseViewportPan(document);

    public DocumentRenderer.CachedCanvasFrame? CaptureSmallCanvasFrame() => CanCaptureCanvasFrame && Transform != null &&
        !IsEditingMask && !IsEditingChannel && VisibleRgbChannels == RgbChannels.All && SoloLayerId == null && comparisonGroup == null
        ? DocumentRenderer.CaptureCachedCanvasFrame(document) : null;

    /// <summary>A bounded warm composition with no source reduction or style builders.</summary>
    public DocumentRenderer.CachedCanvasFrame? CaptureWarmCanvasFrame(float scale)
    {
        if (!CanUseRegularViewport || IsEditingMask || IsEditingChannel || GpuAcceleration.EditorEnabled || !float.IsFinite(scale) || scale is < .0625f or > 1) return null;
        if (document.WorkingDepth == ColorDepth.Eight && !document.AllLayers().Any(l => l.Visible && l.Effects?.Visible().IsEmpty == false)) return null;
        foreach (var layer in document.AllLayers().Where(l => l.Visible && l.Pixels != null))
            if (layer.Pixels!.ColorType is not (SKColorType.Rgba8888 or SKColorType.RgbaF32) || !Pixels.ProfileOf(layer.Pixels).Equals(document.Profile) ||
                layer.Matrix != SKMatrix.CreateTranslation(layer.Matrix.TransX, layer.Matrix.TransY) || layer.Clipped || layer.Blend != BlendMode.Normal) return null;
        var prepared = DocumentRenderer.CaptureCachedCanvasFrame(document, allowFadedGroups: true)?.HoldWarmSources(scale);
        if (prepared != null) finishingStrokeEffect = null;
        return prepared;
    }

    public DocumentRenderer.ViewportScene? CaptureGpuViewport(SKSizeI size, RenderView view, bool movingLayer) =>
        GpuAcceleration.EditorEnabled && !IsEditingText && mockupViewport == null && document.SceneCamera is not { HasMotion: true } && (CanUseRegularViewport || movingLayer && Transform != null &&
            !IsEditingMask && !IsEditingChannel && VisibleRgbChannels == RgbChannels.All &&
            SoloLayerId == null && comparisonGroup == null && fontSample == null)
            ? DocumentRenderer.CaptureViewport(document, size, view) : null;

    /// <summary>Refreshes affected bands of an otherwise current, fully rendered viewport.</summary>
    public bool TryRefreshVisibilityBands(SKBitmap target, SKRectI viewport, RenderView view, SKRect bounds) =>
        CanRetainVisibilityBands(view) && DocumentRenderer.TryRefreshVisibility(document, target, viewport, view, bounds);

    public EditorSession CaptureNavigatorView()
    {
        if (mockupViewport != null) return new(mockupViewport.Clone());
        return new EditorSession(document.Clone())
        {
            editingAlphaChannel = editingAlphaChannel, VisibleRgbChannels = VisibleRgbChannels, AlphaChannelOverlay = AlphaChannelOverlay,
            SoloLayerId = SoloLayerId, comparisonGroup = comparisonGroup, fontSample = fontSample?.Clone()
        };
    }

    /// <summary>
    /// Captures a structural render snapshot on the editor thread. Committed raster planes are
    /// borrowed, never copied or disposed: edits replace them, and the snapshot keeps them alive.
    /// Live edits still use their specialized presentation until their mutable buffers commit.
    /// </summary>
    private Guid? capturedWarpLayer;
    private long capturedWarpIdentity;

    public EditorSession? CaptureCanvasFrame() => CanCaptureCanvasFrame ? CaptureCanvasFrameState() : null;

    private EditorSession CaptureCanvasFrameState()
    {
        // EndStroke has committed immutable pixels. A worker prepares the canonical
        // result, rather than borrowing the final interactive effect patch.
        if (!IsStroking) finishingStrokeEffect = null;
        // CurrentOptions normally clears a deleted solo target while rendering. Do it
        // on the editor before cloning, so normalization cannot make every snapshot stale.
        if (SoloLayerId is { } solo && document.Find(solo) == null) SoloLayerId = null;
        var snapshot = CaptureNavigatorView();
        snapshot.capturedWarpLayer = WarpEdit?.Layer.Id;
        snapshot.capturedWarpIdentity = CanvasWarpIdentity;
        CaptureFilterDraft(snapshot);
        return snapshot;
    }

    // TransformEdit changes placement records, never the borrowed source planes.
    // Channel/floating previews and enclosing scripted transactions own mutable pixels.
    public bool CanCaptureCanvasFrame => (!IsInteracting || Transform != null && channelTransform == null &&
        !IsEditingChannel && !IsMovingPixels && transactionDepth == 0 || (WarpEdit != null || ViewFilterDraft != null && !ComposeFilterDraftDirectly) && transactionDepth == 0) && !IsEditingText && strokeLayer == null &&
        mockupViewport == null && fontSample == null;

    public bool MatchesCanvasPresentation(EditorSession snapshot) =>
        document.Width == snapshot.document.Width && document.Height == snapshot.document.Height &&
        document.Depth == snapshot.document.Depth && document.ColorMode == snapshot.document.ColorMode && document.Profile.Equals(snapshot.document.Profile) &&
        editingAlphaChannel == snapshot.editingAlphaChannel && VisibleRgbChannels == snapshot.VisibleRgbChannels &&
        AlphaChannelOverlay == snapshot.AlphaChannelOverlay && SoloLayerId == snapshot.SoloLayerId &&
        comparisonGroup == snapshot.comparisonGroup && CanvasWarpIdentity == snapshot.capturedWarpIdentity && MatchesFilterDraft(snapshot);

    public void RenderView(SKBitmap target, SKRectI area, RenderView view) => RenderViewportFrame(target, area, view);

    /// <summary>Renders newly exposed pixels on a stable viewport grid during panning.</summary>
    public void RenderPanStrip(SKBitmap target, SKRectI area, RenderView view) =>
        DocumentRenderer.RenderViewport(mockupViewport ?? document, target, area, view, mockupViewport == null ? DisplayOptions() : null, parallelizeLayerStrips: true);

    /// <summary>Renders the viewport and reports whether a full frame can be refreshed in CPU bands.</summary>
    public bool RenderViewportFrame(SKBitmap target, SKRectI area, RenderView view, bool interactiveWarp = false, SKRectI? bandExtent = null,
        CancellationToken cancellation = default) => RenderViewportFrameCore(target, area, view, interactiveWarp, bandExtent, cancellation, exactDamage: false);

    /// <summary>Refreshes exactly this damage on the full frame's sampling grid, leaving every other pixel intact.</summary>
    public bool RenderViewportRegion(SKBitmap target, SKRectI area, RenderView view, SKRectI frame,
        CancellationToken cancellation = default) => RenderViewportFrameCore(target, area, view, false, frame, cancellation, exactDamage: true);

    private bool RenderViewportFrameCore(SKBitmap target, SKRectI area, RenderView view, bool interactiveWarp, SKRectI? bandExtent,
        CancellationToken cancellation, bool exactDamage)
    {
        cancellation.ThrowIfCancellationRequested();
        if (mockupViewport is { } scene)
        {
            DocumentRenderer.RenderViewport(scene, target, area, view, options: null);
            return false;
        }
        if (IsEditingAlphaChannel || VisibleRgbChannels != RgbChannels.All)
        {
            RenderChannelView(target, area, view);
            return false;
        }
        if (TryRenderFilterRaster(target, area, view, bandExtent, cancellation)) return false;
        var options = DisplayOptions();
        if (comparisonGroup is { } id && document.Find(id) is { } group)
        {
            var overrides = options?.Overrides ?? new Dictionary<Guid, Layer>();
            var hidden = group.Clone();
            hidden.Visible = false;
            overrides[id] = hidden;
            options = new RenderOptions { Overrides = overrides };
        }
        using var patch = options == null ? StrokeEffectPatch(area, view) : null;
        var editingWarp = WarpEdit?.Layer ?? (capturedWarpLayer is { } warpId ? document.Find(warpId) : null);
        var viewportWarp = editingWarp ?? (patch == null && document.SceneCamera == null && view.OutputOffset == null
            && ActiveLayer is { HasWarp: true } activeWarp ? activeWarp : null);
        if (viewportWarp != null)
        {
            var viewport = SKRect.Create(view.Origin.X, view.Origin.Y, target.Width / view.Scale, target.Height / view.Scale);
            var margin = (float)DocumentRenderer.SamplingMargin(document) + 4;
            viewport.Inflate(margin, margin);
            options = new RenderOptions { Overrides = options?.Overrides, WarpPreview = (viewportWarp.Id, viewport, editingWarp != null && interactiveWarp) };
        }
        else if (patch != null)
            options = new RenderOptions { EffectPatch = patch };
        if (cancellation.CanBeCanceled)
            options = new RenderOptions { Overrides = options?.Overrides, WarpPreview = options?.WarpPreview,
                EffectPatch = options?.EffectPatch, Cancellation = cancellation };
        return DocumentRenderer.RenderViewport(document, target, area, view, options, bandExtent, exactDamage: exactDamage) && CanRetainVisibilityBands(view);
    }

    public bool TryRenderLayerMove(SKBitmap target, SKRectI viewport, SKRectI area, RenderView view) =>
        Transform != null && !IsEditingChannel && VisibleRgbChannels == RgbChannels.All
        && SoloLayerId == null && comparisonGroup == null && fontSample == null
        && Transform.TryRenderMoveView(target, viewport, area, view);

    private RenderOptions? DisplayOptions()
    {
        var options = CurrentOptions();
        var sample = ActiveLayer?.Id == fontSample?.Id ? fontSample : null;
        var draft = ViewFilterDraft?.Layer;
        if (sample == null && draft == null) return options;
        var replacements = options?.Overrides ?? new Dictionary<Guid, Layer>();
        if (draft != null) replacements.TryAdd(draft.Id, draft);
        if (sample != null) replacements.TryAdd(sample.Id, sample);
        return new RenderOptions { Overrides = replacements };
    }

    private RenderOptions? CurrentOptions()
    {
        // Solo ends by itself when its layer is deleted, merged away or undone out of existence.
        if (SoloLayerId is { } id && document.Find(id) == null) SoloLayerId = null;
        return SoloLayerId is { } solo ? SoloOptions(solo) : null;
    }

    /// <summary>A fresh flattened copy, independent of the preview, for export and Copy Merged.</summary>
    public SKBitmap Flatten() => DocumentRenderer.Flatten(document);

    /// <summary>An owned composite for editing/clipboard sampling. The cached Composite is only the display preview.</summary>
    private SKBitmap CompositePixels() => document.WorkingDepth == ColorDepth.Sixteen || !document.Profile.Equals(Composa.ColorManagement.RgbProfile.Srgb)
        ? DocumentRenderer.Flatten(document, CurrentOptions()) : Pixels.Clone(Composite());

    /// <summary>The document-space area a layer affects when it changes.</summary>
    public SKRectI AffectedArea(Layer layer)
    {
        if (layer.Pixels == null) return document.Bounds;
        var bounds = PaddedBounds(layer, DamageMargin);
        // A clipping base also changes what its clipped layers show.
        var siblings = document.SiblingsOf(layer.Id);
        if (siblings != null)
        {
            var index = siblings.IndexOf(layer);
            for (var i = index + 1; i < siblings.Count && siblings[i].Clipped; i++)
                bounds = siblings[i].Pixels == null ? document.Bounds : Geometry.Union(bounds, Geometry.RoundOut(siblings[i].VisibleBounds));
        }
        return bounds;
    }

    private int DamageMargin => 2 + (int)Math.Ceiling(DocumentRenderer.SamplingMargin(document));

    private static SKRectI PaddedBounds(Layer layer, int margin)
    {
        var bounds = Geometry.RoundOut(layer.VisibleBounds);
        bounds.Inflate(margin, margin);
        return bounds;
    }

    // Group transforms need the same damage as the union of the individual layers. Find the
    // adjustment halo and clipping chains once per tree traversal, regardless of selection size.
    internal SKRectI AffectedArea(IReadOnlyList<Layer> moving, IReadOnlySet<Guid> ids)
    {
        var margin = DamageMargin;
        var area = SKRectI.Empty;
        foreach (var layer in moving) area = Geometry.Union(area, PaddedBounds(layer, margin));
        IncludeClipped(document.Layers);
        return area;

        void IncludeClipped(List<Layer> siblings)
        {
            var followsMoving = false;
            foreach (var layer in siblings)
            {
                if (!layer.Clipped) followsMoving = false;
                if (followsMoving) area = Geometry.Union(area, layer.Pixels == null ? document.Bounds : Geometry.RoundOut(layer.VisibleBounds));
                followsMoving |= ids.Contains(layer.Id);
                if (layer.Children.Count > 0) IncludeClipped(layer.Children);
            }
        }
    }

    public SKColor SampleColor(int x, int y, bool allLayers = true)
    {
        if (x < 0 || y < 0 || x >= document.Width || y >= document.Height) return Foreground;
        if (EditingAlphaChannel is { } alpha)
        {
            var gray = document.AlphaChannels[alpha].GetPixel(x, y).Alpha; return new(gray, gray, gray);
        }
        SKColor color;
        if (document.Profile.Equals(Composa.ColorManagement.RgbProfile.Srgb)) color = Composite().GetPixel(x, y);
        else
        {
            using var sample = Pixels.NewWorkingColor(1, 1, document.WorkingDepth, document.Profile);
            DocumentRenderer.Render(document, sample, new SKRectI(0, 0, 1, 1), new RenderView(1, new SKPoint(x, y)), CurrentOptions());
            var p = new PixelBuffer(sample).Read(0, 0).Straight;
            byte Byte(float v) => (byte)Math.Clamp(Math.Round(v * 255), 0, 255);
            color = new(Byte(p.R), Byte(p.G), Byte(p.B), Byte(p.A));
        }
        if (color.Alpha == 0) return Foreground;
        if (IsEditingComponent && Pixels.IsSingleChannel(EditingRgbChannels))
        {
            var gray = EditingRgbChannels == RgbChannels.Red ? color.Red : EditingRgbChannels == RgbChannels.Green ? color.Green : color.Blue;
            return new(gray, gray, gray);
        }
        return color.WithAlpha(255);
    }

    public void SwapColors() => (Foreground, Background) = (Background, Foreground);

    /// <summary>
    /// Tab steps the current tool through its own modes, the setting at the left of its options bar. Tools without
    /// modes (Move, Crop, Text, Eyedropper, Hand, Zoom) ignore it.
    public void CycleShape() => ShapeKind = ShapeKind switch
    {
        ShapeKind.Rectangle or ShapeKind.RoundedRectangle => ShapeKind.Polygon,
        ShapeKind.Polygon => ShapeKind.Star,
        ShapeKind.Star => ShapeKind.Ellipse,
        ShapeKind.Ellipse => ShapeKind.Line,
        _ => ShapeKind.Rectangle
    };

    /// </summary>
    public void CycleToolMode()
    {
        static T Next<T>(T value) where T : struct, Enum { var all = Enum.GetValues<T>(); return all[(Array.IndexOf(all, value) + 1) % all.Length]; }
        switch (Tool)
        {
            case Tool.Marquee: MarqueeKind = Next(MarqueeKind); break;
            case Tool.Lasso: LassoKind = Next(LassoKind); break;
            case Tool.Wand: WandMode = Next(WandMode); break;
            case Tool.SelectionBrush: SelectionBrushMode = SelectionBrushMode == SelectionMode.Add ? SelectionMode.Subtract : SelectionMode.Add; break;
            case Tool.Shape: CycleShape(); break;
            case Tool.Brush: Tool = Tool.Eraser; break;
            case Tool.Eraser: Tool = Tool.Brush; break;
            case Tool.Smear: SmearMode = Next(SmearMode); break;
            case Tool.SpotHealing or Tool.HealingBrush or Tool.CloneStamp:
                RetouchSampleAllLayers = !RetouchSampleAllLayers;
                break;
            case Tool.Gradient: GradientRadial = !GradientRadial; break;
        }
    }

    public void ResetColors()
    {
        Foreground = SKColors.Black;
        Background = SKColors.White;
    }
}
