using System.Text.Json.Serialization;
using System.Runtime.CompilerServices;
using Composa.ColorManagement;
using Composa.Model;
using Composa.Rendering;
using Composa.Selections;
using Composa.Vision;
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
        SKBitmap? Cover, LayerTransform? CoverPlacement, double Light, MockupSurfaceDetails? Shape = null, MoGeMap? Geometry = null,
        float ManualScale = 1, float ManualAngle = 0, double SurfaceTexture = 0, double Opacity = 1,
        bool FixedScreenSize = false, MockupMasking? Masking = null, MockupLightMap? LightMap = null,
        bool UseVisibleArtwork = true);

    private static readonly ConditionalWeakTable<SKBitmap, System.Collections.Concurrent.ConcurrentDictionary<(int Width, int Height), byte[]>> PhotoProjectionPixels = new();
    private static readonly ConditionalWeakTable<SKBitmap, SKBitmap> ArtworkTextures = new();
    private readonly EditorSession parent;
    private readonly Layer? original;
    private readonly bool hasExistingMockup;
    private readonly int revision;
    private SKBitmap? texture;
    private SKBitmap? textureSource;
    private SKBitmap? reducedTransferSource;
    private SKBitmap? reducedTransfer;
    private SKBitmap? receiverPixels;
    private MockupIllumination? illumination;
    private SKBitmap? shaded;
    private (SKBitmap Texture, MockupQuad Artwork, MockupSurfaceDetails Shape, Guid Receiver, double Light, double Detail, MockupMasking? Mask, bool Reduced)? mappedKey;
    private (SKBitmap Pixels, SKRectI Bounds) mappedAppearance;
    private (SKBitmap Texture, MockupQuad Artwork, Guid Receiver, double Light, double Detail, MockupMasking? Mask) shadeKey;
    private MockupLightMap? intrinsic;
    private readonly object appearanceLock = new();
    private SKBitmap? gestureBackdrop;
    private readonly Stack<State> undo = [];
    private readonly Stack<State> redo = [];

    private readonly State initial;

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
        var content = original == null ? null : hasExistingMockup ? original.SmartObject : ArtworkFromLayer(original);
        var quad = original?.SmartMockup?.Artwork ?? (hasExistingMockup && original?.Pixels is { } pixels
            ? MockupQuad.FromCorners(original.Transform.Corners(pixels.Width, pixels.Height))
            : InitialFrame(parent.Document, receiver, content));
        var mask = hasExistingMockup ? original?.Mask : null;
        Current = new(receiver.Id, quad, original?.SmartMockup?.Surface ?? quad, content, mask,
            mask == null ? null : LayerTransform.FromMatrix(original!.MaskMatrix, mask.Width, mask.Height),
            original?.SmartMockup?.Lighting ?? 0, original?.SmartMockup?.Shape, original?.SmartMockup?.PhotoDepth,
            original?.SmartMockup?.ManualScale ?? 1, original?.SmartMockup?.ManualAngle ?? 0,
            original?.SmartMockup?.SurfaceTexture ?? 0, original?.Opacity ?? 1,
            original?.SmartMockup?.FixedScreenSize ?? true, original?.SmartMockup?.Masking, original?.SmartMockup?.LightMap,
            original?.SmartMockup?.UseVisibleArtwork ?? true);
        initial = Current;
    }

    public void Reset()
    {
        var reset = initial with { Content = Current.Content };
        if (!hasExistingMockup && initial.Content == null)
        {
            var quad = FitArtwork(initial.Artwork.Bounds, ArtworkAspect(reset.Content, reset.UseVisibleArtwork));
            reset = reset with { Artwork = quad, Surface = quad };
        }
        Change(reset);
    }

    public bool SetSurfaceTexture(double value, bool remember = true) =>
        SetTransfer(Current with { SurfaceTexture = Math.Clamp(value, 0, 1) }, remember);

    public bool SetOpacity(double value, bool remember = true) =>
        SetTransfer(Current with { Opacity = Math.Clamp(value, 0, 1) }, remember);

    public bool SetFixedScreenSize(bool value) => SetTransfer(Current with { FixedScreenSize = value }, true);

    public bool SetMasking(MockupMasking value, bool remember = true) =>
        value.Valid && SetTransfer(Current with { Masking = value }, remember);

    private bool SetTransfer(State state, bool remember)
    {
        if (state == Current) return false;
        if (remember) Change(state);
        else Current = state;
        return true;
    }

    public static bool CanReceive(Layer layer) => layer.Kind == LayerKind.Raster && layer.Pixels != null &&
        layer.SmartMockup == null && layer.SceneModel == null && layer.Text == null && layer.Shape == null;

    public static bool CanUseArtwork(Layer layer) => layer.Kind == LayerKind.Raster && layer.Pixels != null &&
        !layer.HasWarp && layer.SceneModel == null && layer.LayoutFrame == null && layer.Text?.Path == null && !layer.Clipped;

    private static MockupQuad InitialFrame(Document document, Layer receiver, SmartObjectSource? content)
    {
        var bounds = VisibleReceiverBounds(document, receiver);
        if (bounds.IsEmpty) bounds = document.Bounds;
        bounds.Inflate(-bounds.Width * .28f, -bounds.Height * .28f);
        return FitArtwork(bounds, ArtworkAspect(content, useVisibleArtwork: true));
    }

    private static SKRect VisibleReceiverBounds(Document document, Layer receiver)
    {
        var pixels = receiver.Pixels!;
        if (!receiver.HasWarp && receiver.Mask is null && receiver.VectorMask is null && receiver.SmartFilterMask is null)
        {
            var alpha = Pixels.ContentBounds(pixels);
            return alpha.IsEmpty ? SKRect.Empty : SKRect.Intersect(receiver.Matrix.MapRect(alpha), document.Bounds);
        }

        var area = SKRectI.Intersect(Geometry.RoundOut(receiver.Bounds), document.Bounds);
        if (area.IsEmpty) return SKRect.Empty;
        using var coverage = DocumentRenderer.RenderCoverage(document, receiver, area, area.Size, 1);
        var visible = SelectionMask.Bounds(coverage);
        if (visible.IsEmpty) return SKRect.Empty;
        visible.Offset(area.Left, area.Top);
        return visible;
    }

    private static MockupQuad FitArtwork(SKRect frame, float? aspect)
    {
        if (aspect is not > 0) return MockupQuad.FromRect(frame);
        var width = Math.Min(frame.Width, frame.Height * aspect.Value);
        var height = width / aspect.Value;
        var fitted = MockupQuad.FromRect(SKRect.Create(frame.MidX - width / 2, frame.MidY - height / 2, width, height));
        return fitted.IsValid ? fitted : MockupQuad.FromRect(frame);
    }

    private static float? ArtworkAspect(SmartObjectSource? source, bool useVisibleArtwork)
    {
        if (source == null) return null;
        var bounds = useVisibleArtwork ? Pixels.ContentBounds(source.Preview) : source.Preview.Info.Rect;
        return bounds.IsEmpty ? null : bounds.Width / (float)bounds.Height;
    }

    internal static SKBitmap ArtworkTexture(SKBitmap source) => ArtworkTextures.GetValue(source, static bitmap =>
    {
        // Keep the embedded document editable. Only the projected texture uses the alpha rectangle.
        var bounds = Pixels.ContentBounds(bitmap);
        return bounds.IsEmpty || bounds == bitmap.Info.Rect ? bitmap : Pixels.Subset(bitmap, bounds);
    });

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
        inner.SharedFillStyle = inner.SharedStrokeStyle = inner.SharedTextStyle = inner.SharedAppearanceStyle = null;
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
        Change(Current with { Receiver = id, Cover = null, CoverPlacement = null, Geometry = null, LightMap = null,
            Shape = SurfaceKind == MockupSurfaceKind.PhotoSurface ? null : Current.Shape });
    }

    public void ReplaceContent(Document content)
    {
        var next = Current with { Content = SmartObjectSource.Create(content), UseVisibleArtwork = true };
        if (next.Shape?.Photo is { Stamp: { } } mesh && next.Geometry is { } map &&
            parent.Document.Find(next.Receiver) is { Pixels: { } photo } receiver)
            next = FitStamp(next, map, photo, receiver.Matrix, mesh.Anchor, mesh) ??
                next with { UseVisibleArtwork = Current.UseVisibleArtwork };
        else if (Current.Content == null && next.Shape == null && next.Artwork == initial.Artwork)
        {
            var quad = FitArtwork(next.Artwork.Bounds, ArtworkAspect(next.Content, next.UseVisibleArtwork));
            next = next with { Artwork = quad, Surface = quad };
        }
        Change(next);
    }

    public bool SetLighting(double amount, bool remember = true)
    {
        var next = Current with { Light = Math.Clamp(amount, 0, 1) };
        if (next == Current) return false;
        if (remember) Change(next);
        else Current = next;
        return true;
    }

    public MockupSurfaceKind SurfaceKind => Current.Shape?.Kind ?? MockupSurfaceKind.Flat;

    public SKPoint[] Handles(State state) => state.Shape == null ? state.Artwork.Corners
        : [.. state.Artwork.Corners, .. state.Shape.ExtraPoints];

    public SKPoint[][] SurfaceLines() => Current.Shape == null ? []
        : new MockupSurfaceMapping(Current.Artwork, Current.Shape).Lines();

    public void ChooseSurface(MockupSurfaceKind kind)
    {
        if (SurfaceKind != kind && kind != MockupSurfaceKind.PhotoSurface)
            Change(Current with { Shape = MockupSurfaceDetails.Create(kind, Current.Artwork), Geometry = null });
    }

    public bool SetSurfaceGeometry(MockupQuad plane, MockupSurfaceDetails? shape, bool remember = true)
    {
        if (!plane.IsValid || !MockupSurfaceMapping.Accepts(plane, shape)) return false;
        var next = Current with { Artwork = plane, Surface = plane, Shape = shape,
            Geometry = shape?.Kind == MockupSurfaceKind.PhotoSurface ? Current.Geometry : null };
        if (next == Current) return false;
        if (remember) Change(next);
        else Current = next;
        return true;
    }

    public bool SetArtworkSizeAndAngle(float scale, float angle, bool remember, bool interactive = false) =>
        SetArtworkSizeAndAngle(Current, scale, angle, remember, interactive);

    public bool SetArtworkSizeAndAngle(State start, float scale, float angle, bool remember = false, bool interactive = false)
    {
        if (!float.IsFinite(scale) || !float.IsFinite(angle)) return false;
        if (start.Shape?.Photo != null) return SetPhotoSizeAndAngle(start, scale, angle, remember, interactive);
        scale = Math.Clamp(scale, PhotoSurfaceMesh.MinScale, PhotoSurfaceMesh.MaxScale);
        angle = Math.Clamp(angle, -180, 180);
        if (scale == start.ManualScale && angle == start.ManualAngle)
        {
            if (Current == start) return false;
            Current = start;
            return true;
        }
        var center = start.Artwork.Matrix.MapPoint(.5f, .5f);
        var ratio = scale / start.ManualScale;
        var resize = SKMatrix.CreateScale(ratio, ratio, center.X, center.Y);
        var rotate = SKMatrix.CreateRotationDegrees(angle - start.ManualAngle, center.X, center.Y);
        SKPoint Transform(SKPoint point) => rotate.MapPoint(resize.MapPoint(point));
        var artwork = MockupQuad.FromCorners(start.Artwork.Corners.Select(Transform).ToArray());
        var shape = start.Shape?.Map(Transform);
        if (!artwork.IsValid || !MockupSurfaceMapping.Accepts(artwork, shape)) return false;
        var next = start with { Artwork = artwork, Surface = artwork, Shape = shape, ManualScale = scale, ManualAngle = angle };
        if (remember) Change(next);
        else Current = next;
        return true;
    }

    public void SetSurface(MockupQuad plane)
    {
        if (plane.IsValid) SetSurfaceGeometry(plane, Reposition(Current.Shape, Current.Artwork, plane));
    }

    private static MockupSurfaceDetails? Reposition(MockupSurfaceDetails? shape, MockupQuad before, MockupQuad after)
    {
        if (shape == null || !before.Matrix.TryInvert(out var inverse)) return shape;
        var forward = after.Matrix;
        return shape.Map(point => forward.MapPoint(inverse.MapPoint(point)));
    }

    public void SetCorner(State start, int index, SKPoint position)
    {
        var corners = start.Artwork.Corners;
        if (index >= corners.Length)
        {
            if (start.Shape == null || index - corners.Length >= start.Shape.ExtraPoints.Length) return;
            var shape = start.Shape.WithPoint(index - corners.Length, position);
            if (MockupSurfaceMapping.Accepts(start.Artwork, shape)) Current = start with { Shape = shape };
            return;
        }
        corners[index] = position;
        var next = MockupQuad.FromCorners(corners);
        if (!next.IsValid) return;
        var movedShape = Reposition(start.Shape, start.Artwork, next);
        if (MockupSurfaceMapping.Accepts(next, movedShape)) Current = start with { Artwork = next,
            Surface = start.Shape?.Kind == MockupSurfaceKind.PhotoSurface ? start.Surface : next, Shape = movedShape };
    }

    public State? ProposePhotoSurface(State start, MoGeMap map, SKBitmap photo, SKMatrix photoToDocument, SKPoint point)
    {
        return FitPhotoSurface(start with { UseVisibleArtwork = true }, map, photo, photoToDocument, point,
            orientFromPhoto: true, allowReducedPlacement: true);
    }

    public static bool PhotoMapMatches(SKBitmap photo, MoGeMap map) => MoGeDepth.Stamp(photo).Matches(map);

    public State? ProposeSurfaceStamp(State start, MoGeMap map, SKBitmap photo, SKMatrix toDocument, SKPoint point) =>
        FitStamp(start with { UseVisibleArtwork = true }, map, photo, toDocument, point,
            start.Shape?.Photo is { Stamp: not null } existing ? existing : null);

    internal static State? FitStamp(State start, MoGeMap map, SKBitmap photo, SKMatrix toDocument,
        SKPoint center, PhotoSurfaceMesh? dimensions = null, bool interactive = false)
    {
        var aspect = ArtworkAspect(start.Content, start.UseVisibleArtwork) ?? 1;
        var mesh = StampProjection.Place(map, toDocument, photo.Width, photo.Height, center, aspect, dimensions, interactive);
        if (mesh == null) return null;
        var basis = mesh.Corners;
        var artwork = basis;
        if (start.Shape?.Photo?.Stamp != null && start.Artwork != start.Surface && start.Surface.Matrix.TryInvert(out var inverse))
        {
            var edited = MockupQuad.FromCorners(start.Artwork.Corners.Select(p => basis.Matrix.MapPoint(inverse.MapPoint(p))).ToArray());
            if (edited.IsValid && basis.Matrix.TryInvert(out var fromBasis))
            {
                mesh = mesh.MovePoints(p => edited.Matrix.MapPoint(fromBasis.MapPoint(p)));
                artwork = edited;
            }
        }
        return start with { Geometry = map, Artwork = artwork, Surface = basis,
            Shape = new MockupSurfaceDetails(MockupSurfaceKind.PhotoSurface, default, default, Photo: mesh) };
    }

    public State? ProposePhotoCoverage(State start, MoGeMap map, SKBitmap photo, SKMatrix photoToDocument)
    {
        // A stamp's per-pixel coverage is evaluated directly from the current map.
        // Retain its edited frame and anchor when only refreshing the map.
        if (start.Shape?.Photo?.Stamp != null) return start with { Geometry = map };
        if (start.Shape?.Photo is not { } old ||
            FitPhotoSurface(start, map, photo, photoToDocument, old.Anchor) is not { Shape.Photo: { } updated } fitted ||
            (old.Atlas?.FaceCount ?? 1) != (updated.Atlas?.FaceCount ?? 1) ||
            !fitted.Artwork.Matrix.TryInvert(out var inverse)) return null;
        var frame = start.Artwork.Matrix;
        updated = updated.MovePoints(p => frame.MapPoint(inverse.MapPoint(p)));
        var shape = start.Shape with { Photo = updated };
        return MockupSurfaceMapping.Accepts(start.Artwork, shape) ? start with { Shape = shape, Geometry = map } : null;
    }

    public bool ApplyPhotoSurface(State expected, State fitted)
    {
        if (!IsCurrent || Current != expected || fitted.Receiver != Current.Receiver) return false;
        Change(fitted);
        return true;
    }

    private static State? FitPhotoSurface(State start, MoGeMap map, SKBitmap photo, SKMatrix photoToDocument,
        SKPoint point, bool orientFromPhoto = false, PhotoSurfaceMesh? dimensions = null, bool allowReducedPlacement = false, bool interactive = false)
    {
        var old = start.Shape?.Photo;
        if (old?.Stamp != null) return FitStamp(start, map, photo, photoToDocument, point, dimensions ?? old, interactive);
        var aspect = ArtworkAspect(start.Content, start.UseVisibleArtwork) ?? 1.75f;
        var projection = new PhotoSurfaceProjection(map, photoToDocument, photo.Width, photo.Height);
        var guide = PhotoProjectionPixels.GetOrCreateValue(photo).GetOrAdd((map.Width, map.Height),
            size => MoGeDepth.PrepareInput(photo, size.Width, size.Height).Pixels);
        var width = Math.Min(map.Width, map.Height) * .22f;
        var fitted = projection.Fit(point, width, aspect, dimensions ?? old, guide, orientFromPhoto, allowReducedPlacement);
        if (fitted == null || !fitted.Corners.IsValid) return null;
        if (old == null && dimensions == null && allowReducedPlacement && MoGeDepth.IsMoGe3Map(map.ModelSha256) &&
            photoToDocument.TryInvert(out var toPhoto))
        {
            // Rendered silhouettes and multiple visible faces can expand the initial
            // projection. Cap its footprint in the receiver photo, before any layer transform.
            var requested = width;
            for (var pass = 0; pass < 2; pass++)
            {
                var corners = fitted.Corners.Corners.Select(toPhoto.MapPoint).ToArray();
                var measured = (corners.Max(p => p.X) - corners.Min(p => p.X)) * map.Width / photo.Width;
                if (measured <= width * 1.05f) break;
                requested *= width / measured;
                var smaller = projection.Fit(point, requested, aspect, null, guide, orientFromPhoto, allowReducedPlacement,
                    fitted.CylinderAlongArtworkWidth);
                if (smaller == null || !smaller.Corners.IsValid) break;
                fitted = smaller;
            }
        }
        var basis = fitted.Corners;
        var receiver = fitted;
        var quad = basis;
        if (old != null && start.Surface != start.Artwork && start.Surface.Matrix.TryInvert(out var oldBasis))
        {
            var frame = basis.Matrix;
            quad = MockupQuad.FromCorners(start.Artwork.Corners.Select(p => frame.MapPoint(oldBasis.MapPoint(p))).ToArray());
            if (quad.IsValid && basis.Matrix.TryInvert(out var inverse))
                fitted = fitted.MovePoints(p => quad.Matrix.MapPoint(inverse.MapPoint(p)));
            else if (!allowReducedPlacement) return null;
            else quad = basis;
        }
        var shape = new MockupSurfaceDetails(MockupSurfaceKind.PhotoSurface, default, default, Photo: fitted);
        if (MockupSurfaceMapping.Accepts(quad, shape))
            return start with { Artwork = quad, Surface = basis, Shape = shape, Geometry = map };
        if (!allowReducedPlacement || quad == basis) return null;
        shape = shape with { Photo = receiver };
        return MockupSurfaceMapping.Accepts(basis, shape)
            ? start with { Artwork = basis, Surface = basis, Shape = shape, Geometry = map } : null;
    }

    public bool SetPhotoSizeAndAngle(float scale, float angle, bool remember) =>
        SetPhotoSizeAndAngle(Current, scale, angle, remember);

    private bool SetPhotoSizeAndAngle(State start, float scale, float angle, bool remember, bool interactive = false)
    {
        if (!float.IsFinite(scale) || !float.IsFinite(angle) || start.Shape?.Photo is not { } photoMesh ||
            start.Geometry is not { } map || parent.Document.Find(start.Receiver) is not { Pixels: { } photo } receiver)
            return false;
        scale = Math.Clamp(scale, PhotoSurfaceMesh.MinScale, PhotoSurfaceMesh.MaxScale);
        angle = Math.Clamp(angle, -180, 180);
        if (photoMesh.ManualScale == scale && photoMesh.ManualAngle == angle)
        {
            if (Current == start) return false;
            Current = start;
            return true;
        }
        var ratio = scale / photoMesh.ManualScale;
        var dimensions = photoMesh with
        {
            WorldWidth = photoMesh.WorldWidth * ratio, WorldHeight = photoMesh.WorldHeight * ratio,
            ManualScale = scale, ManualAngle = angle
        };
        if (FitPhotoSurface(start, map, photo, receiver.Matrix, photoMesh.Anchor, dimensions: dimensions, interactive: interactive) is not { } fitted)
            return false;
        if (remember) Change(fitted);
        else Current = fitted;
        return true;
    }

    public void Slide(State start, SKPoint from, SKPoint to, bool interactive = false)
    {
        if (start.Shape?.Photo is { } fit && start.Geometry is { } map &&
            parent.Document.Find(start.Receiver) is { Pixels: { } photo } receiver)
        {
            var anchor = fit.Anchor + to - from;
            var dimensions = start.FixedScreenSize ? ResizeForDepth(fit, anchor, map, photo, receiver.Matrix) : null;
            if (FitPhotoSurface(start, map, photo, receiver.Matrix, anchor, dimensions: dimensions, interactive: interactive) is { } next) Current = next;
            return;
        }
        var plane = start.Surface.Matrix;
        if (!plane.TryInvert(out var inverse)) return;
        var delta = inverse.MapPoint(to) - inverse.MapPoint(from);
        var moved = start.Artwork.Corners.Select(point => plane.MapPoint(inverse.MapPoint(point) + delta)).ToArray();
        var quad = MockupQuad.FromCorners(moved);
        var bounds = quad.Bounds;
        if (!quad.IsValid || bounds.Width > parent.Document.Width * 4 || bounds.Height > parent.Document.Height * 4) return;
        var shape = start.Shape?.Map(point => plane.MapPoint(inverse.MapPoint(point) + delta));
        if (MockupSurfaceMapping.Accepts(quad, shape)) Current = start with { Artwork = quad, Shape = shape };
    }

    private static PhotoSurfaceMesh? ResizeForDepth(PhotoSurfaceMesh fit, SKPoint anchor, MoGeMap map, SKBitmap photo, SKMatrix placement)
    {
        if (!placement.TryInvert(out var inverse)) return null;
        var previous = At(fit.Anchor);
        var next = At(anchor);
        if (!(previous > 0 && float.IsFinite(previous) && next > 0 && float.IsFinite(next))) return null;
        var ratio = next / previous;
        if (ratio is < .4f or > 2.5f) return null;
        return fit with { WorldWidth = fit.WorldWidth * ratio, WorldHeight = fit.WorldHeight * ratio };

        float At(SKPoint point)
        {
            var source = inverse.MapPoint(point);
            var x = Math.Clamp((int)(source.X * map.Width / photo.Width), 0, map.Width - 1);
            var y = Math.Clamp((int)(source.Y * map.Height / photo.Height), 0, map.Height - 1);
            return map.Depth[y * map.Width + x];
        }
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

    public State RefinePlacement(State state)
    {
        if (state.Shape?.Photo is not { Stamp.IsPreview: true } mesh) return state;
        if (state.Geometry is not { } map || parent.Document.Find(state.Receiver) is not { Pixels: { } photo } receiver)
            throw new InvalidOperationException("The mockup receiver is unavailable.");
        return FitStamp(state, map, photo, receiver.Matrix, mesh.Anchor, mesh)
            ?? throw new InvalidOperationException("The stamp could not be fitted at this position.");
    }

    public Document Preview(bool before, bool dragging = false) => Preview(Current, before, dragging);

    public Document Preview(State state, bool before, bool dragging = false)
    {
        var copy = parent.Document.Clone();
        copy.SceneCamera = null;
        if (state.Shape != null) copy.CameraCpuSurface = true;
        if (before)
        {
            if (hasExistingMockup && original != null) copy.SiblingsOf(original.Id)?.RemoveAll(layer => layer.Id == original.Id);
        }
        else if (state.Content != null)
        {
            lock (appearanceLock) Insert(copy, BuildLayer(state, dragging), state.Receiver);
        }
        return copy;
    }

    public SKBitmap RenderGesture(State state, RgbProfile display)
    {
        lock (appearanceLock)
        {
            var frame = parent.Document.Clone();
            frame.SceneCamera = null;
            frame.CameraCpuSurface = true;
            var decal = BuildLayer(state, dragging: true);
            Insert(frame, decal, state.Receiver);
            var width = frame.Width;
            var height = frame.Height;
            var image = Pixels.NewWorkingColor(width, height, ColorDepth.Eight, display);
            try
            {
                var view = new RenderView(1, SKPoint.Empty);
                if (ReferenceEquals(frame.Layers.LastOrDefault(), decal))
                {
                    if (gestureBackdrop == null)
                    {
                        var basis = frame.Clone();
                        basis.Layers.RemoveAt(basis.Layers.Count - 1);
                        gestureBackdrop = Pixels.NewWorkingColor(width, height, basis.WorkingDepth, basis.Profile);
                        try { DocumentRenderer.Render(basis, gestureBackdrop, gestureBackdrop.Info.Rect, view); }
                        catch { gestureBackdrop.Dispose(); gestureBackdrop = null; throw; }
                    }
                    DocumentRenderer.RenderMoveBands(frame, image, image.Info.Rect, image.Info.Rect, view, [decal], gestureBackdrop);
                }
                else DocumentRenderer.Render(frame, image, image.Info.Rect, view);
                return image;
            }
            catch { image.Dispose(); throw; }
        }
    }

    public void ReleaseGesture()
    {
        lock (appearanceLock)
        {
            gestureBackdrop?.Dispose();
            gestureBackdrop = null;
        }
    }

    private Layer BuildLayer(State state, bool dragging)
    {
        var source = state.Content!;
        var sourceTexture = state.UseVisibleArtwork ? ArtworkTexture(source.Preview) : source.Preview;
        if (!ReferenceEquals(textureSource, sourceTexture))
        {
            textureSource = sourceTexture;
            texture = Pixels.DepthOf(sourceTexture) == parent.Document.WorkingDepth && Pixels.ProfileOf(sourceTexture).Equals(parent.Document.Profile)
                ? sourceTexture : Pixels.ConvertWorking(sourceTexture, parent.Document.WorkingDepth, parent.Document.Profile);
            shaded = null;
        }
        var image = texture!;
        var receiver = parent.Document.Find(state.Receiver);
        var material = receiver?.Pixels == null ? null : MockupIntrinsics.Cached(receiver.Pixels)?.Light ?? state.LightMap;
        var transfer = state.Light > 0 || state.SurfaceTexture > 0 || state.Masking?.Active == true;
        if (receiver?.Pixels is { } photo && transfer &&
            (!ReferenceEquals(receiverPixels, photo) || !ReferenceEquals(intrinsic, material)))
        {
            illumination = new MockupIllumination(photo, material);
            intrinsic = material;
            receiverPixels = photo;
            shaded = null;
            mappedKey = null;
        }
        LayerTransform transform;
        if (state.Shape is { } shape)
        {
            var key = (image, state.Artwork, shape, state.Receiver, state.Light, state.SurfaceTexture, state.Masking, dragging);
            if (mappedKey != key)
            {
                var mapped = new MockupSurfaceMapping(state.Artwork, shape).RenderLit(image, parent.Document.Bounds, dragging,
                    receiver?.Pixels == null ? null : illumination, receiver?.Matrix ?? SKMatrix.Identity,
                    state.Light, state.SurfaceTexture, state.Masking, state.Geometry);
                mappedAppearance = (mapped.Bitmap, mapped.Bounds);
                mappedKey = key;
            }
            image = mappedAppearance.Pixels;
            var bounds = mappedAppearance.Bounds;
            transform = new LayerTransform { X = bounds.Left, Y = bounds.Top, Width = bounds.Width, Height = bounds.Height };
        }
        else
        {
            if (receiver?.Pixels != null && transfer)
            {
                if (dragging) image = ReduceTransferPreview(image);
                var key = (image, state.Artwork, state.Receiver, state.Light, state.SurfaceTexture, state.Masking);
                if (shaded == null || shadeKey != key && (!dragging || shadeKey.Texture != image || shadeKey.Light != state.Light ||
                    shadeKey.Detail != state.SurfaceTexture || shadeKey.Mask != state.Masking))
                {
                    shaded = illumination!.Apply(image, state.Artwork.Matrix, receiver.Matrix, state.Light,
                        state.SurfaceTexture, state.Masking, state.Geometry);
                    shadeKey = key;
                }
                image = shaded ?? image;
            }
            transform = LayerTransform.FromMatrix(SKMatrix.CreateScale(1f / image.Width, 1f / image.Height)
                .PostConcat(state.Artwork.Matrix), image.Width, image.Height);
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
        layer.Opacity = state.Opacity;
        layer.SmartObject = source;
        layer.SmartMockup = new(state.Receiver, state.Surface, state.Light)
        {
            SurfaceTexture = state.SurfaceTexture,
            FixedScreenSize = state.FixedScreenSize,
            UseVisibleArtwork = state.UseVisibleArtwork,
            Masking = state.Masking,
            LightMap = material,
            Artwork = state.Shape == null ? null : state.Artwork,
            Shape = state.Shape,
            ManualScale = state.ManualScale,
            ManualAngle = state.ManualAngle,
            PhotoDepth = state.Geometry
        };
        layer.Transform = transform;
        layer.Mask = state.Cover;
        layer.MaskLinked = false;
        layer.MaskTransform = state.CoverPlacement;
        layer.MaskDefault = 255;
        return layer;
    }

    internal static SKBitmap TintArtwork(SKBitmap source, uint color)
    {
        var result = Pixels.NewLike(source);
        using var canvas = new SKCanvas(result);
        using var filter = SKColorFilter.CreateBlendMode(new SKColor(color).WithAlpha(255), SKBlendMode.SrcIn);
        using var paint = new SKPaint { ColorFilter = filter };
        canvas.DrawImage(Pixels.ImageOf(source), 0, 0, paint);
        return result;
    }

    private SKBitmap ReduceTransferPreview(SKBitmap source)
    {
        const int edge = 512;
        var ratio = (double)edge / Math.Max(source.Width, source.Height);
        if (ratio >= 1) return source;
        if (ReferenceEquals(reducedTransferSource, source) && reducedTransfer != null) return reducedTransfer;
        var reduced = Pixels.NewWorkingColor(Math.Max(1, (int)(source.Width * ratio)), Math.Max(1, (int)(source.Height * ratio)),
            Pixels.DepthOf(source), Pixels.ProfileOf(source));
        using (var canvas = new SKCanvas(reduced))
            canvas.DrawImage(Pixels.ImageOf(source), reduced.Info.Rect, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        reducedTransferSource = source;
        return reducedTransfer = reduced;
    }

    private void Insert(Document document, Layer layer, Guid receiver)
    {
        if (original != null && document.SiblingsOf(original.Id) is { } current)
        {
            var index = current.FindIndex(item => item.Id == original.Id);
            if (original.SmartMockup?.Receiver == receiver)
            {
                current[index] = layer;
                document.SetActive(layer.Id);
                return;
            }
            current.RemoveAt(index);
        }
        var siblings = document.SiblingsOf(receiver) ?? throw new InvalidOperationException("The photo layer is unavailable.");
        var target = siblings.FindIndex(item => item.Id == receiver) + 1;
        while (target < siblings.Count && siblings[target].Clipped) target++;
        siblings.Insert(target, layer);
        document.SetActive(layer.Id);
    }

    internal void Commit()
    {
        if (!CanApply) throw new InvalidOperationException("The document changed or the artwork is missing.");
        var state = RefinePlacement(Current);
        Layer layer;
        lock (appearanceLock) layer = BuildLayer(state, dragging: false);
        var candidate = parent.Document.Clone();
        Insert(candidate, layer, state.Receiver);
        if (candidate.RasterPixels() > DocumentLimits.DocumentPixelBudget)
            throw new InvalidOperationException("The mockup would exceed this document's pixel budget.");
        parent.Apply("Smart Mockup", () => Insert(parent.Document, layer, state.Receiver));
        parent.EditingMask = false;
        parent.InvalidateAll();
        parent.NotifyLayersChanged();
    }
}
