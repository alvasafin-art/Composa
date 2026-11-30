using System.Text.Json.Serialization;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Editing;

/// <summary>The four corners in image order, in document coordinates.</summary>
public readonly record struct MockupQuad(SKPoint TopLeft, SKPoint TopRight, SKPoint BottomRight, SKPoint BottomLeft)
{
    [JsonIgnore] public SKPoint[] Corners => [TopLeft, TopRight, BottomRight, BottomLeft];
    [JsonIgnore] public SKMatrix Matrix => Geometry.RectToQuad(1, 1, Corners);
    [JsonIgnore] public SKRect Bounds => new(Corners.Min(p => p.X), Corners.Min(p => p.Y), Corners.Max(p => p.X), Corners.Max(p => p.Y));

    public static MockupQuad FromCorners(IReadOnlyList<SKPoint> points) => new(points[0], points[1], points[2], points[3]);

    public static MockupQuad FromRect(SKRect rect) => new(new(rect.Left, rect.Top), new(rect.Right, rect.Top),
        new(rect.Right, rect.Bottom), new(rect.Left, rect.Bottom));

    [JsonIgnore] public bool IsValid
    {
        get
        {
            var corners = Corners;
            if (!corners.All(p => float.IsFinite(p.X) && float.IsFinite(p.Y)) || !Geometry.IsConvex(corners)) return false;
            for (var i = 0; i < 4; i++)
                if (SKPoint.Distance(corners[i], corners[(i + 1) % 4]) < 2) return false;
            var matrix = Matrix;
            var box = new SKRect(0, 0, 1, 1);
            return Geometry.HasProjectiveCoverage(matrix, box) && matrix.TryInvert(out _) &&
                SKPoint.Distance(matrix.MapPoint(0, 0), TopLeft) < .03f &&
                SKPoint.Distance(matrix.MapPoint(1, 0), TopRight) < .03f &&
                SKPoint.Distance(matrix.MapPoint(1, 1), BottomRight) < .03f &&
                SKPoint.Distance(matrix.MapPoint(0, 1), BottomLeft) < .03f;
        }
    }
}

/// <summary>A draft with an independent, photo-aligned occlusion mask and a retained editable artwork source.</summary>
public sealed class SmartMockupDraft
{
    public sealed record State(Guid Receiver, MockupQuad Artwork, MockupQuad Surface, SmartObjectSource? Content,
        SKBitmap? Cover, LayerTransform? CoverPlacement, double Light);

    private readonly EditorSession parent;
    private readonly Layer? original;
    private readonly bool hasExistingMockup;
    private readonly int revision;
    private SKBitmap? texture;
    private SmartObjectSource? textureSource;
    private SKBitmap? receiverPixels;
    private MockupIllumination? illumination;
    private SKBitmap? shaded;
    private (SKBitmap Texture, MockupQuad Artwork, Guid Receiver, double Strength) shadeKey;
    private readonly Stack<State> undo = [];
    private readonly Stack<State> redo = [];

    public EditorSession Parent => parent;
    public State Current { get; private set; }
    public bool IsCurrent => parent.Revision == revision;
    public bool CanApply => IsCurrent && Current.Content != null && Current.Artwork.IsValid;
    public bool CanUndo => undo.Count > 0;
    public bool IsEdited => CanUndo || original != null && !hasExistingMockup;
    public bool CanRedo => redo.Count > 0;

    public SmartMockupDraft(EditorSession parent, Layer receiver, Layer? original = null)
    {
        this.parent = parent;
        this.original = original;
        hasExistingMockup = original?.SmartMockup != null;
        revision = parent.Revision;
        if (!CanReceive(receiver) || parent.Document.Find(receiver.Id) != receiver)
            throw new InvalidOperationException("Choose a visible photographic layer.");
        var bounds = SKRect.Intersect(receiver.Bounds, new(0, 0, parent.Document.Width, parent.Document.Height));
        if (bounds.IsEmpty) bounds = new(0, 0, parent.Document.Width, parent.Document.Height);
        bounds.Inflate(-bounds.Width * .28f, -bounds.Height * .28f);
        var quad = hasExistingMockup && original?.Pixels is { } pixels
            ? MockupQuad.FromCorners(original.Transform.Corners(pixels.Width, pixels.Height)) : MockupQuad.FromRect(bounds);
        var content = original == null ? null : hasExistingMockup ? original.SmartObject : ArtworkFromLayer(original);
        var mask = hasExistingMockup ? original?.Mask : null;
        Current = new(receiver.Id, quad, original?.SmartMockup?.Surface ?? quad, content, mask,
            mask == null ? null : LayerTransform.FromMatrix(original!.MaskMatrix, mask.Width, mask.Height),
            original?.SmartMockup?.Lighting ?? 0);
    }

    public static bool CanReceive(Layer layer) => layer.Kind == LayerKind.Raster && layer.Pixels != null &&
        layer.SmartMockup == null && layer.Text == null && layer.Shape == null;

    public static bool CanUseArtwork(Layer layer) => layer.Kind == LayerKind.Raster && layer.Pixels != null &&
        !layer.HasWarp && layer.LayoutFrame == null && layer.Text?.Path == null && !layer.Clipped;

    private SmartObjectSource ArtworkFromLayer(Layer artwork)
    {
        var pixels = artwork.Pixels!;
        if (artwork.SmartObject is { } embedded && artwork.Mask == null && artwork.VectorMask == null &&
            artwork.FilterSource == null && artwork.Effects == null)
            return embedded;

        var content = new Document(pixels.Width, pixels.Height)
        {
            Resolution = parent.Document.Resolution,
            Depth = parent.Document.WorkingDepth,
            Profile = parent.Document.Profile
        };
        var inner = artwork.Clone(newIds: true);
        inner.Transform = LayerTransform.Identity(pixels.Width, pixels.Height);
        inner.Opacity = 1;
        inner.FillOpacity = 1;
        inner.Blend = BlendMode.Normal;
        inner.BlendIf = new();
        inner.SharedTextStyle = inner.SharedAppearanceStyle = null;
        inner.Locks = LayerLocks.None;
        if (inner.Mask != null && artwork.Matrix.TryInvert(out var inverse))
        {
            var maskMatrix = artwork.MaskMatrix.PostConcat(inverse);
            inner.MaskLinked = false;
            inner.PlaceMask(maskMatrix);
        }
        content.InsertAboveActive(inner);
        return SmartObjectSource.Create(content);
    }

    public void Restore(State state) => Current = state;

    public void Remember(State start)
    {
        if (start == Current) return;
        if (undo.Count >= 20)
        {
            var keep = undo.Take(19).Reverse().ToArray();
            undo.Clear();
            foreach (var entry in keep) undo.Push(entry);
        }
        undo.Push(start);
        redo.Clear();
    }

    public void Undo(bool forward)
    {
        var source = forward ? redo : undo;
        var destination = forward ? undo : redo;
        if (!source.TryPop(out var previous)) return;
        destination.Push(Current);
        Current = previous;
    }

    public void ChooseReceiver(Guid id)
    {
        if (id == Current.Receiver) return;
        if (parent.Document.Find(id) is not { } receiver || !CanReceive(receiver) || !parent.Document.IsEffectivelyVisible(receiver))
            throw new InvalidOperationException("Choose a visible photographic layer.");
        Change(Current with { Receiver = id, Cover = null, CoverPlacement = null });
    }

    public void ReplaceContent(Document content) => Change(Current with { Content = SmartObjectSource.Create(content) });

    public void SetLighting(double amount) => Change(Current with { Light = Math.Clamp(amount, 0, 1) });

    public void SetSurface(MockupQuad plane)
    {
        if (plane.IsValid) Change(Current with { Artwork = plane, Surface = plane });
    }

    public void SetCorner(State start, int index, SKPoint position)
    {
        var corners = start.Artwork.Corners;
        corners[index] = position;
        var next = MockupQuad.FromCorners(corners);
        if (next.IsValid) Current = start with { Artwork = next, Surface = next };
    }

    public void Slide(State start, SKPoint from, SKPoint to)
    {
        var plane = start.Surface.Matrix;
        if (!plane.TryInvert(out var inverse)) return;
        var delta = inverse.MapPoint(to) - inverse.MapPoint(from);
        var moved = start.Artwork.Corners.Select(point => plane.MapPoint(inverse.MapPoint(point) + delta)).ToArray();
        var quad = MockupQuad.FromCorners(moved);
        var bounds = quad.Bounds;
        if (quad.IsValid && bounds.Width <= parent.Document.Width * 4 && bounds.Height <= parent.Document.Height * 4)
            Current = start with { Artwork = quad };
    }

    public void ClearOcclusion() => Change(Current with { Cover = null, CoverPlacement = null });

    public void Paint(SKPoint from, SKPoint to, float radius, bool reveal)
    {
        var width = parent.Document.Width;
        var height = parent.Document.Height;
        var scale = Math.Min(1f, 1536f / Math.Max(width, height));
        var cover = Current.Cover;
        var placement = Current.CoverPlacement;
        if (cover == null)
        {
            if (reveal) return;
            cover = Pixels.NewMask(Math.Max(1, (int)MathF.Ceiling(width * scale)), Math.Max(1, (int)MathF.Ceiling(height * scale)), 255);
            placement = new LayerTransform { Width = width, Height = height };
        }
        else cover = Pixels.Clone(cover);
        var inverse = placement!.Matrix(cover.Width, cover.Height);
        if (!inverse.TryInvert(out inverse)) return;
        using var canvas = new SKCanvas(cover);
        canvas.SetMatrix(inverse);
        using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White,
            BlendMode = reveal ? SKBlendMode.SrcOver : SKBlendMode.DstOut, StrokeWidth = radius * 2, StrokeCap = SKStrokeCap.Round };
        if (from == to) canvas.DrawCircle(from, radius, paint);
        else canvas.DrawLine(from, to, paint);
        canvas.Flush();
        Pixels.Invalidate(cover);
        Current = Current with { Cover = cover, CoverPlacement = placement };
    }

    private void Change(State next)
    {
        var before = Current;
        Current = next;
        Remember(before);
    }

    public Document Preview(bool before, bool dragging = false)
    {
        var copy = parent.Document.Clone();
        copy.SceneCamera = null;
        if (before)
        {
            if (hasExistingMockup && original != null) copy.SiblingsOf(original.Id)?.RemoveAll(layer => layer.Id == original.Id);
        }
        else if (Current.Content != null)
        {
            Insert(copy, BuildLayer(dragging));
        }
        return copy;
    }

    private Layer BuildLayer(bool dragging)
    {
        var state = Current;
        var source = state.Content!;
        if (!ReferenceEquals(textureSource, source))
        {
            textureSource = source;
            texture = Pixels.DepthOf(source.Preview) == parent.Document.WorkingDepth && Pixels.ProfileOf(source.Preview).Equals(parent.Document.Profile)
                ? source.Preview : Pixels.ConvertWorking(source.Preview, parent.Document.WorkingDepth, parent.Document.Profile);
            shaded = null;
        }
        var image = texture!;
        var receiver = parent.Document.Find(state.Receiver);
        if (receiver?.Pixels is { } photo && state.Light > 0)
        {
            if (!ReferenceEquals(receiverPixels, photo))
            {
                illumination = new MockupIllumination(photo);
                receiverPixels = photo;
                shaded = null;
            }
            var key = (image, state.Artwork, state.Receiver, state.Light);
            if ((!dragging || shaded == null) && (shaded == null || shadeKey != key))
            {
                shaded = illumination!.Apply(image, state.Artwork.Matrix, receiver.Matrix, state.Light);
                shadeKey = key;
            }
            image = shaded ?? image;
        }

        var layer = original == null ? Layer.Raster(parent.Document.UniqueName("Smart Mockup"), image)
            : hasExistingMockup ? original.Clone() : new Layer
            {
                Id = original.Id,
                Kind = LayerKind.Raster,
                Name = original.Name,
                Opacity = original.Opacity,
                FillOpacity = original.FillOpacity,
                Blend = original.Blend,
                BlendIf = original.BlendIf,
                Tags = new HashSet<string>(original.Tags, StringComparer.OrdinalIgnoreCase)
            };
        layer.Pixels = image;
        layer.SmartObject = source;
        layer.SmartMockup = new(state.Receiver, state.Surface, state.Light);
        layer.Transform = LayerTransform.FromMatrix(SKMatrix.CreateScale(1f / image.Width, 1f / image.Height)
            .PostConcat(state.Artwork.Matrix), image.Width, image.Height);
        layer.Mask = state.Cover;
        layer.MaskLinked = false;
        layer.MaskTransform = state.CoverPlacement;
        layer.MaskDefault = 255;
        return layer;
    }

    private void Insert(Document document, Layer layer)
    {
        if (original != null && document.SiblingsOf(original.Id) is { } current)
        {
            var index = current.FindIndex(item => item.Id == original.Id);
            if (original.SmartMockup?.Receiver == Current.Receiver)
            {
                current[index] = layer;
                document.SetActive(layer.Id);
                return;
            }
            current.RemoveAt(index);
        }
        var siblings = document.SiblingsOf(Current.Receiver) ?? throw new InvalidOperationException("The photo layer is unavailable.");
        var target = siblings.FindIndex(item => item.Id == Current.Receiver) + 1;
        while (target < siblings.Count && siblings[target].Clipped) target++;
        siblings.Insert(target, layer);
        document.SetActive(layer.Id);
    }

    internal void Commit()
    {
        if (!CanApply) throw new InvalidOperationException("The document changed or the artwork is missing.");
        var layer = BuildLayer(dragging: false);
        var candidate = parent.Document.Clone();
        Insert(candidate, layer);
        if (candidate.RasterPixels() > DocumentLimits.DocumentPixelBudget)
            throw new InvalidOperationException("The mockup would exceed this document's pixel budget.");
        parent.Apply("Smart Mockup", () => Insert(parent.Document, layer));
        parent.EditingMask = false;
        parent.InvalidateAll();
        parent.NotifyLayersChanged();
    }
}
