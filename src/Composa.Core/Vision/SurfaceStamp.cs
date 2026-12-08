using System.Runtime.CompilerServices;
using System.Numerics;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.Vision;

// Map coordinates are measured in units of photo height, as in the WebGL prototype.
public sealed record SurfaceStamp(SKPoint Center, float Span, float Aspect, MockupQuad Frame)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPreview { get; init; }
    internal bool IsValid => float.IsFinite(Center.X) && float.IsFinite(Center.Y) &&
        float.IsFinite(Span) && Span > 0 && float.IsFinite(Aspect) && Aspect > 0 && Frame.IsValid;
}

internal sealed class StampProjection
{
    private readonly StampGeometry field;
    private readonly StampChart chart;
    private readonly Vector2 center;
    private readonly float span, aspect, sine, cosine;
    internal SKRect Footprint => chart.Footprint(span, aspect, cosine, sine);
    public float Extent => span * Math.Max(1, 1 / aspect) * 1.32f;

    private StampProjection(StampGeometry field, SurfaceStamp stamp, float angle)
    {
        this.field = field;
        center = new(stamp.Center.X, stamp.Center.Y);
        span = stamp.Span;
        aspect = stamp.Aspect;
        (sine, cosine) = MathF.SinCos(angle * MathF.PI / 180);
        chart = field.Chart(center, Extent);
    }

    public static StampProjection? Fit(StampGeometry field, SurfaceStamp stamp, float angle) =>
        field.Inverse(new(stamp.Center.X, stamp.Center.Y)) > 0 ? new(field, stamp, angle) : null;

    public static PhotoSurfaceMesh? Place(MoGeMap map, SKMatrix placement, int width, int height,
        SKPoint point, float aspect, PhotoSurfaceMesh? dimensions, bool interactive = false)
    {
        if (!placement.TryInvert(out var inverse)) return null;
        var hit = inverse.MapPoint(point);
        var field = StampGeometry.For(map);
        var center = new Vector2(hit.X / width * field.Aspect, hit.Y / height);
        if (center.X < 0 || center.X >= field.Aspect || center.Y < 0 || center.Y >= 1) return null;
        float depth = field.Inverse(center);
        if (!(depth > 0)) return null;
        float span = dimensions?.WorldWidth * depth * field.Focal ?? Math.Min(field.Aspect, 1) * .22f;
        float angle = dimensions?.ManualAngle ?? 0;
        float stampHeight = span / aspect;
        SKPoint ToDocument(Vector2 p) => placement.MapPoint(p.X / field.Aspect * width, p.Y * height);
        Vector2 InFrame(float u, float v) => center + new Vector2((u - .5f) * span, (v - .5f) * stampHeight);
        var frame = new MockupQuad(ToDocument(InFrame(0, 0)), ToDocument(InFrame(1, 0)), ToDocument(InFrame(1, 1)), ToDocument(InFrame(0, 1)));
        var stamp = new SurfaceStamp(new(center.X, center.Y), span, aspect, frame) { IsPreview = interactive };
        var level = field.Level(interactive);
        if (!stamp.IsValid || Fit(level, stamp, angle) is not { } projection) return null;
        // The editable outline samples the inverse projection. It is independent
        // of rasterization, which evaluates the map for every destination pixel.
        const int side = PhotoSurfaceMesh.Side;
        var points = new SKPoint[side * side];
        var alpha = new byte[points.Length];
        for (int row = 0; row < side; row++)
            for (int col = 0; col < side; col++)
            {
                var uv = new Vector2(col / (side - 1f), row / (side - 1f));
                var delta = new Vector2((uv.X - .5f) * span, (uv.Y - .5f) * stampHeight);
                var p = center + new Vector2(projection.cosine * delta.X - projection.sine * delta.Y, projection.sine * delta.X + projection.cosine * delta.Y);
                var initial = p;
                float step = .5f / level.Height;
                for (int pass = 0; pass < 8; pass++)
                {
                    var current = projection.UV(p, out _);
                    if (current == new Vector2(-1)) break;
                    var error = uv - current;
                    if (error.LengthSquared() < 1e-8f) break;
                    var dx = (projection.UV(p + new Vector2(step, 0), out _) - current) / step;
                    var dy = (projection.UV(p + new Vector2(0, step), out _) - current) / step;
                    float det = dx.X * dy.Y - dy.X * dx.Y;
                    if (!(det > 1e-6f)) break;
                    var move = new Vector2(dy.Y * error.X - dy.X * error.Y, dx.X * error.Y - dx.Y * error.X) / det;
                    p += move * Math.Min(1, span * .1f / Math.Max(move.Length(), 1e-7f));
                }
                points[row * side + col] = ToDocument(Vector2.Distance(p, initial) <= projection.Extent ? p : initial);
                alpha[row * side + col] = 255;
            }
        var mesh = new PhotoSurfaceMesh(point, span / (depth * field.Focal), stampHeight / (depth * field.Focal), 0, false, points, alpha,
            ManualScale: dimensions?.ManualScale ?? 1, ManualAngle: angle, VisibilityVersion: 1)
        { Stamp = stamp };
        if (mesh.Corners.IsValid) return mesh;
        for (int row = 0; row < side; row++)
            for (int col = 0; col < side; col++) points[row * side + col] = frame.Matrix.MapPoint(col / (side - 1f), row / (side - 1f));
        return mesh;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector2 UV(Vector2 p, out float coverage)
    {
        coverage = 0;
        if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || Vector2.DistanceSquared(p,center)>Extent*Extent ||
            p.X<0 || p.Y<0 || p.X>field.Aspect || p.Y>1) return new(-1);
        var uv = chart.Sample(p,out coverage)/span;
        return new(.5f + cosine*uv.X + sine*uv.Y, .5f + (-sine*uv.X + cosine*uv.Y)*aspect);
    }
}
