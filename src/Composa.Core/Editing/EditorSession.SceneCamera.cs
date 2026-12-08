using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Editing;

public sealed class SceneCameraDraft
{
    private readonly Document source;
    private readonly SceneCameraSettings initialSettings;
    private readonly SKBitmap? initialFill;
    public EditorSession Parent { get; }
    public int Revision { get; }
    public SceneCameraEffect? Initial { get; }
    public SceneCameraSettings Settings { get; private set; }
    public SKBitmap? Cutout { get; private set; }
    public SKBitmap? Fill { get; private set; }
    public MoGeMap? Map { get; private set; }
    public MoGeMap? BackgroundMap { get; private set; }
    public bool IsCurrent => Parent.Revision == Revision;
    public bool HasObject => Settings.SelectedPixels || Settings.SubjectLayer.HasValue;
    public bool HasSeparateBackdrop
    {
        get
        {
            if (Settings.SubjectLayer is not { } id) return false;
            var members = SceneCameraPlan.SubjectLayers(source, id);
            return source.Layers.Any(layer => layer.Visible && (layer.Pixels != null && layer.Text == null || layer.IsGroup) && !members.Contains(layer.Id));
        }
    }
    public bool Ready => Map != null && IsCurrent;
    public bool IsChanged => Initial?.Settings != Settings || Initial?.SubjectSelection != Cutout || Initial?.Fill != Fill ||
        Initial?.Map != Map || Initial?.BackgroundMap != BackgroundMap;

    public SceneCameraDraft(EditorSession parent)
    {
        Parent = parent;
        Revision = parent.Revision;
        Initial = parent.Document.SceneCamera;
        source = SceneCameraPlan.World(parent.Document);
        source.Layers.RemoveAll(layer => layer.IsCameraRestoration);
        if (Initial is { } original && original.Fits(parent.Document))
        {
            Settings = original.Settings;
            Map = original.Map;
            BackgroundMap = original.BackgroundMap;
            Cutout = original.SubjectSelection;
            Fill = original.Fill;
        }
        else
        {
            var selection = parent.Selection;
            var saved = Initial?.Settings ?? new SceneCameraSettings();
            var subject = saved.SubjectLayer is { } layer && source.Layers.Any(candidate => candidate.Id == layer) ? saved.SubjectLayer : null;
            Settings = saved with { SubjectLayer = selection == null ? subject : null, SelectedPixels = selection != null };
            Cutout = selection;
            Fill = Initial?.Fill;
        }
        initialSettings = Settings;
        initialFill = Fill;
    }

    public void Reset()
    {
        Settings = initialSettings with
        {
            Target = Settings.Target,
            SubjectLayer = Settings.SubjectLayer,
            SelectedPixels = Settings.SelectedPixels
        };
        Fill = initialFill;
    }

    public Document Source => source;
    public IReadOnlyList<Layer> CandidateLayers => source.Layers.Where(layer => layer.Visible && layer.SmartMockup == null && !layer.Clipped &&
        (layer.Pixels != null && layer.Text == null || layer.IsGroup)).ToArray();
    public bool CanUseSelection => Cutout != null || source.Selection != null;

    public void SetObject(Guid? layerId, bool currentSelection)
    {
        if (currentSelection && !CanUseSelection) throw new InvalidOperationException("Select the object before opening Change Viewpoint.");
        if (layerId.HasValue && CandidateLayers.All(layer => layer.Id != layerId)) throw new InvalidOperationException("Choose a visible root layer.");
        var old = Settings;
        Settings = Settings with { SubjectLayer = currentSelection ? null : layerId, SelectedPixels = currentSelection };
        if (currentSelection) Cutout ??= source.Selection;
        if (!HasObject && Settings.Target == SceneCameraTarget.Subject) Settings = Settings with { Target = SceneCameraTarget.Scene };
        if (old.SubjectLayer != Settings.SubjectLayer) BackgroundMap = null;
        if (HasObject && Settings.Subject.Anchor == new SKPoint(.5f, .5f))
        {
            var bounds = currentSelection ? Pixels.ContentBounds(Cutout!) : source.Find(layerId!.Value)!.Bounds;
            if (!bounds.IsEmpty)
                SetPose(SceneCameraTarget.Subject, Settings.Subject with
                {
                    Anchor = new(Math.Clamp(bounds.MidX / source.Width, 0, 1), Math.Clamp(bounds.MidY / source.Height, 0, 1))
                });
        }
    }

    public void Target(SceneCameraTarget target)
    {
        Settings = Settings with { Target = target };
    }

    public void SetPose(SceneCameraTarget target, SceneCameraPose pose) => Settings = Settings.With(target, pose);
    public void SetFill(SKBitmap? image) => Fill = image;
    public void SetFillPlacement(float x, float y, float scale) =>
        Settings = (Settings with { FillX = x, FillY = y, FillScale = scale }).Validated();

    public SceneDepthInput Input(bool separateBackdrop)
    {
        var snapshot = source.Clone();
        var overlays = SceneCameraPlan.OverlayLayers(snapshot).Select(layer => layer.Id).ToHashSet();
        if (separateBackdrop && Settings.SubjectLayer is { } id)
            overlays.UnionWith(SceneCameraPlan.SubjectLayers(snapshot, id));
        foreach (var layer in snapshot.AllLayers())
            if (layer.SceneDepth != null || overlays.Contains(layer.Id) || layer.SmartMockup != null || layer.SceneModel != null)
                layer.Visible = false;
        return new(null, snapshot, SKMatrix.Identity, source.Width, source.Height, source.Width, source.Height,
            separateBackdrop ? Settings.SubjectLayer : null, Revision);
    }

    public bool Adopt(MoGeMap common, MoGeMap? background, Guid? subject)
    {
        if (!IsCurrent || Settings.SubjectLayer != subject) return false;
        Map = common;
        BackgroundMap = background;
        return true;
    }

    public SceneCameraEffect Effect => Map is { } map
        ? new(Settings, map, source.Width, source.Height, Revision, Settings.SelectedPixels ? Cutout : null, Fill, BackgroundMap)
        : throw new InvalidOperationException("Analyze depth before applying the camera.");

    public bool Commit(SKBitmap? restored = null)
    {
        if (!Ready) return false;
        var effect = Effect;
        if (!IsChanged && restored == null) return true;
        var candidate = Parent.Document.Clone();
        candidate.SceneCamera = effect;
        if (restored != null && (restored.Width != source.Width || restored.Height != source.Height))
            throw new ArgumentException("The restored frame must match the document dimensions.", nameof(restored));
        var depth = restored == null ? ColorDepth.Eight : Pixels.DepthOf(restored);
        var restoredPixels = restored == null ? 0 : (long)restored.Width * restored.Height * (depth == ColorDepth.Sixteen ? 4 : 1);
        if (candidate.RasterPixels() + restoredPixels > DocumentLimits.DocumentPixelBudget)
            throw new InvalidOperationException("The camera selection, fill or restored frame would exceed the project pixel budget.");
        if (restored != null && (restored.ColorType is not (SKColorType.Rgba8888 or SKColorType.RgbaF32) || restored.AlphaType != SKAlphaType.Premul))
            restored = Pixels.ConvertWorking(restored, depth, Pixels.ProfileOf(restored));
        Parent.Apply(restored == null ? "Change Viewpoint" : "Restore Viewpoint with AI", () =>
        {
            var document = Parent.Document;
            document.SceneCamera = effect;
            foreach (var previous in document.Layers.Where(layer => layer.IsCameraRestoration))
                previous.Visible = false;
            if (restored == null) return;
            var layer = Layer.Raster("Restored Viewpoint", restored);
            layer.IsCameraRestoration = true;
            document.Layers.Add(layer);
            document.ActiveLayerId = layer.Id;
        });
        Parent.InvalidateAll();
        Parent.NotifyLayersChanged();
        return true;
    }
}
