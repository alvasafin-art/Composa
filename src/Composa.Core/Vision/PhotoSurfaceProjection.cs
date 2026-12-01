using System.Numerics;
using Composa.Model;
using Composa.Editing;
using SkiaSharp;

namespace Composa.Vision;

/// <summary>Transports a rectangular artwork through measured tangents in camera space.</summary>
internal sealed partial class PhotoSurfaceProjection(MoGeMap map, SKMatrix photoToDocument, int photoWidth, int photoHeight)
{
    private readonly SKMatrix toDocument = SKMatrix.CreateScale(photoWidth / (float)map.Width, photoHeight / (float)map.Height)
        .PostConcat(photoToDocument);
    private static readonly Vector3 ViewX = Vector3.UnitX;
    private const int Side = PhotoSurfaceMesh.Side;
    private const int Mid = PhotoSurfaceMesh.Center;

    public PhotoSurfaceMesh? Fit(SKPoint documentPoint, float imageWidth, float aspect, PhotoSurfaceMesh? previous,
        byte[]? photoPlanes = null, bool orientFromPhoto = true)
    {
        if (!toDocument.TryInvert(out var inverse)) return null;
        var center = inverse.MapPoint(documentPoint);
        if (!Measure(center, out var origin, out var normal)) return null;
        var h = Normalize(ViewX - normal * Vector3.Dot(normal, ViewX));
        if (h == Vector3.Zero) return null;
        var nearPixel = Screen(origin + h * origin.Z * .025f);
        var axis = nearPixel - center;
        if (axis.Length < .55f) return null;
        var horizontalAngle = MathF.Atan2(axis.Y, axis.X);
        var derivative = axis.Length / (origin.Z * .025f);
        var width = previous?.WorldWidth ?? imageWidth / derivative;
        var height = previous?.WorldHeight ?? width / Math.Clamp(aspect, .16f, 7f);
        var vertical = Down(normal, h);
        var curvature = Curvature(origin, normal, h, vertical, width, height);
        var planar = curvature <= .002f;
        var roll = previous?.Roll ?? 0;
        var verticalCorrection = previous?.VerticalCorrection ?? 0;
        GuideAxes? guides = null;
        if (photoPlanes != null && planar && orientFromPhoto)
        {
            var down = Screen(origin + vertical * origin.Z * .025f) - center;
            var verticalAngle = MathF.Atan2(down.Y, down.X);
            var projectedHeight = height * down.Length / (origin.Z * .025f);
            guides = GuideFrame(photoPlanes, center, horizontalAngle, verticalAngle, width * derivative, projectedHeight);
            if (guides is { } axes) roll = axes.Horizontal.Angle - horizontalAngle;
        }
        // Lift an image direction onto the estimated tangent plane. The second
        // axis stays orthogonal in 3D even when the projected axes are skewed.
        h = Lift(horizontalAngle + roll);
        if (h == Vector3.Zero) return null;
        vertical = Down(normal, h);
        var downStep = Screen(origin + vertical * origin.Z * .025f) - center;
        var physicalVertical = MathF.Atan2(downStep.Y, downStep.X);
        if (guides is { } fittedAxes) verticalCorrection = Math.Clamp(fittedAxes.Vertical.Angle - physicalVertical, -.21f, .21f);
        var guidedVertical = Lift(physicalVertical + verticalCorrection);
        if (guidedVertical != Vector3.Zero && MathF.Abs(Vector3.Dot(h, guidedVertical)) < .27f) vertical = guidedVertical;
        var manualScale = previous?.ManualScale ?? 1;
        var manualAngle = previous?.ManualAngle ?? 0;
        if (manualAngle != 0)
        {
            var rotation = Quaternion.CreateFromAxisAngle(normal, -manualAngle * (MathF.PI / 180));
            h = Vector3.Transform(h, rotation);
            vertical = Vector3.Transform(vertical, rotation);
        }

        Vector3 Lift(float angle)
        {
            var ray = Ray(center + new SKPoint(MathF.Cos(angle) * 8, MathF.Sin(angle) * 8));
            var denominator = Vector3.Dot(normal, ray);
            return MathF.Abs(denominator) < .01f ? default : Normalize(ray * (Vector3.Dot(origin, normal) / denominator) - origin);
        }
        if (!planar && FitFaces(documentPoint, center, origin, normal, h, vertical, width, height, roll, width * derivative, photoPlanes) is { } faces)
            return faces with { VerticalCorrection = verticalCorrection, ManualScale = manualScale, ManualAngle = manualAngle };
        var positions = new SKPoint[Side * Side];
        var alpha = new byte[positions.Length];
        var chart = new SurfacePoint[positions.Length];
        var deltaX = width / (Side - 1);
        var deltaY = height / (Side - 1);
        chart[Mid * Side + Mid] = new(origin, normal);
        if (!planar)
        {
            for (var direction = -1; direction <= 1; direction += 2)
                for (var y = Mid + direction; y >= 0 && y < Side; y += direction)
                    chart[y * Side + Mid] = Advance(chart[(y - direction) * Side + Mid], vertical, direction * deltaY);
        }
        var visible = 0;
        for (var y = 0; y < Side; y++)
        {
            if (!planar)
                for (var direction = -1; direction <= 1; direction += 2)
                    for (var x = Mid + direction; x >= 0 && x < Side; x += direction)
                        chart[y * Side + x] = Advance(chart[y * Side + x - direction], h, direction * deltaX);
            for (var x = 0; x < Side; x++)
            {
                var i = y * Side + x;
                var planarPoint = origin + h * ((x - Mid) * deltaX) + vertical * ((y - Mid) * deltaY);
                var world = planar ? planarPoint : Vector3.Lerp(planarPoint, chart[i].Position, curvature);
                if (!float.IsFinite(world.Z) || world.Z <= 0) return null;
                var pixel = Screen(world);
                positions[i] = toDocument.MapPoint(pixel);
                alpha[i] = Visibility(pixel, world, planar ? normal : chart[i].Normal);
                if (alpha[i] > 100) visible++;
            }
        }
        if (visible < positions.Length * .26f) return null;
        if (!planar && !Unfold(positions, chart, alpha, inverse)) return null;
        return new(documentPoint, width, height, roll, planar, positions, alpha,
            VerticalCorrection: verticalCorrection, ManualScale: manualScale, ManualAngle: manualAngle, VisibilityVersion: 1);
    }

    private bool Unfold(SKPoint[] points, SurfacePoint[] chart, byte[] coverage, SKMatrix inverse)
    {
        var outline = new MockupQuad(points[0], points[Side - 1], points[^1], points[^Side]);
        if (!outline.IsValid) return false;
        var basis = outline.Matrix;
        var winding = MathF.Sign(Cross(outline.TopRight - outline.TopLeft, outline.BottomLeft - outline.TopLeft));
        var correction = new bool[points.Length];
        for (var pass = 0; pass < 7; pass++)
        {
            Array.Clear(correction);
            var folded = false;
            for (var y = 0; y < Side - 1; y++)
            for (var x = 0; x < Side - 1; x++)
            {
                var a = y * Side + x;
                var b = a + 1;
                var c = a + Side;
                var d = c + 1;
                if (Cross(points[b] - points[a], points[d] - points[a]) * winding > .01f &&
                    Cross(points[d] - points[a], points[c] - points[a]) * winding > .01f) continue;
                folded = true;
                correction[a] = correction[b] = correction[c] = correction[d] = true;
            }
            if (!folded) return true;
            for (var y = 0; y < Side; y++)
            for (var x = 0; x < Side; x++)
            {
                var i = y * Side + x;
                if (!correction[i] || (x == Mid && y == Mid)) continue;
                var regular = basis.MapPoint(x / (float)(Side - 1), y / (float)(Side - 1));
                points[i] += MockupSurfaceDetails.Scale(regular - points[i], .59f);
                var measured = inverse.MapPoint(points[i]);
                coverage[i] = Visibility(measured, Ray(measured) * chart[i].Position.Z, chart[i].Normal);
            }
        }
        return false;

        static float Cross(SKPoint a, SKPoint b) => a.X * b.Y - a.Y * b.X;
    }

    private readonly record struct SurfacePoint(Vector3 Position, Vector3 Normal);
    private static Vector3 Normalize(Vector3 value) => value.LengthSquared() > 1e-8f ? Vector3.Normalize(value) : default;
    private static Vector3 Down(Vector3 n, Vector3 h)
    {
        var p = Normalize(Vector3.Cross(n, h));
        return p.Y < 0 ? -p : p;
    }
    private Vector3 Ray(SKPoint p) => new((p.X - map.Width * .5f) / map.Focal, (p.Y - map.Height * .5f) / map.Focal, 1);
    private SKPoint Screen(Vector3 p) => new(map.Width * .5f + map.Focal * p.X / p.Z, map.Height * .5f + map.Focal * p.Y / p.Z);

    private SurfacePoint Advance(SurfacePoint last, Vector3 axis, float length)
    {
        var tangent = Normalize(axis - last.Normal * Vector3.Dot(axis, last.Normal));
        var predicted = last.Position + (tangent == Vector3.Zero ? axis : tangent) * length;
        if (predicted.Z <= 0 || !Measure(Screen(predicted), out var actual, out var normal) ||
            MathF.Abs(actual.Z - predicted.Z) > Math.Max(last.Position.Z * .034f, MathF.Abs(length) * 1.3f) ||
            Vector3.Dot(normal, last.Normal) < .58f)
            return new(predicted, last.Normal);
        // Large depth jumps are rejected above. Normals carry the tangent
        // between consecutive samples even if the model's depth is noisy.
        return new(Vector3.Lerp(predicted, actual, .54f), Normalize(Vector3.Lerp(last.Normal, normal, .67f)));
    }

    private float Curvature(Vector3 origin, Vector3 n, Vector3 h, Vector3 v, float width, float height)
    {
        Span<float> deviation = stackalloc float[25];
        var index = 0;
        for (var y = -2; y <= 2; y++)
        for (var x = -2; x <= 2; x++)
        {
            var p = origin + h * (width * x * .205f) + v * (height * y * .205f);
            deviation[index++] = Measure(Screen(p), out var actual, out var normal)
                ? MathF.Max(MathF.Abs(Vector3.Dot(actual - origin, n)) / (origin.Z * .017f),
                    (1 - Vector3.Dot(normal, n)) / .034f)
                : 3;
        }
        deviation.Sort();
        return Ramp(1, 1.8f, deviation[19]);
    }

    private byte Visibility(SKPoint pixel, Vector3 expected, Vector3 normal) =>
        (byte)MathF.Round(255 * Ramp(-.42f, .42f, VisibilityField(pixel, expected, normal)));

    // Confidence in the fitted surface is not opacity. Clipping requires a
    // spatially supported depth contradiction, not a residual at one vertex.
    private float VisibilityField(SKPoint pixel, Vector3 expected, Vector3 normal)
    {
        if (!(pixel.X >= 0 && pixel.Y >= 0 && pixel.X < map.Width && pixel.Y < map.Height)) return -1;
        var cx = (int)pixel.X;
        var cy = (int)pixel.Y;
        var centerDepth = map.Depth[cy * map.Width + cx];
        var plane = Vector3.Dot(normal, expected);
        float weight = 0, exposed = 0;
        for (var y = Math.Max(0, cy - 1); y <= Math.Min(map.Height - 1, cy + 1); y++)
        for (var x = Math.Max(0, cx - 1); x <= Math.Min(map.Width - 1, cx + 1); x++)
        {
            var index = y * map.Width + x;
            var depth = map.Depth[index];
            var dx = x + .5f - pixel.X;
            var dy = y + .5f - pixel.Y;
            var importance = 1 / (.65f + dx * dx + dy * dy);
            var ray = Ray(new SKPoint(x + .5f, y + .5f));
            var slope = Vector3.Dot(normal, ray);
            var predicted = MathF.Abs(slope) > .08f ? plane / slope : expected.Z;
            var relative = (depth - predicted) / predicted;
            var observed = Normal(index);
            var agreement = MathF.Abs(Vector3.Dot(observed, normal));
            // The far limit recognizes the background of a silhouette; the near
            // limit recognizes an intervening surface even when parallel.
            var obstruction = depth <= 0
                ? 1
                : Math.Max(
                    Ramp(.085f, .133f, -relative),
                    Ramp(.145f, .23f, relative) * Math.Max(1 - Ramp(.81f, .95f, agreement), Ramp(.14f, .22f, relative)));
            // An isolated invalid or wildly different sample is not an edge.
            if (centerDepth > 0 && depth <= 0) obstruction *= .73f;
            exposed += importance * (1 - obstruction);
            weight += importance;
        }
        return 2 * (exposed / weight - .49f);
    }

    private static float Ramp(float a, float b, float x)
    {
        var t = Math.Clamp((x - a) / (b - a), 0, 1);
        return t * t * (3 - 2 * t);
    }

    private bool Measure(SKPoint pixel, out Vector3 point, out Vector3 normal)
    {
        point = normal = default;
        if (!(pixel.X >= 0 && pixel.Y >= 0 && pixel.X < map.Width && pixel.Y < map.Height)) return false;
        var cx = (int)pixel.X;
        var cy = (int)pixel.Y;
        var source = cy * map.Width + cx;
        var reference = map.Depth[source];
        if (!(reference > 0 && float.IsFinite(reference))) return false;
        var n = Normal(source);
        if (n.LengthSquared() < .3f) return false;
        float depth = 0, mass = 0;
        for (var y = Math.Max(0, cy - 2); y <= Math.Min(map.Height - 1, cy + 2); y++)
        for (var x = Math.Max(0, cx - 2); x <= Math.Min(map.Width - 1, cx + 2); x++)
        {
            var i = y * map.Width + x;
            var z = map.Depth[i];
            var nn = Normal(i);
            if (z <= 0 || MathF.Abs(z - reference) > reference * .023f || Vector3.Dot(n, nn) < .59f) continue;
            var dx = x + .5f - pixel.X;
            var dy = y + .5f - pixel.Y;
            var weight = 1 / (1 + dx * dx + dy * dy);
            depth += z * weight;
            normal += nn * weight;
            mass += weight;
        }
        if (mass <= 0) return false;
        point = Ray(pixel) * (depth / mass);
        normal = Normalize(normal);
        return normal != Vector3.Zero;
    }

    private Vector3 Normal(int i) => new(map.Normal[i * 3], map.Normal[i * 3 + 1], map.Normal[i * 3 + 2]);

}
