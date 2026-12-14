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

    // Artboards other than the active one are borrowed by snapshots. They become a
    // new editable copy when selected, so a brush edit clones only its own content.
    public Document CaptureProject()
    {
        if (project == null) return document.Clone();
        var snapshot = new Document(1, 1) { ActiveArtboardId = ActiveArtboard!.Id };
        foreach (var artboard in project.ArtboardItems)
            snapshot.ArtboardItems.Add(artboard.Id == ActiveArtboard.Id
                ? artboard with { Contents = document.Clone() } : artboard);
        return snapshot;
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
        project.ArtboardItems.AddRange(state.Artboards);
        var index = project.ArtboardItems.FindIndex(item => item.Id == state.ActiveArtboardId);
        index = Math.Max(0, index);
        var selected = project.ArtboardItems[index];
        ActiveArtboard = selected with { Contents = selected.Contents.Clone() };
        project.ArtboardItems[index] = ActiveArtboard;
        return ActiveArtboard.Contents;
    }

    public void ConvertToArtboards(string name)
    {
        if (project != null) return;
        Apply("Convert to Artboard", () => StartArtboards(name));
        NotifyArtboardChange(null);
        LayersChanged?.Invoke();
    }

    private void StartArtboards(string name)
    {
        ActiveArtboard = new Artboard(Guid.NewGuid(), ValidateArtboardName(name), 0, 0, document);
        project = new Document(1, 1);
        project.ArtboardItems.Add(ActiveArtboard);
    }

    public bool SelectArtboard(Guid id)
    {
        if (project == null || IsInTransaction || id == ActiveArtboard?.Id) return false;
        var index = project.ArtboardItems.FindIndex(artboard => artboard.Id == id);
        if (index < 0) return false;
        FinishInteraction();
        var before = ActiveArtboard;
        var selected = project.ArtboardItems[index];
        ActiveArtboard = selected with { Contents = selected.Contents.Clone() };
        project.ArtboardItems[index] = ActiveArtboard;
        document = ActiveArtboard.Contents;
        ResetArtboardTargets();
        Revision++;
        NotifyArtboardChange(before);
        InvalidateAll();
        LayersChanged?.Invoke();
        SelectionChanged?.Invoke();
        ChannelsChanged?.Invoke();
        PromptRegionsChanged?.Invoke();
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

    public void SetArtboard(string name, SKRectI bounds, SKColor? background = null)
    {
        if (ActiveArtboard is not { } before) return;
        name = ValidateArtboardName(name);
        ValidateArtboardBounds(bounds, document.WorkingDepth);
        if (before.Bounds == bounds && name == before.Name && before.Background == background) return;
        RunTransaction("Artboard Properties", _ =>
        {
            Crop(SKRectI.Create(bounds.Width, bounds.Height), "Resize Artboard");
            var backgroundLayer = before.BackgroundLayerId is { } id ? document.Find(id) : null;
            if (background != before.Background)
            {
                if (backgroundLayer != null) document.SiblingsOf(backgroundLayer.Id)!.Remove(backgroundLayer);
                backgroundLayer = null;
                if (background is { } color && color.Alpha != 0)
                {
                    var pixel = Pixels.NewLayerColor(1, 1, document.Depth, document.Profile);
                    pixel.Erase(color);
                    backgroundLayer = Layer.Raster("Background", pixel);
                    backgroundLayer.Locks = LayerLocks.All;
                    document.Layers.Insert(0, backgroundLayer);
                }
            }
            if (backgroundLayer != null)
                backgroundLayer.Transform = LayerTransform.Identity(1, 1) with { Width = bounds.Width, Height = bounds.Height };
            if (document.ActiveLayerId is { } active && document.Find(active) == null) document.SetActive(null);
            ActiveArtboard = before with { Name = name, X = bounds.Left, Y = bounds.Top, BackgroundLayerId = backgroundLayer?.Id };
            project!.ArtboardItems[project.ArtboardItems.FindIndex(board => board.Id == before.Id)] = ActiveArtboard;
        });
        FinishArtboardChange(before);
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
        Apply("Move Layers to Artboard", () =>
        {
            var next = project.ArtboardItems[index];
            var target = next.Contents.Clone();
            foreach (var definition in document.Styles) target.Styles.TryAdd(definition.Key, definition.Value);
            var parents = roots.Select(layer => document.ParentOf(layer.Id)).OfType<Layer>().Distinct().ToArray();
            foreach (var layer in roots)
            {
                var siblings = document.SiblingsOf(layer.Id)!;
                var previousIndex = siblings.IndexOf(layer);
                var baseIndex = previousIndex - 1;
                while (baseIndex >= 0 && siblings[baseIndex].Clipped) baseIndex--;
                if (layer.Clipped && (baseIndex < 0 || !roots.Contains(siblings[baseIndex]))) layer.Clipped = false;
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
            target.SetActive(roots[^1].Id);
            ActiveArtboard = next with { Contents = target };
            project.ArtboardItems[index] = ActiveArtboard;
            document = target;
            ResetArtboardTargets();
        });
        FinishArtboardChange(before);
    }

    public void DeleteArtboard()
    {
        if (ActiveArtboard is not { } before || Artboards.Count <= 1) return;
        Apply("Delete Artboard", () =>
        {
            var items = project!.ArtboardItems;
            var index = items.FindIndex(item => item.Id == before.Id);
            items.RemoveAt(index);
            index = Math.Min(index, items.Count - 1);
            var next = items[index];
            ActiveArtboard = next with { Contents = next.Contents.Clone() };
            items[index] = ActiveArtboard;
            document = ActiveArtboard.Contents;
            ResetArtboardTargets();
        });
        FinishArtboardChange(before);
    }

    private void FinishArtboardChange(Artboard? before)
    {
        NotifyArtboardChange(before);
        InvalidateAll();
        LayersChanged?.Invoke();
        SelectionChanged?.Invoke();
        ChannelsChanged?.Invoke();
        PromptRegionsChanged?.Invoke();
    }

    private void NotifyArtboardChange(Artboard? before)
    {
        ArtboardRevision++;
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
