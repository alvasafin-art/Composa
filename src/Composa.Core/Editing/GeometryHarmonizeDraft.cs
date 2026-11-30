using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Editing;

/// <summary>Retains the original object and two generated, independent shadow layers.</summary>
public sealed class GeometryHarmonizeDraft
{
    private readonly Document source;
    private readonly int revision;
    private readonly SKRectI subjectBounds;
    private readonly SKBitmap silhouette;
    private readonly Guid subject;
    public EditorSession Parent { get; }
    public Guid Subject => subject;
    public GeometryHarmonizeSettings Settings { get; private set; }
    public bool Current => revision == Parent.Revision;
    public Document Source => source;
    public bool Changed => Source.Find(subject)?.GeometryHarmonize != Settings;

    public GeometryHarmonizeDraft(EditorSession parent, Layer caster, Layer receiver)
    {
        Parent = parent;
        revision = parent.Revision;
        source = SceneCameraPlan.World(parent.Document);
        subject = caster.Id;
        subjectBounds = Geometry.Intersect(Geometry.RoundOut(caster.VisibleBounds), source.Bounds);
        if (subjectBounds.IsEmpty) throw new InvalidOperationException("The object has no visible pixels on the canvas.");
        using var color = DocumentRenderer.RenderLayers(source, [caster], subjectBounds);
        silhouette = Pixels.NewMask(color.Width, color.Height);
        using (var canvas = new SKCanvas(silhouette)) canvas.DrawImage(Pixels.ImageOf(color), 0, 0);
        var alpha = Pixels.ContentBounds(silhouette);
        if (alpha.IsEmpty) throw new InvalidOperationException("The object has no visible pixels on the canvas.");
        var bottom = subjectBounds.Top + alpha.Bottom;
        var a = new SKPoint(subjectBounds.Left + alpha.Left + alpha.Width * .25f, bottom);
        var b = new SKPoint(subjectBounds.Left + alpha.Left + alpha.Width * .75f, bottom);
        var w = source.Width;
        var h = source.Height;
        var quad = MockupQuad.FromCorners([new(.25f * w, Math.Max(.02f * h, bottom - .28f * h)),
            new(.76f * w, Math.Max(.02f * h, bottom - .27f * h)), new(w, Math.Max(h, bottom + 20)), new(0, Math.Max(h, bottom + 20))]);
        Settings = caster.GeometryHarmonize is { IsValid: true } saved ? saved
            : new(receiver.Id, quad, a, b, new(a.X - .16f * w, a.Y - .12f * h), .28f,
                new(.54f, 6, 0xff241d19), new(.42f, 12, 0xff352f31));
    }

    public static bool CanStart(EditorSession? owner) => owner?.ActiveLayer is { } caster && CanCast(caster) &&
        Receiver(owner.Document, caster) != null;

    public static bool CanCast(Layer layer) => layer.Visible && !layer.Clipped && layer.Pixels != null && layer.ShadowOwner == null;

    public static Layer? Receiver(Document document, Layer caster)
    {
        if (caster.GeometryHarmonize is { } existing && document.Find(existing.Receiver) is { } stored &&
            SmartMockupDraft.CanReceive(stored) && !stored.Clipped && document.IsEffectivelyVisible(stored)) return stored;
        var siblings = document.SiblingsOf(caster.Id);
        return siblings?.TakeWhile(item => item.Id != caster.Id)
            .LastOrDefault(layer => layer.Visible && !layer.Clipped && layer.ShadowOwner == null && SmartMockupDraft.CanReceive(layer));
    }

    public void Set(GeometryHarmonizeSettings settings)
    {
        if (settings.IsValid && source.Find(settings.Receiver) != null) Settings = settings.Validated();
    }

    public SceneDepthInput CaptureReceiver()
    {
        var layer = source.Find(Settings.Receiver)!;
        return new SceneDepthInput(layer.Pixels, null, layer.Matrix, layer.Pixels!.Width, layer.Pixels.Height,
            source.Width, source.Height, layer.Id, revision);
    }

    public bool SuggestSurface(SceneDepthInput input, MoGeMap map, SKPoint point)
    {
        if (!Current || input.Source != Settings.Receiver || !input.ToDocument.TryInvert(out var inverse)) return false;
        var pixel = inverse.MapPoint(point);
        var corners = map.Suggest(new(pixel.X / input.SourceWidth, pixel.Y / input.SourceHeight));
        if (corners == null) return false;
        var plane = MockupQuad.FromCorners(corners.Select(p =>
            input.ToDocument.MapPoint(p.X * input.SourceWidth, p.Y * input.SourceHeight)).ToArray());
        if (!plane.IsValid) return false;
        Set(Settings with { Plane = plane });
        return true;
    }

    public Document Preview(GeometryHarmonizeSettings state, int edge, CancellationToken token = default)
    {
        var result = source.Clone();
        var siblings = result.SiblingsOf(subject)!;
        siblings.RemoveAll(layer => layer.ShadowOwner == subject);
        var caster = result.Find(subject)!;
        var shadows = GeometryShadows.Render(result, silhouette, subjectBounds, state, edge, token);
        Insert(result, shadows, state);
        result.SetActive(caster.Id);
        return result;
    }

    public Document Before()
    {
        var result = source.Clone();
        result.SiblingsOf(subject)!.RemoveAll(layer => layer.ShadowOwner == subject);
        return result;
    }

    private void Insert(Document document, (Layer? Contact, Layer? Cast) shadows, GeometryHarmonizeSettings state)
    {
        var siblings = document.SiblingsOf(subject)!;
        var caster = document.Find(subject)!;
        var index = siblings.IndexOf(caster);
        foreach (var layer in new[] { shadows.Cast, shadows.Contact })
        {
            if (layer == null) continue;
            layer.ShadowOwner = subject;
            siblings.Insert(index++, layer);
        }
        caster.GeometryHarmonize = state;
    }

    public bool Apply(GeometryHarmonizeSettings state, (Layer? Contact, Layer? Cast) result)
    {
        if (!Current || !state.IsValid) return false;
        var check = Parent.Document.Clone();
        check.SiblingsOf(subject)!.RemoveAll(layer => layer.ShadowOwner == subject);
        Insert(check, result, state);
        if (check.RasterPixels() > DocumentLimits.DocumentPixelBudget)
            throw new InvalidOperationException("The shadows would exceed the project pixel budget.");
        Parent.Apply("Geometric Harmonize", () =>
        {
            var doc = Parent.Document;
            doc.SiblingsOf(subject)!.RemoveAll(layer => layer.ShadowOwner == subject);
            Insert(doc, result, state);
        });
        Parent.InvalidateAll();
        Parent.NotifyLayersChanged();
        return true;
    }

    public (Layer? Contact, Layer? Cast) RenderFinal(GeometryHarmonizeSettings state, CancellationToken token = default) =>
        GeometryShadows.Render(source, silhouette, subjectBounds, state, DocumentLimits.MaxSide, token);
}
