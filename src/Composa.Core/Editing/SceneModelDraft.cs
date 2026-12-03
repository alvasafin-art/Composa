using System.Numerics;
using Composa.ColorManagement;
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

    // Reused within one draft revision. The worker is the sole user of this cache.
    public sealed class GestureComposite(SceneModelDraft draft, int edge) : IDisposable
    {
        private readonly float scale = Math.Min(1f, edge / (float)Math.Max(draft.reference.Width, draft.reference.Height));
        private SKBitmap? backdrop;
        private RgbProfile? backdropProfile;

        public void Warm(Layer layer, RgbProfile display)
        {
            if (backdrop != null && display.Equals(backdropProfile)) return;
            var frame = draft.Preview(layer);
            if (CanPatch(frame, layer)) CacheBackdrop(layer, display);
        }

        private void CacheBackdrop(Layer layer, RgbProfile display)
        {
            // Keep the node in the stack. Removing it could rebind clipped
            // followers to an unrelated layer.
            var hidden = layer.Clone();
            hidden.Visible = false;
            var frame = draft.Preview(hidden);
            var replacement = RenderFull(frame, new RenderView(scale, SKPoint.Empty), display);
            backdrop?.Dispose();
            backdrop = replacement;
            backdropProfile = display;
        }

        public SKBitmap Render(Layer layer, RgbProfile display)
        {
            var frame = draft.Preview(layer);
            var view = new RenderView(scale, SKPoint.Empty);
            if (!CanPatch(frame, layer)) return RenderFull(frame, view, display);
            if (backdrop == null || !display.Equals(backdropProfile)) CacheBackdrop(layer, display);

            var image = Pixels.Clone(backdrop!);
            try
            {
                if (layer.Visible && layer.Opacity > 0)
                    DocumentRenderer.RenderLocalPatches(frame, image, Damage(layer, image.Info.Rect), view);
                return image;
            }
            catch { image.Dispose(); throw; }
        }

        private List<SKRectI> Damage(Layer layer, SKRectI canvas)
        {
            // A perspective shadow can span most of the frame even though the
            // depth test left little visible ink. Use actual premultiplied alpha.
            const int block = 24;
            var bitmap = layer.Pixels!;
            var pixels = new PixelBuffer(bitmap);
            var cols = (canvas.Width + block - 1) / block;
            var rows = (canvas.Height + block - 1) / block;
            var dirty = new bool[cols * rows];
            var mapping = layer.Matrix.PostConcat(SKMatrix.CreateScale(scale, scale));
            for (var y = 0; y < bitmap.Height; y += block)
            for (var x = 0; x < bitmap.Width; x += block)
            {
                var right = Math.Min(x + block, bitmap.Width);
                var bottom = Math.Min(y + block, bitmap.Height);
                int minX = right, minY = bottom, maxX = x, maxY = y;
                for (var py = y; py < bottom; py++)
                for (var px = x; px < right; px++)
                {
                    if (pixels.Read(px, py).A <= 0) continue;
                    minX = Math.Min(minX, px);
                    minY = Math.Min(minY, py);
                    maxX = Math.Max(maxX, px + 1);
                    maxY = Math.Max(maxY, py + 1);
                }
                if (maxX <= minX) continue;
                var bounds = mapping.MapRect(new SKRect(minX, minY, maxX, maxY));
                bounds.Inflate(Tile.SamplingFringe, Tile.SamplingFringe);
                var area = Geometry.Intersect(Geometry.RoundOut(bounds), canvas);
                if (area.IsEmpty) continue;
                for (var row = area.Top / block; row <= (area.Bottom - 1) / block; row++)
                for (var col = area.Left / block; col <= (area.Right - 1) / block; col++)
                    dirty[row * cols + col] = true;
            }

            var patches = new List<SKRectI>();
            for (var row = 0; row < rows; row++)
            for (var col = 0; col < cols;)
            {
                if (!dirty[row * cols + col]) { col++; continue; }
                var first = col++;
                while (col < cols && dirty[row * cols + col]) col++;
                patches.Add(new(first * block, row * block, Math.Min(canvas.Right, col * block),
                    Math.Min(canvas.Bottom, (row + 1) * block)));
            }
            return patches;
        }

        private static bool CanPatch(Document frame, Layer layer) =>
            frame.Layers.Contains(layer) && layer is { Kind: LayerKind.Raster, HasWarp: false, HasSmartFilterMask: false,
                LayoutFrame: null, Clipped: false, Effects: null, Pixels: not null } &&
            DocumentRenderer.SamplingMargin(frame) == 0;

        private SKBitmap RenderFull(Document frame, RenderView view, RgbProfile display)
        {
            var width = Math.Max(1, (int)MathF.Round(frame.Width * scale));
            var height = Math.Max(1, (int)MathF.Round(frame.Height * scale));
            var image = Pixels.NewWorkingColor(width, height, ColorDepth.Eight, display);
            try
            {
                DocumentRenderer.Render(frame, image, image.Info.Rect, view);
                return image;
            }
            catch { image.Dispose(); throw; }
        }

        public void Dispose()
        {
            backdrop?.Dispose();
            backdrop = null;
        }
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
