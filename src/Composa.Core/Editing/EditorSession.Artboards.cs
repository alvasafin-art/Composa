using System.Runtime.CompilerServices;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    private Document? project;

    public IReadOnlyList<Artboard> Artboards => project?.Artboards ?? [];
    public Artboard? ActiveArtboard { get; private set; }
    public event Action<SKPointI>? ArtboardsChanged;
    public int ArtboardRevision { get; private set; }
    public int ArtboardLayoutRevision { get; private set; }
    public bool IsChangingArtboardFocus { get; private set; }

    public bool CanCacheArtboardFrame => ActiveArtboard != null && !GpuAcceleration.EditorEnabled && CanUseRegularViewport && !IsEditingMask &&
        !IsEditingChannel && ViewFilterDraft == null && ActiveLayer?.HasWarp != true;

    // An editable clone and the frozen state it started from share a version until its pixels change.
    // Weak keys let history and its contents expire independently of the preview cache.
    private readonly ConditionalWeakTable<Document, ArtboardContent> artboardContents = new();
    private sealed record ArtboardContent(long Version);
    private long nextArtboardContent;

    public long ArtboardContentVersion(Artboard board) => ContentOf(board.Contents).Version;

    private ArtboardContent ContentOf(Document contents) =>
        artboardContents.GetValue(contents, _ => new(++nextArtboardContent));

    private Artboard CloneArtboardContents(Artboard board)
    {
        var contents = board.Contents.Clone();
        artboardContents.Add(contents, ContentOf(board.Contents));
        return board with { Contents = contents };
    }

    private void ArtboardPixelsChanged()
    {
        if (ActiveArtboard is not { } board) return;
        if (!ReferenceEquals(board.Contents, document))
        {
            ActiveArtboard = board with { Contents = document };
            project!.ArtboardItems[project.ArtboardItems.FindIndex(item => item.Id == board.Id)] = ActiveArtboard;
            inactiveRasters = null;
        }
        artboardContents.Remove(document);
        if (artboardIndex != null && !ActiveArtboard!.IsPasteboard && !artboardIndex.Matches(ActiveArtboard)) ArtboardLayoutChanged();
    }

    // These commands need a fresh active canvas, even when the underlying artwork is already cached.
    private void InvalidateArtboardView()
    {
        dirty = document.Bounds;
        NotifyCanvasChanged(null);
    }

    // Artboards other than the active one are borrowed by snapshots. They become a
    // new editable copy when selected, so a brush edit clones only its own content.
    public Document CaptureProject()
    {
        if (project == null) return document.Clone();
        var snapshot = new Document(1, 1) { ActiveArtboardId = ActiveArtboard!.Id };
        foreach (var artboard in project.ArtboardItems)
            snapshot.ArtboardItems.Add(artboard.Id == ActiveArtboard.Id
                ? CloneArtboardContents(artboard with { Contents = document }) : artboard);
        return snapshot;
    }

    // Only the active document is mutable. Reuse the other boards' inventory until
    // a board edit, a switch or a history restore changes which assets they own.
    private RasterInventory? inactiveRasters;

    private sealed class RasterInventory
    {
        public readonly HashSet<SKBitmap> Bitmaps = new(ReferenceEqualityComparer.Instance);
        public readonly HashSet<SmartObjectSource> Sources = new(ReferenceEqualityComparer.Instance);
        public long Units;

        public void Measure(RasterInventory? other = null)
        {
            Units = other?.Units ?? 0;
            foreach (var bitmap in Bitmaps)
                if (other == null || !other.Bitmaps.Contains(bitmap)) Units += ((long)bitmap.ByteCount + 3) / 4;
            foreach (var source in Sources)
                if (other == null || !other.Sources.Contains(source)) Units += (source.OriginalSvg.Length + 3L) / 4;
        }
    }

    private (bool Includes, long Units) ProjectRasterUsage(SKBitmap? shared = null, string? replacingChannel = null)
    {
        if (inactiveRasters == null && project?.Surfaces.Count > 1)
        {
            var others = new RasterInventory();
            foreach (var board in project.Surfaces)
                if (board.Id != ActiveArtboard?.Id)
                    board.Contents.CollectBitmaps(others.Bitmaps, others.Sources, includeSelection: false);
            others.Measure();
            inactiveRasters = others;
        }
        var active = new RasterInventory();
        document.CollectBitmaps(active.Bitmaps, active.Sources, includeSelection: false, replacingChannel: replacingChannel);
        active.Measure(inactiveRasters);
        return (shared != null && (active.Bitmaps.Contains(shared) || inactiveRasters?.Bitmaps.Contains(shared) == true), active.Units);
    }

    private Document OpenProjectDocument(Document state)
    {
        if (state.Artboards.Count == 0)
        {
            project = null;
            ActiveArtboard = null;
            return state;
        }

        project = new Document(1, 1);
        project.ArtboardItems.AddRange(state.Surfaces);
        var index = project.ArtboardItems.FindIndex(item => item.Id == state.ActiveArtboardId);
        index = Math.Max(0, index);
        var selected = project.ArtboardItems[index];
        ActiveArtboard = CloneArtboardContents(selected);
        project.ArtboardItems[index] = ActiveArtboard;
        return ActiveArtboard.Contents;
    }

    public void ConvertToArtboards(string name, int x = 0, int y = 0)
    {
        if (project != null) return;
        ValidateArtboardBounds(SKRectI.Create(x, y, document.Width, document.Height), document.WorkingDepth);
        Apply("Convert to Artboard", () => StartArtboards(name, x, y));
        NotifyArtboardChange(null);
        LayersChanged?.Invoke();
    }

    private void StartArtboards(string name, int x = 0, int y = 0, Guid? backgroundLayerId = null)
    {
        ActiveArtboard = new Artboard(Guid.NewGuid(), ValidateArtboardName(name), x, y, document, backgroundLayerId);
        project = new Document(1, 1);
        project.ArtboardItems.Add(ActiveArtboard);
    }

    public bool SelectArtboard(Guid id) => SelectArtboard(id, clearLayerSelection: false);

    /// <summary>Targets the artboard itself when its title or header is selected.</summary>
    public void FocusArtboard(Guid id)
    {
        if (ActiveArtboard?.Id == id)
        {
            ClearLayerSelection();
            if (IsEditingChannel) ResetChannelTarget();
        }
        else SelectArtboard(id, clearLayerSelection: true);
    }

    private bool SelectArtboard(Guid id, bool clearLayerSelection)
    {
        if (project == null || IsInTransaction || id == ActiveArtboard?.Id) return false;
        if (!project.ArtboardItems.Exists(artboard => artboard.Id == id)) return false;
        FinishInteraction();
        if (project == null) return false;
        var index = project.ArtboardItems.FindIndex(artboard => artboard.Id == id);
        if (index < 0 || id == ActiveArtboard?.Id) return false;
        var before = ActiveArtboard;
        var selected = project.ArtboardItems[index];
        ActiveArtboard = CloneArtboardContents(selected);
        project.ArtboardItems[index] = ActiveArtboard;
        document = ActiveArtboard.Contents;
        ResetArtboardTargets();
        if (clearLayerSelection)
        {
            document.SetActive(null);
            alignmentAnchor = null;
            SelectedEffect = null;
        }
        Revision++;
        var wasChangingFocus = IsChangingArtboardFocus;
        IsChangingArtboardFocus = true;
        try
        {
            NotifyArtboardChange(before, layoutChanged: false);
            InvalidateArtboardView();
            LayersChanged?.Invoke();
            SelectionChanged?.Invoke();
            ChannelsChanged?.Invoke();
            PromptRegionsChanged?.Invoke();
        }
        finally { IsChangingArtboardFocus = wasChangingFocus; }
        return true;
    }

    public void AddArtboard(string name, SKRectI bounds)
    {
        ValidateArtboardBounds(bounds, document.WorkingDepth);
        if (Artboards.Count >= Artboard.MaxCount) throw new InvalidOperationException("The project has too many artboards.");
        var before = ActiveArtboard;
        var next = new Document(bounds.Width, bounds.Height)
        {
            Depth = document.Depth, Profile = document.Profile, Resolution = document.Resolution, ColorMode = document.ColorMode
        };
        Apply("New Artboard", () =>
        {
            if (project == null) StartArtboards("Artboard 1");
            ActiveArtboard = new Artboard(Guid.NewGuid(), ValidateArtboardName(name), bounds.Left, bounds.Top, next);
            project!.ArtboardItems.Add(ActiveArtboard);
            document = next;
            ResetArtboardTargets();
        });
        FinishArtboardChange(before);
    }

    public void SetArtboard(string name, SKRectI bounds, SKColor? background = null) =>
        SetArtboard(name, bounds, background, preserveWorldContents: false);

    public void ResizeArtboard(SKRectI bounds)
    {
        if (ActiveArtboard is { IsPasteboard: false } board)
            SetArtboard(board.Name, bounds, board.Background, preserveWorldContents: true);
    }

    private void SetArtboard(string name, SKRectI bounds, SKColor? background, bool preserveWorldContents)
    {
        if (ActiveArtboard is not { IsPasteboard: false } before) return;
        name = ValidateArtboardName(name);
        ValidateArtboardBounds(bounds, document.WorkingDepth);
        var backgroundChanged = before.Background != background;
        if (before.Bounds == bounds && name == before.Name && !backgroundChanged) return;
        RunTransaction("Artboard Properties", _ =>
        {
            var crop = SKRectI.Create(bounds.Width, bounds.Height);
            if (preserveWorldContents) crop.Offset(bounds.Left - before.X, bounds.Top - before.Y);
            Crop(crop, "Resize Artboard");
            var backgroundLayer = before.BackgroundLayerId is { } id ? document.Find(id) : null;
            if (backgroundChanged)
            {
                if (backgroundLayer != null) document.SiblingsOf(backgroundLayer.Id)!.Remove(backgroundLayer);
                backgroundLayer = null;
                if (background is { } color && color.Alpha != 0)
                {
                    backgroundLayer = CreateArtboardBackground(document, color);
                    document.Layers.Insert(0, backgroundLayer);
                }
            }
            if (backgroundLayer != null)
                backgroundLayer.Transform = LayerTransform.Identity(1, 1) with { Width = bounds.Width, Height = bounds.Height };
            if (document.ActiveLayerId is { } active && document.Find(active) == null) document.SetActive(null);
            ActiveArtboard = before with { Name = name, X = bounds.Left, Y = bounds.Top, Contents = document, BackgroundLayerId = backgroundLayer?.Id };
            project!.ArtboardItems[project.ArtboardItems.FindIndex(board => board.Id == before.Id)] = ActiveArtboard;
            if (backgroundChanged) ArtboardPixelsChanged();
        });
        FinishArtboardChange(before);
    }

    private static Layer CreateArtboardBackground(Document document, SKColor color)
    {
        var pixel = Pixels.NewLayerColor(1, 1, document.Depth, document.Profile);
        Pixels.FillWorking(pixel, color);
        var background = Layer.Raster("Background", pixel);
        background.Locks = LayerLocks.All;
        background.Transform = LayerTransform.Identity(1, 1) with { Width = document.Width, Height = document.Height };
        return background;
    }

    public void DuplicateArtboard(string name, int x, int y)
    {
        if (ActiveArtboard is { } active) DuplicateArtboard(active.Id, name, x, y);
    }

    public void DuplicateArtboard(Guid sourceId, string name, int x, int y, bool keepLayerSelection = true)
    {
        if (ActiveArtboard is not { } before || Artboards.FirstOrDefault(board => board.Id == sourceId) is not { } sourceBoard)
            return;
        if (Artboards.Count >= Artboard.MaxCount) throw new InvalidOperationException("The project has too many artboards.");
        var source = sourceBoard.Contents;
        ValidateArtboardBounds(SKRectI.Create(x, y, source.Width, source.Height), source.WorkingDepth);
        Apply("Duplicate Artboard", () =>
        {
            document = source.Clone();
            document.Layers.Clear();
            document.Layers.AddRange(source.Layers.Select(layer => layer.Clone(newIds: true)));
            var layers = document.AllLayers().ToArray();
            var ids = source.AllLayers().Zip(layers, (original, clone) => (original.Id, clone.Id))
                .ToDictionary(pair => pair.Item1, pair => pair.Item2);
            foreach (var layer in layers)
            {
                if (layer.ShadowOwner is { } owner && ids.TryGetValue(owner, out var clonedOwner))
                    layer.ShadowOwner = clonedOwner;
                if (layer.SmartMockup is { } mockup && ids.TryGetValue(mockup.Receiver, out var clonedMockupReceiver))
                    layer.SmartMockup = mockup with { Receiver = clonedMockupReceiver };
                if (layer.GeometryHarmonize is { } lighting && ids.TryGetValue(lighting.Receiver, out var clonedLightingReceiver))
                    layer.GeometryHarmonize = lighting with { Receiver = clonedLightingReceiver };
                if (layer.SceneDepth is { Registration.SourceLayer: { } depthSource } depth && ids.TryGetValue(depthSource, out var clonedDepthSource))
                    layer.SceneDepth = depth with { Registration = depth.Registration with { SourceLayer = clonedDepthSource } };
            }
            if (document.SceneCamera is { Settings.SubjectLayer: { } subject } camera && ids.TryGetValue(subject, out var clonedSubject))
                document.SceneCamera = camera with { Settings = camera.Settings with { SubjectLayer = clonedSubject } };
            document.SetActive(keepLayerSelection && source.ActiveLayerId is { } selected && ids.TryGetValue(selected, out var active) ? active : null);
            var background = sourceBoard.BackgroundLayerId is { } originalBackground && ids.TryGetValue(originalBackground, out var copy) ? (Guid?)copy : null;
            ActiveArtboard = new Artboard(Guid.NewGuid(), ValidateArtboardName(name), x, y, document, background);
            project!.ArtboardItems.Add(ActiveArtboard);
            ResetArtboardTargets();
        });
        FinishArtboardChange(before);
    }

    public void MoveSelectedLayersToArtboard(Guid destination)
    {
        if (project == null || destination == ActiveArtboard?.Id) return;
        var index = project.ArtboardItems.FindIndex(item => item.Id == destination);
        if (index < 0) return;
        var roots = SelectedRoots();
        if (roots.Count == 0) return;
        if (roots.Any(PositionLocked)) throw new InvalidOperationException("Unlock the selected layers before moving them.");
        var before = ActiveArtboard;
        var destinationContents = project.ArtboardItems[index].Contents;
        if (!destinationContents.Profile.Equals(document.Profile) || destinationContents.Depth != document.Depth || destinationContents.ColorMode != document.ColorMode)
            throw new InvalidOperationException("Set both artboards to the same color profile, mode and precision before moving layers.");
        var frame = ObjectFrame(roots, false);
        var bounds = destinationContents.Bounds;
        var center = roots.Any(root => ObjectFrame([root], false) is { IsEmpty: false } box && !bounds.IntersectsWith(box));
        var dx = center ? (bounds.Width - frame.Width) / 2 - frame.Left : 0;
        var dy = center ? (bounds.Height - frame.Height) / 2 - frame.Top : 0;
        Apply("Move Layers to Artboard", () =>
        {
            TransferRoots(roots, index, dx, dy);
            if (!center || frame.Width <= bounds.Width && frame.Height <= bounds.Height) return;
            // Keep the relative layout whenever possible. An oversized selection may straddle
            // the whole page. Bring each fully excluded root to its nearest edge without scaling.
            foreach (var root in roots)
            {
                var box = ObjectFrame([root], false);
                if (box.IsEmpty || bounds.IntersectsWith(box)) continue;
                int x = Math.Clamp(box.Left, Math.Min(0, bounds.Width - box.Width), Math.Max(0, bounds.Width - box.Width));
                int y = Math.Clamp(box.Top, Math.Min(0, bounds.Height - box.Height), Math.Max(0, bounds.Height - box.Height));
                TranslateRoots([root], x - box.Left, y - box.Top, document);
            }
        });
        FinishArtboardChange(before);
    }

    private void TransferRoots(List<Layer> roots, int index, int dx, int dy)
    {
        var next = project!.ArtboardItems[index];
        var target = next.Contents.Clone();
        var styleIds = new Dictionary<Guid, Guid>();
        foreach (var layer in Document.Flatten(roots))
            foreach (var kind in Enum.GetValues<LayerStyleKind>())
            {
                if (layer.StyleBinding(kind) is not { } binding || styleIds.ContainsKey(binding.Id) ||
                    !document.Styles.TryGetValue(binding.Id, out var style)) continue;
                if (target.Styles.TryGetValue(style.Id, out var existing) && existing == style)
                {
                    styleIds.Add(style.Id, style.Id);
                    continue;
                }
                if (target.Styles.Count >= DocumentLimits.MaxLayerStyles)
                    throw new InvalidOperationException("The destination artboard has too many layer styles.");
                var name = style.Name;
                for (var suffix = 2; target.Styles.Values.Any(other => other.Kind == kind &&
                    string.Equals(other.Name, name, StringComparison.OrdinalIgnoreCase)); suffix++)
                {
                    var ending = $" ({suffix})";
                    name = style.Name[..Math.Min(style.Name.Length, LayerStyleDefinition.MaxNameLength - ending.Length)] + ending;
                }
                var id = existing == null ? style.Id : Guid.NewGuid();
                target.Styles.Add(id, style with { Id = id, Name = name });
                styleIds.Add(style.Id, id);
            }
        var clipping = roots.ToDictionary(layer => layer, layer =>
        {
            var siblings = document.SiblingsOf(layer.Id)!;
            var at = siblings.IndexOf(layer);
            var baseIndex = at - 1;
            while (baseIndex >= 0 && siblings[baseIndex].Clipped) baseIndex--;
            return layer.Clipped && baseIndex >= 0 && roots.Contains(siblings[baseIndex]);
        });
        var released = roots.Where(layer => !layer.Clipped).SelectMany(layer =>
        {
            var siblings = document.SiblingsOf(layer.Id)!;
            return siblings.Skip(siblings.IndexOf(layer) + 1).TakeWhile(child => child.Clipped);
        }).Where(layer => !roots.Contains(layer)).ToArray();

        foreach (var layer in Document.Flatten(roots))
            foreach (var kind in Enum.GetValues<LayerStyleKind>())
                if (layer.StyleBinding(kind) is { } binding && styleIds.TryGetValue(binding.Id, out var id))
                    layer.SetStyleBinding(kind, binding with { Id = id });
        foreach (var layer in released) layer.Clipped = false;
        var parents = roots.Select(layer => document.ParentOf(layer.Id)).OfType<Layer>().Distinct().ToArray();
        foreach (var layer in roots)
        {
            layer.Clipped = clipping[layer];
            if (document.ParentOf(layer.Id)?.AutoLayout != null) layer.AutoLayoutItem = null;
            target.Layers.Add(layer);
        }
        foreach (var layer in roots)
        {
            var siblings = document.SiblingsOf(layer.Id)!;
            siblings.Remove(layer);
            if (siblings.Count > 0 && siblings[0].Clipped) siblings[0].Clipped = false;
        }
        foreach (var parent in parents) ReflowLayoutParents(parent);
        document.SetActive(null);
        ArtboardPixelsChanged();
        if (dx != 0 || dy != 0) TranslateRoots(roots, dx, dy, target);
        target.SetActive(roots[^1].Id);
        foreach (var root in roots)
            if (target.SelectedLayerIds.Add(root.Id)) target.SelectionOrder.Add(root.Id);
        var emptySource = EmptyWorkspace ? ActiveArtboard : null;
        ActiveArtboard = next with { Contents = target };
        project.ArtboardItems[index] = ActiveArtboard;
        document = target;
        if (emptySource != null) project.ArtboardItems.Remove(emptySource);
        ResetArtboardTargets();
    }

    public void DeleteArtboard()
    {
        if (ActiveArtboard is not { IsPasteboard: false } before || Artboards.Count <= 1) return;
        Apply("Delete Artboard", () =>
        {
            var items = project!.ArtboardItems;
            var index = items.FindIndex(item => item.Id == before.Id);
            items.RemoveAt(index);
            index = Math.Min(index, items.Count - 1);
            if (items[index].IsPasteboard) index = items.FindLastIndex(b => !b.IsPasteboard);
            var next = items[index];
            ActiveArtboard = CloneArtboardContents(next);
            items[index] = ActiveArtboard;
            document = ActiveArtboard.Contents;
            ResetArtboardTargets();
        });
        FinishArtboardChange(before);
    }

    private void FinishArtboardChange(Artboard? before)
    {
        NotifyArtboardChange(before);
        InvalidateArtboardView();
        LayersChanged?.Invoke();
        SelectionChanged?.Invoke();
        ChannelsChanged?.Invoke();
        PromptRegionsChanged?.Invoke();
    }

    private void NotifyArtboardChange(Artboard? before, bool layoutChanged = true)
    {
        inactiveRasters = null;
        ArtboardRevision++;
        if (layoutChanged) ArtboardLayoutChanged();
        ArtboardsChanged?.Invoke(new((ActiveArtboard?.X ?? 0) - (before?.X ?? 0),
            (ActiveArtboard?.Y ?? 0) - (before?.Y ?? 0)));
    }

    private void ResetArtboardTargets()
    {
        composite = null;
        cloneSource = cloneOffset = lastStrokeEnd = null;
        editingMask = editingSmartFilterMask = false;
        SoloLayerId = comparisonGroup = null;
        ResetChannelTarget();
        DiscardPreparedBrushDab();
    }

    internal static string ValidateArtboardName(string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > Artboard.MaxNameLength) throw new ArgumentException("Enter an artboard name between 1 and 200 characters.");
        return name;
    }

    internal static void ValidateArtboardBounds(SKRectI bounds, ColorDepth depth)
    {
        if (bounds.Left is < -Artboard.MaxPosition or > Artboard.MaxPosition ||
            bounds.Top is < -Artboard.MaxPosition or > Artboard.MaxPosition)
            throw new ArgumentException("The artboard position is outside the supported range.");
        ValidateCanvasDepth(bounds.Width, bounds.Height, depth);
    }
}
