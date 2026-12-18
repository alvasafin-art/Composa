using SkiaSharp;
using Composa.ColorManagement;

namespace Composa.Model;

/// <summary>The canvas, its layer tree and the current selection.</summary>
public sealed class Document
{
    public const int MaxSide = DocumentLimits.MaxSide;

    public int Width { get; set; }
    public int Height { get; set; }
    public double Resolution { get; set; } = 72;
    public ColorDepth Depth { get; set; } = ColorDepth.Eight;
    public ColorDepth WorkingDepth => Depth;
    public RgbProfile Profile { get; set; } = RgbProfile.Srgb;
    public CanvasColorMode ColorMode { get; set; }
    public CanvasLayout Layout { get; set; } = CanvasLayout.Empty;
    public Dictionary<Guid, LayerStyleDefinition> Styles { get; init; } = [];
    /// <summary>Root layers, bottom to top.</summary>
    public List<Layer> Layers { get; init; } = [];
    private List<Artboard>? artboardItems;
    internal List<Artboard> ArtboardItems => artboardItems ??= [];
    internal IReadOnlyList<Artboard> Surfaces => artboardItems ?? (IReadOnlyList<Artboard>)Array.Empty<Artboard>();
    public IReadOnlyList<Artboard> Artboards => artboardItems == null || !artboardItems.Exists(b => b.IsPasteboard)
        ? Surfaces : artboardItems.FindAll(b => !b.IsPasteboard);
    public Guid? ActiveArtboardId { get; internal set; }
    public Guid? ActiveLayerId { get; set; }
    public HashSet<Guid> SelectedLayerIds { get; init; } = [];
    /// <summary>The first object selected, retained while extending the selection.</summary>
    public Guid? SelectionAnchorId { get; set; }
    /// <summary>Click order for selected objects, independent of their layer-stack order.</summary>
    public List<Guid> SelectionOrder { get; init; } = [];
    /// <summary>Alpha8 selection coverage at document size, or null when nothing is selected.</summary>
    public SKBitmap? Selection { get; set; }
    public Dictionary<string, SKBitmap> AlphaChannels { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>User-placed alignment lines. Saved with the project; undo covers them.</summary>
    public List<PromptRegion> PromptRegions { get; } = [];
    public int NextRegionNumber()
    {
        // Never silently redirect a deleted source's destinations to a new box.
        var reserved = PromptRegions.Select(r => r.Number).ToHashSet();
        foreach (var region in PromptRegions)
            if (region.Flux is { Role: FluxRegionRole.Move } move) reserved.Add(move.SourceNumber);
        return Enumerable.Range(1, reserved.Count + 1).First(n => !reserved.Contains(n));
    }
    public List<Guide> Guides { get; init; } = [];

    public SceneCameraEffect? SceneCamera { get; set; }
    internal bool CameraCpuSurface { get; set; }

    public Document(int width, int height)
    {
        Width = Math.Clamp(width, 1, MaxSide);
        Height = Math.Clamp(height, 1, MaxSide);
    }

    public SKRectI Bounds => new(0, 0, Width, Height);

    /// <summary>Distinct raster memory in four-byte pixel units, counted against the import budget; float channels cost four units per pixel.</summary>
    public long RasterPixels()
    {
        var bitmaps = new HashSet<SKBitmap>(ReferenceEqualityComparer.Instance);
        CollectBitmaps(bitmaps, new(), includeSelection: false);
        return bitmaps.Sum(bitmap => ((long)bitmap.ByteCount + 3) / 4);
    }
    public Layer? ActiveLayer => ActiveLayerId is { } id ? Find(id) : null;

    public Document Clone()
    {
        var copy = new Document(Width, Height)
        {
            Resolution = Resolution, Depth = Depth, Profile = Profile, ColorMode = ColorMode, Layout = Layout,
            ActiveLayerId = ActiveLayerId, SelectionAnchorId = SelectionAnchorId, Selection = Selection, SceneCamera = SceneCamera,
            CameraCpuSurface = CameraCpuSurface
        };
        foreach (var layer in Layers) copy.Layers.Add(layer.Clone());
        foreach (var id in SelectedLayerIds) copy.SelectedLayerIds.Add(id);
        copy.SelectionOrder.AddRange(SelectionOrder);
        copy.Guides.AddRange(Guides);
        copy.PromptRegions.AddRange(PromptRegions);
        foreach (var pair in Styles) copy.Styles.Add(pair.Key, pair.Value);
        foreach (var pair in AlphaChannels) copy.AlphaChannels.Add(pair.Key, pair.Value);
        copy.ActiveArtboardId = ActiveArtboardId;
        if (artboardItems != null)
            foreach (var artboard in artboardItems)
                copy.ArtboardItems.Add(artboard with { Contents = artboard.Contents.Clone() });
        return copy;
    }

    /// <summary>Every layer, depth first, bottom to top.</summary>
    public IEnumerable<Layer> AllLayers() => Flatten(Layers);

    public static IEnumerable<Layer> Flatten(IEnumerable<Layer> layers)
    {
        foreach (var layer in layers)
        {
            if (layer.Children.Count != 0)
                foreach (var child in Flatten(layer.Children)) yield return child;
            yield return layer;
        }
    }

    public Layer? Find(Guid id) => FindIn(Layers, id);

    private static Layer? FindIn(List<Layer> layers, Guid id)
    {
        foreach (var layer in layers)
        {
            if (layer.Children.Count != 0 && FindIn(layer.Children, id) is {} child) return child;
            if (layer.Id == id) return layer;
        }
        return null;
    }

    public Layer? ParentOf(Guid id) => FindParentIn(Layers, id);

    private static Layer? FindParentIn(List<Layer> layers, Guid id)
    {
        foreach (var layer in layers)
        {
            if (layer.Children.Count == 0) continue;
            if (FindParentIn(layer.Children, id) is {} parent) return parent;
            foreach (var child in layer.Children)
                if (child.Id == id) return layer;
        }
        return null;
    }

    /// <summary>The list that directly holds the layer: a group's children or the root.</summary>
    public List<Layer>? SiblingsOf(Guid id)
    {
        if (Layers.Any(l => l.Id == id)) return Layers;
        return ParentOf(id)?.Children;
    }

    public bool IsEffectivelyVisible(Layer layer)
    {
        if (!layer.Visible) return false;
        for (var parent = ParentOf(layer.Id); parent != null; parent = ParentOf(parent.Id))
            if (!parent.Visible) return false;
        return true;
    }

    public void SetActive(Guid? id)
    {
        ActiveLayerId = id;
        SelectionAnchorId = id;
        SelectedLayerIds.Clear();
        SelectionOrder.Clear();
        if (id is { } value) SelectedLayerIds.Add(value);
        if (id is { } selected) SelectionOrder.Add(selected);
    }

    internal static int SubtreeHeight(Layer layer) =>
        layer.Children.Count == 0 ? 0 : 1 + layer.Children.Max(SubtreeHeight);

    /// <summary>Inserts above the active layer (inside its group), or on top when there is none.</summary>
    public void InsertAboveActive(Layer layer) => InsertAboveActive(layer, SubtreeHeight(layer));

    internal void InsertAboveActive(Layer layer, int height)
    {
        var active = ActiveLayer;
        var inside = active is { IsGroup: true, Collapsed: false };
        if (inside || height > 0)
        {
            int depth = 0;
            for (var parent = active == null ? null : ParentOf(active.Id); parent != null; parent = ParentOf(parent.Id))
                depth++;
            if (depth + height > IO.ProjectFile.MaxLayerDepth)
                throw new InvalidOperationException($"Groups can be nested at most {IO.ProjectFile.MaxLayerDepth} levels.");
            // A group on the last permissible level can only have siblings.
            if (depth + height == IO.ProjectFile.MaxLayerDepth) inside = false;
        }
        if (active != null)
        {
            if (inside) active.Children.Add(layer);
            else
            {
                var siblings = SiblingsOf(active.Id)!;
                siblings.Insert(siblings.IndexOf(active) + 1, layer);
            }
        }
        else Layers.Add(layer);
        SetActive(layer.Id);
    }

    public string UniqueName(string stem)
    {
        var names = AllLayers().Select(l => l.Name).ToHashSet();
        for (var i = 1; ; i++)
        {
            var candidate = $"{stem} {i}";
            if (!names.Contains(candidate)) return candidate;
        }
    }

    /// <summary>Approximate bytes held by distinct bitmaps, for budgeting history.</summary>
    public void CollectBitmaps(HashSet<SKBitmap> into)
        => CollectBitmaps(into, new(), includeSelection: true);

    internal void CollectBitmaps(HashSet<SKBitmap> into, HashSet<SmartObjectSource> visited, bool includeSelection, Layer? replacingRaster = null, string? replacingChannel = null)
    {
        foreach (var layer in AllLayers())
        {
            if (layer != replacingRaster)
            {
                if (layer.Pixels != null) into.Add(layer.Pixels);
                if (layer.FilterSource != null) into.Add(layer.FilterSource);
                if (layer.Mask != null) into.Add(layer.Mask);
            }
            if (layer.SmartFilterMask != null) into.Add(layer.SmartFilterMask);
            if (layer.SceneDepth?.Brush is { } depthBrush) into.Add(depthBrush);
            if (layer.SceneDepth?.Controls is { } lights)
                foreach (var light in lights.AdditionalLights) if (light.Mask != null) into.Add(light.Mask);
            layer.SmartObject?.CollectBitmaps(into, visited);
            if (layer.SceneModel is { } model) foreach (var texture in model.Asset.Bitmaps) into.Add(texture);
        }
        if (artboardItems != null)
            foreach (var artboard in artboardItems)
                artboard.Contents.CollectBitmaps(into, visited, includeSelection, replacingRaster);
        if (SceneCamera?.SubjectSelection is { } cameraMask) into.Add(cameraMask);
        if (SceneCamera?.Fill is { } cameraFill) into.Add(cameraFill);
        if (includeSelection && Selection != null) into.Add(Selection);
        foreach (var (name, channel) in AlphaChannels)
            if (!string.Equals(name, replacingChannel, StringComparison.OrdinalIgnoreCase)) into.Add(channel);
    }
}
