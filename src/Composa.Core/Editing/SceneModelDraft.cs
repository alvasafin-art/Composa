using System.Numerics;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Editing;

public sealed class SceneModelDraft
{
    private readonly Document reference;
    private readonly Layer? original;
    private readonly Guid layerId;
    private readonly int revision;
    private readonly string name;
    public EditorSession Parent { get; }
    public SceneModelAsset Asset { get; }
    public SceneModelControls Controls { get; private set; }
    public MoGeMap? Map { get; private set; }
    public bool IsCurrent => Parent.Revision == revision;
    public bool Ready => IsCurrent && Map != null;
    public bool HasChanges => original?.SceneModel?.Controls != Controls || original?.SceneModel?.Map != Map;
    public Document Reference => reference;

    public SceneModelDraft(EditorSession parent, SceneModelAsset asset, string name, Layer? original = null)
    {
        Parent = parent;
        Asset = asset;
        this.original = original;
        this.name = name;
        layerId = original?.Id ?? Guid.NewGuid();
        revision = parent.Revision;
        reference = SceneCameraPlan.World(parent.Document);
        var model = original?.SceneModel;
        Map = model?.Map ?? parent.Document.SceneCamera?.Map;
        Controls = model?.Controls ?? new();
        if (model == null && Map != null) MarkFloor(Controls.Position);
    }

    public SceneDepthInput Capture()
    {
        if (!IsCurrent) throw new InvalidOperationException("The document changed. Reopen the model editor.");
        var background = reference.Clone();
        foreach (var layer in background.AllLayers())
            if (layer.SceneModel != null || layer.SceneDepth != null) layer.Visible = false;
        return new(null, background, SKMatrix.Identity, background.Width, background.Height, background.Width, background.Height, null, revision);
    }

    public bool Adopt(SceneDepthInput input, MoGeMap map)
    {
        if (!IsCurrent || input.Revision != revision) return false;
        Map = map;
        if (Controls.FloorDepth <= 0) MarkFloor(Controls.Position);
        return true;
    }

    public void Set(SceneModelControls next) => Controls = next.Validated();

    public void MarkFloor(SKPoint normalized)
    {
        if (Map is not { } map) return;
        var depth = SceneCameraProjection.SampleDepth(map, normalized.X, normalized.Y, nearestValid: true);
        if (depth <= 0) return;
        var x = Math.Clamp((int)(normalized.X * map.Width), 0, map.Width - 1);
        var y = Math.Clamp((int)(normalized.Y * map.Height), 0, map.Height - 1);
        var up = Vector3.Zero;
        for (var yy = Math.Max(0, y - 2); yy <= Math.Min(map.Height - 1, y + 2); yy++)
            for (var xx = Math.Max(0, x - 2); xx <= Math.Min(map.Width - 1, x + 2); xx++)
            {
                var index = yy * map.Width + xx;
                if (MathF.Abs(map.Depth[index] - depth) > depth * .10f) continue;
                var p = index * 3;
                up += new Vector3(map.Normal[p], map.Normal[p + 1], map.Normal[p + 2]);
            }
        Set(Controls with
        {
            Position = normalized,
            FloorPoint = normalized,
            FloorDepth = depth,
            FloorNormalX = up.X,
            FloorNormalY = up.Y,
            FloorNormalZ = up.Z
        });
    }

    public Layer Bake(SceneModelControls state, int longest, bool interactive, CancellationToken cancellation = default)
    {
        if (Map == null) throw new InvalidOperationException("Analyze the scene before placing the GLB.");
        var effect = new SceneModelEffect(Asset, state, Map, reference.Width, reference.Height);
        var scale = Math.Min(1f, longest / (float)Math.Max(reference.Width, reference.Height));
        var width = Math.Max(1, (int)MathF.Round(reference.Width * scale));
        var height = Math.Max(1, (int)MathF.Round(reference.Height * scale));
        var result = SceneModelRenderer.Render(effect, reference, width, height, interactive, cancellation: cancellation);
        var layer = original?.Clone() ?? new Layer { Id = layerId, Kind = LayerKind.Raster, Name = name };
        layer.Pixels = result.Pixels;
        var crop = result.Bounds;
        layer.Transform = new LayerTransform { X = crop.Left / scale, Y = crop.Top / scale, Width = crop.Width / scale, Height = crop.Height / scale };
        layer.SceneModel = effect;
        return layer;
    }

    public Document Preview(Layer? layer)
    {
        var view = reference.Clone();
        if (layer != null) Insert(view, layer);
        else view.SiblingsOf(layerId)?.RemoveAll(item => item.Id == layerId);
        return view;
    }

    private void Insert(Document doc, Layer layer)
    {
        if (doc.SiblingsOf(layerId) is { } siblings)
            siblings[siblings.FindIndex(item => item.Id == layerId)] = layer;
        else
        {
            var suffix = SceneCameraPlan.OverlayLayers(doc);
            doc.Layers.Insert(doc.Layers.Count - suffix.Length, layer);
        }
        doc.SetActive(layer.Id);
    }

    public bool Apply(Layer baked)
    {
        if (!Ready || baked.SceneModel?.Controls != Controls) return false;
        var candidate = Parent.Document.Clone();
        Insert(candidate, baked);
        if (candidate.RasterPixels() > DocumentLimits.DocumentPixelBudget)
            throw new InvalidOperationException("The projected GLB exceeds the document pixel budget.");
        Parent.Apply("Place 3D Model", () => Insert(Parent.Document, baked));
        Parent.InvalidateAll();
        Parent.NotifyLayersChanged();
        return true;
    }
}
