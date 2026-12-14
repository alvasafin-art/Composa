using Composa.Model;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    /// <summary>What the View menu shows and snaps to.</summary>
    public ViewOptions View { get; set; } = new();

    public IReadOnlyList<Guide> Guides => document.Guides;
    public bool CanClearGuides => document.Guides.Count > 0;
    public bool CanEditGuides => !View.LockGuides;

    public void SetCanvasLayout(CanvasLayout layout)
    {
        layout = layout.Normalized();
        if (layout == document.Layout) return;
        Apply("Layout Grid", () => document.Layout = layout);
        LayersChanged?.Invoke();
    }

    public void SetCanvasColorMode(CanvasColorMode mode)
    {
        if (!Enum.IsDefined(mode) || mode == document.ColorMode) return;
        Apply("Color mode", () => document.ColorMode = mode);
        LayersChanged?.Invoke();
    }

    /// <summary>Adds a guide at a document position (X for vertical, Y for horizontal). Returns null while guides are locked.</summary>
    public Guide? AddGuide(GuideAxis axis, double position)
    {
        if (!CanEditGuides || !double.IsFinite(position) || document.Guides.Count >= 1000) return null;
        var guide = new Guide(Guid.NewGuid(), axis, position);
        Apply("New Guide", () => document.Guides.Add(guide));
        if (!View.ShowGuides) View = View with { ShowGuides = true };
        return guide;
    }

    public void MoveGuide(Guid id, double position)
    {
        var index = document.Guides.FindIndex(g => g.Id == id);
        if (!CanEditGuides || index < 0 || !double.IsFinite(position) || document.Guides[index].Position == position) return;
        Apply("Move Guide", () => document.Guides[index] = document.Guides[index] with { Position = position });
    }

    public void RemoveGuide(Guid id)
    {
        if (!CanEditGuides || document.Guides.All(g => g.Id != id)) return;
        Apply("Delete Guide", () => document.Guides.RemoveAll(g => g.Id == id));
    }

    /// <summary>Clear Guides works even while guides are locked, as in Photoshop.</summary>
    public void ClearGuides()
    {
        if (!CanClearGuides) return;
        Apply("Clear Guides", () => document.Guides.Clear());
    }

    /// <summary>
    /// Alignment lines a move or crop may snap to, according to View > Snap and Snap To: the canvas edges (and
    /// centers), other visible layers' bounds, the grid and the guides. Empty when snapping is off.
    /// </summary>
    public (List<float> Xs, List<float> Ys) SnapTargets(IReadOnlySet<Guid>? moving = null, bool includeCenters = true)
    {
        var xs = new List<float>();
        var ys = new List<float>();
        if (!View.Snap) return (xs, ys);
        if (View.SnapToDocumentBounds)
        {
            xs.AddRange([0, document.Width]);
            ys.AddRange([0, document.Height]);
            if (includeCenters) { xs.Add(document.Width / 2f); ys.Add(document.Height / 2f); }
        }
        if (View.SnapToLayers)
        {
            var remaining = 60;
            AddLayers(document.Layers);

            void AddLayers(List<Layer> siblings)
            {
                foreach (var other in siblings)
                {
                    if (!other.Visible) continue;
                    if (other.Children.Count > 0) AddLayers(other.Children);
                    if (remaining == 0) return;
                    if (other.Pixels == null || moving?.Contains(other.Id) == true) continue;
                    var b = other.ControlBounds;
                    xs.Add(MathF.Round(b.Left)); xs.Add(MathF.Round(b.Right));
                    ys.Add(MathF.Round(b.Top)); ys.Add(MathF.Round(b.Bottom));
                    if (includeCenters) { xs.Add(MathF.Round(b.MidX)); ys.Add(MathF.Round(b.MidY)); }
                    if (--remaining == 0) return;
                }
            }
        }
        // Hidden extras do not snap, matching Photoshop.
        if (View.SnapToGrid && View.ShowGrid)
        {
            xs.AddRange(View.Grid.Lines(document.Width).Select(v => (float)v));
            ys.AddRange(View.Grid.Lines(document.Height).Select(v => (float)v));
        }
        if (View.SnapToCanvasLayout)
            document.Layout.AddSnapTargets(document.Width, document.Height, xs, ys);
        if (View.SnapToGuides && View.ShowGuides)
        {
            foreach (var guide in document.Guides)
                (guide.Axis == GuideAxis.Vertical ? xs : ys).Add((float)guide.Position);
        }
        return (xs, ys);
    }

    /// <summary>A guide being placed snaps to the grid, other guides, the canvas and layer edges within a tolerance.</summary>
    public double SnapGuidePosition(GuideAxis axis, double position, Guid? excluding, double tolerance)
    {
        if (!View.Snap) return position;
        var (xs, ys) = SnapTargets(null, includeCenters: true);
        var targets = axis == GuideAxis.Vertical ? xs : ys;
        if (excluding is { } id && document.Guides.FirstOrDefault(g => g.Id == id) is { } own) targets.Remove((float)own.Position);
        var best = position;
        var bestDistance = tolerance;
        foreach (var target in targets)
        {
            var distance = Math.Abs(target - position);
            if (distance <= bestDistance) { bestDistance = distance; best = target; }
        }
        return best;
    }

    /// <summary>Pulls a move onto the snap targets; returns the adjusted offsets and the positions snapped to.</summary>
    public (float Dx, float Dy, float? SnapX, float? SnapY) SnapMove(SKRect box, IReadOnlySet<Guid> moving, float dx, float dy, float tolerance, bool includeCenters = true, bool includeBoxCenters = true)
    {
        var (xs, ys) = SnapTargets(moving, includeCenters);
        float bestX = tolerance, bestY = tolerance, addX = 0, addY = 0;
        float? snapX = null, snapY = null;
        foreach (var edge in includeBoxCenters ? new[] { box.Left, box.MidX, box.Right } : new[] { box.Left, box.Right })
        foreach (var target in xs)
        {
            var d = Math.Abs(edge + dx - target);
            if (d < bestX) { bestX = d; addX = target - (edge + dx); snapX = target; }
        }
        foreach (var edge in includeBoxCenters ? new[] { box.Top, box.MidY, box.Bottom } : new[] { box.Top, box.Bottom })
        foreach (var target in ys)
        {
            var d = Math.Abs(edge + dy - target);
            if (d < bestY) { bestY = d; addY = target - (edge + dy); snapY = target; }
        }
        return (dx + addX, dy + addY, snapX, snapY);
    }

    /// <summary>
    /// A point moved onto the nearest snap target within a tolerance, each axis on its own, without centers as a crop
    /// edge: where a marquee or a shape starts and where its corner is dragged to. Also says what it snapped to.
    /// </summary>
    public (SKPoint Point, float? SnapX, float? SnapY) SnapPoint(SKPoint point, float tolerance)
    {
        var (xs, ys) = SnapTargets(null, includeCenters: false);
        var x = NearestSnapTarget(point.X, xs, tolerance);
        var y = NearestSnapTarget(point.Y, ys, tolerance);
        return (new SKPoint(x ?? point.X, y ?? point.Y), x, y);
    }

    /// <summary>Pulls an editing handle onto the document layout. A constrained handle moves along its allowed axis.</summary>
    public (SKPoint Point, float? SnapX, float? SnapY) SnapLayoutPoint(SKPoint point, float tolerance, SKPoint? direction = null)
    {
        if (tolerance <= 0 || !View.Snap || !View.SnapToCanvasLayout || !document.Layout.HasGuides)
            return (point, null, null);
        float? X(float distance) => document.Layout.NearestSnapTarget(true, document.Width, point.X, distance);
        float? Y(float distance) => document.Layout.NearestSnapTarget(false, document.Height, point.Y, distance);
        if (direction is not { } along)
        {
            var x = X(tolerance);
            var y = Y(tolerance);
            return (new SKPoint(x ?? point.X, y ?? point.Y), x, y);
        }
        var length = SKPoint.Distance(along, SKPoint.Empty);
        if (length < 1e-6f) return (point, null, null);
        var unit = new SKPoint(along.X / length, along.Y / length);
        var snapX = X(tolerance * MathF.Abs(unit.X));
        var snapY = Y(tolerance * MathF.Abs(unit.Y));
        var dx = snapX.HasValue && MathF.Abs(unit.X) > 1e-6f ? (snapX.Value - point.X) / unit.X : float.PositiveInfinity;
        var dy = snapY.HasValue && MathF.Abs(unit.Y) > 1e-6f ? (snapY.Value - point.Y) / unit.Y : float.PositiveInfinity;
        if (MathF.Abs(dx) <= tolerance && MathF.Abs(dx) <= MathF.Abs(dy))
            return (new SKPoint(snapX!.Value, point.Y + dx * unit.Y), snapX, null);
        if (MathF.Abs(dy) <= tolerance)
            return (new SKPoint(point.X + dy * unit.X, snapY!.Value), null, snapY);
        return (point, null, null);

    }

    private static float? NearestSnapTarget(float value, List<float> targets, float distance)
    {
        float? result = null;
        foreach (var target in targets)
        {
            var delta = MathF.Abs(target - value);
            if (delta <= distance) { result = target; distance = delta; }
        }
        return result;
    }

    /// <summary>
    /// A selection outline moved by an offset, nudged so its edges or middle meet a nearby target (without centers),
    /// each axis on its own. An axis Shift has locked does not snap.
    /// </summary>
    public (float Dx, float Dy, float? SnapX, float? SnapY) SnapSelectionMove(SKRect box, float dx, float dy, float tolerance,
        bool horizontal = true, bool vertical = true, bool includeBoxCenters = true)
    {
        var (snappedX, snappedY, snapX, snapY) = SnapMove(box, new HashSet<Guid>(), dx, dy, tolerance,
            includeCenters: false, includeBoxCenters: includeBoxCenters);
        return (horizontal ? snappedX : dx, vertical ? snappedY : dy, horizontal ? snapX : null, vertical ? snapY : null);
    }

    /// <summary>Snaps one crop edge to the targets (without centers), or leaves it alone.</summary>
    public float SnapCropEdge(float value, bool horizontal, float tolerance)
    {
        var (xs, ys) = SnapTargets(null, includeCenters: false);
        var best = value;
        var bestDistance = tolerance;
        foreach (var target in horizontal ? xs : ys)
        {
            var distance = Math.Abs(target - value);
            if (distance < bestDistance) { bestDistance = distance; best = target; }
        }
        return best;
    }
}
