using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    // These transparent surfaces are implementation details. Only pages are listed in Artboards and exported.
    public IEnumerable<Artboard> Pasteboards => project?.Surfaces.Where(b => b.IsPasteboard) ?? [];

    private static SKRectI ObjectFrame(IEnumerable<Layer> roots, bool effects)
    {
        var bounds = SKRectI.Empty;
        foreach (var layer in Document.Flatten(roots))
        {
            if (layer.Pixels == null && layer.LayoutFrame == null) continue;
            var box = effects ? layer.VisibleBounds : layer.ControlBounds;
            if (!box.IsEmpty) bounds = Geometry.Union(bounds, Geometry.RoundOut(box));
        }
        return bounds;
    }

    private bool FitsFrame(SKRectI bounds) => bounds.Left is >= -Artboard.MaxPosition and <= Artboard.MaxPosition &&
        bounds.Top is >= -Artboard.MaxPosition and <= Artboard.MaxPosition &&
        DocumentLimits.FitsSurface(bounds.Width, bounds.Height, document.WorkingDepth == ColorDepth.Sixteen ? 16 : 4);

    private bool Compatible(Artboard board) => board.Contents.Depth == document.Depth &&
        board.Contents.ColorMode == document.ColorMode && board.Contents.Profile.Equals(document.Profile);

    private static void TranslateRoots(IEnumerable<Layer> roots, int dx, int dy, Document target)
    {
        var shift = SKMatrix.CreateTranslation(dx, dy);
        foreach (var layer in Document.Flatten(roots))
        {
            layer.TranslateLayout(dx, dy);
            var mask = layer.MaskMatrix;
            if (layer.Pixels != null) layer.Transform = layer.Transform.Translated(dx, dy);
            else if (layer.Mask != null && layer.MaskTransform == null)
                layer.Mask = RemapDocumentMask(layer.Mask, target.Width, target.Height, shift, 255);
            if (layer.MaskTransform != null && (!layer.MaskLinked || layer.Pixels == null))
                layer.PlaceMask(mask.PostConcat(shift));
        }
    }

    private SKRectI WorldFrame(List<Layer> roots, bool effects)
    {
        var area = ObjectFrame(roots, effects);
        if (ActiveArtboard is { } board) area.Offset(board.X, board.Y);
        return area;
    }

    public bool CanMakeArtboardFromSelection
    {
        get
        {
            if (Artboards.Count >= Artboard.MaxCount || IsEditingText || IsEditingChannel || IsEditingMask) return false;
            var roots = SelectedRoots();
            return roots.Count != 0 && !roots.Any(PositionLocked) && FitsFrame(WorldFrame(roots, false));
        }
    }

    public void MakeArtboardFromSelection(string name)
    {
        if (!CanMakeArtboardFromSelection) return;
        var before = ActiveArtboard;
        var roots = SelectedRoots();
        var frame = WorldFrame(roots, false);
        var board = NewSurface(ValidateArtboardName(name), frame, false);
        Apply("Create Artboard from Selection", () =>
        {
            if (project == null) StartArtboards("Artboard 1");
            project!.ArtboardItems.Add(board);
            TransferRoots(roots, project!.ArtboardItems.Count - 1, (before?.X ?? 0) - board.X, (before?.Y ?? 0) - board.Y);
            document.SetActive(null);
        });
        FinishArtboardChange(before);
    }

    private Artboard NewSurface(string name, SKRectI frame, bool outside) =>
        new(Guid.NewGuid(), name, frame.Left, frame.Top, new Document(frame.Width, frame.Height)
        {
            Depth = document.Depth, Profile = document.Profile, ColorMode = document.ColorMode, Resolution = document.Resolution
        }) { IsPasteboard = outside };

    private static bool HasCanvasData(Document canvas) =>
        canvas.AlphaChannels.Count > 0 || canvas.Guides.Count > 0 || canvas.PromptRegions.Count > 0 ||
        canvas.SceneCamera != null || canvas.Selection != null || canvas.Layout != CanvasLayout.Empty;

    private bool EmptyWorkspace => ActiveArtboard is { IsPasteboard: true } && document.Layers.Count == 0 &&
        document.Styles.Count == 0 && !HasCanvasData(document);

    // Route each selected root independently. A bounding box around disjoint objects can
    // intersect a page even when neither object is on it. A group remains a single object.
    private void RouteCanvasObjects()
    {
        if (project == null || ActiveArtboard is not { } source || pendingBefore?.ActiveArtboardId != source.Id ||
            PendingCanvas is not { } previous || IsEditingMask || IsEditingChannel) return;
        if (EmptyWorkspace)
        {
            project!.ArtboardItems.Remove(source);
            var index = project!.ArtboardItems.FindIndex(b => !b.IsPasteboard);
            ActiveArtboard = CloneArtboardContents(project!.ArtboardItems[index]);
            project!.ArtboardItems[index] = ActiveArtboard;
            document = ActiveArtboard.Contents;
            ResetArtboardTargets();
            return;
        }
        var resized = !source.IsPasteboard && (document.Width != previous.Width || document.Height != previous.Height);
        var roots = resized ? document.Layers : SelectedRoots();
        var moves = new List<(Layer Root, Artboard? Target)>();
        foreach (var root in roots)
        {
            if (root.Id == source.BackgroundLayerId || PositionLocked(root)) continue;
            if (!resized && !Document.Flatten([root]).Any(l => l.Pixels != null &&
                (previous.Find(l.Id) is not { } old || old.Transform != l.Transform))) continue;
            var frame = WorldFrame([root], false);
            if (frame.IsEmpty || !source.IsPasteboard && source.Bounds.IntersectsWith(frame)) continue;
            var target = resized ? null : Artboards.LastOrDefault(b => b.Bounds.IntersectsWith(frame) && Compatible(b));
            moves.Add((root, target));
        }
        if (moves.Count == 0) return;
        var selected = document.ActiveLayerId;
        var groups = moves.GroupBy(m => m.Target).OrderBy(g => g.Key == null);
        foreach (var group in groups)
        {
            ActiveArtboard = source;
            document = source.Contents;
            RouteGroup(source, group.Select(m => m.Root).ToList(), group.Key);
        }
        if (resized)
        {
            ActiveArtboard = source;
            document = source.Contents;
            document.SetActive(selected is { } id && document.Find(id) != null ? id : null);
            ResetArtboardTargets();
        }
    }

    private void RouteGroup(Artboard source, List<Layer> roots, Artboard? destination)
    {
        var items = project!.ArtboardItems;
        if (destination == null)
        {
            var visible = Geometry.Union(WorldFrame(roots, false), WorldFrame(roots, true));
            if (source.IsPasteboard && source.Bounds.Contains(visible)) return;
            // Coalesce nearby objects. Distant items must not require a bitmap the size of the project.
            foreach (var surface in Pasteboards.OrderByDescending(b => b.Id == source.Id))
            {
                if (!Compatible(surface)) continue;
                var union = Geometry.Union(surface.Bounds, visible);
                if (!FitsFrame(union) || HasCanvasData(surface.Contents) && union != surface.Bounds) continue;
                if (surface.Bounds != union)
                {
                    var contents = surface.Id == source.Id ? document : surface.Contents.Clone();
                    contents.Width = union.Width;
                    contents.Height = union.Height;
                    TranslateRoots(contents.Layers, surface.X - union.Left, surface.Y - union.Top, contents);
                    var expanded = surface with { Contents = contents, X = union.Left, Y = union.Top };
                    items[items.IndexOf(surface)] = expanded;
                    if (surface.Id == source.Id)
                    {
                        ActiveArtboard = expanded;
                        composite = null;
                        ArtboardPixelsChanged();
                        return;
                    }
                    destination = expanded;
                }
                else destination = surface;
                break;
            }
            if (destination == null)
            {
                if (!FitsFrame(visible) || Pasteboards.Count() >= Artboard.MaxCount)
                    throw new InvalidOperationException("The object exceeds the workspace limits.");
                destination = NewSurface("Workspace", visible, true);
                items.Add(destination);
            }
        }
        TransferRoots(roots, items.IndexOf(destination), source.X - destination.X, source.Y - destination.Y);
    }

    // Keep partial overlaps clipped on a real page. Existing documents can also have a
    // fully excluded layer. Selecting it reveals its location without modifying the file.
    public Document? DetachedPreview(out SKRectI frame)
    {
        frame = default;
        if (ActiveArtboard == null || IsEditingMask || IsEditingChannel || ActiveLayer is not { } active) return null;
        var interacting = Transform != null || IsEditingText;
        if (!interacting && (ActiveArtboard.IsPasteboard || !active.IsGroup && active.ControlBounds.IntersectsWith(document.Bounds)))
            return null;
        var roots = interacting ? SelectedRoots() : new List<Layer> { active };
        roots.RemoveAll(layer => !document.IsEffectivelyVisible(layer) ||
            !ActiveArtboard.IsPasteboard && document.Bounds.IntersectsWith(ObjectFrame([layer], false)));
        frame = ObjectFrame(roots, true);
        if (frame.IsEmpty || document.Bounds.Contains(frame) || !FitsFrame(frame)) return null;
        var copy = new Document(frame.Width, frame.Height)
        {
            Depth = document.Depth, Profile = document.Profile, ColorMode = document.ColorMode, Resolution = document.Resolution
        };
        copy.Layers.AddRange(roots.Select(layer => layer.Clone()));
        TranslateRoots(copy.Layers, -frame.Left, -frame.Top, copy);
        return copy;
    }
}
