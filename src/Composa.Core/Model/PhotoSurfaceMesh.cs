using System.Text.Json.Serialization;
using Composa.Editing;
using SkiaSharp;

namespace Composa.Model;

/// <summary>A camera-projected artwork grid and geometric surface coverage, detached from the raster preview.</summary>
public sealed record PhotoSurfaceMesh(SKPoint Anchor, float WorldWidth, float WorldHeight, float Roll,
    bool Planar, SKPoint[] Points, byte[] Coverage, PhotoSurfaceAtlas? Atlas = null, float VerticalCorrection = 0,
    float ManualScale = 1, float ManualAngle = 0, int VisibilityVersion = 0)
{
    // Ratio of fitted receiver depth to measured depth at first placement.
    // Zero indicates that the dimensions are still in the original depth camera.
    public float ReferenceDepthRatio { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Composa.Vision.SurfaceStamp? Stamp { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CylinderAlongArtworkWidth { get; init; }

    // A camera-space fit belongs to the current depth map and survives artwork-only edits.
    internal Composa.Vision.PhotoSurfaceProjection.AxialReceiver? Cylinder { get; init; }
    internal WeakReference<Composa.Vision.MoGeMap>? CylinderMap { get; init; }

    public const float MinScale = .25f;
    public const float MaxScale = 6;
    public const int Side = 17;
    public const int Center = Side / 2;
    [JsonIgnore] internal bool IsValid => Points is { Length: Side * Side } && Coverage is { Length: Side * Side } &&
        float.IsFinite(Anchor.X) && float.IsFinite(Anchor.Y) && float.IsFinite(WorldWidth) && WorldWidth > 0 &&
        float.IsFinite(WorldHeight) && WorldHeight > 0 && float.IsFinite(Roll) && MathF.Abs(Roll) <= .85f &&
        float.IsFinite(VerticalCorrection) && MathF.Abs(VerticalCorrection) <= .25f &&
        ManualScale is >= MinScale and <= MaxScale && ManualAngle is >= -180 and <= 180 &&
        float.IsFinite(ReferenceDepthRatio) && ReferenceDepthRatio >= 0 &&
        Points.All(p => float.IsFinite(p.X) && float.IsFinite(p.Y)) && (Atlas == null || Atlas.IsValid) &&
        (Stamp == null || Stamp.IsValid);
    [JsonIgnore] public MockupQuad Corners => new(Points[0], Points[Side - 1], Points[^1], Points[^(Side)]);

    // The anchor and physical dimensions remain fixed when the user edits a corner.
    internal PhotoSurfaceMesh MovePoints(Func<SKPoint, SKPoint> map) =>
        this with { Points = Points.Select(map).ToArray(), Atlas = Atlas?.Map(map),
            Stamp = Stamp == null ? null : Stamp with { Frame = MockupQuad.FromCorners(Stamp.Frame.Corners.Select(map).ToArray()) } };

    internal (SKPoint Point, byte Alpha) At(float u, float v)
    {
        var xx = Math.Clamp(u, 0, 1) * (Side - 1);
        var yy = Math.Clamp(v, 0, 1) * (Side - 1);
        var x = Math.Min((int)xx, Side - 2);
        var y = Math.Min((int)yy, Side - 2);
        var a = y * Side + x;
        var b = a + 1;
        var c = a + Side;
        var d = c + 1;
        var s = xx - x;
        var t = yy - y;
        var wa = (1 - s) * (1 - t); var wb = s * (1 - t); var wc = (1 - s) * t; var wd = s * t;
        return (new(Points[a].X * wa + Points[b].X * wb + Points[c].X * wc + Points[d].X * wd,
            Points[a].Y * wa + Points[b].Y * wb + Points[c].Y * wc + Points[d].Y * wd),
            (byte)MathF.Round(Coverage[a] * wa + Coverage[b] * wb + Coverage[c] * wc + Coverage[d] * wd));
    }
}
