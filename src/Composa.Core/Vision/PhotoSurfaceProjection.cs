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
        byte[]? photoPlanes = null, bool orientFromPhoto = true) =>
        Fit(documentPoint, imageWidth, aspect, previous, photoPlanes, orientFromPhoto, allowReducedPlacement: previous == null);

    internal PhotoSurfaceMesh? Fit(SKPoint documentPoint, float imageWidth, float aspect, PhotoSurfaceMesh? previous,
        byte[]? photoPlanes, bool orientFromPhoto, bool allowReducedPlacement, bool? cylinderAlongArtworkWidth = null)
    {
        if (!toDocument.TryInvert(out var inverse)) return null;
        var center = inverse.MapPoint(documentPoint);
        if (!Measure(center, out var origin, out var normal))
            return allowReducedPlacement && MeasureNearby(center, out origin, out normal)
                ? LocalPatch(toDocument.MapPoint(Screen(origin)), inverse, origin, normal, imageWidth, aspect, previous) : null;

        PhotoSurfaceMesh? Fallback() => allowReducedPlacement
            ? LocalPatch(documentPoint, inverse, origin, normal, imageWidth, aspect, previous) : null;
        // The same receiver supplies the generator and radial section throughout a drag.
        // A failed hit must not replace it with a different local tangent.
        if (!allowReducedPlacement && previous is { Cylinder: { } held } && previous.CylinderMap?.TryGetTarget(out var fittedMap) == true && ReferenceEquals(fittedMap, map))
            return held.At(center, map, origin, normal, normalAgreement: .72f) is { } hit
                ? ProjectRoundSurface(hit, documentPoint, origin.Z, previous.WorldWidth, previous.WorldHeight,
                    previous.ManualScale, previous.ManualAngle, previous.ReferenceDepthRatio, 0, previous.CylinderAlongArtworkWidth)
                : null;

        var h = Normalize(ViewX - normal * Vector3.Dot(normal, ViewX));
        if (h == Vector3.Zero) return Fallback();
        var nearPixel = Screen(origin + h * origin.Z * .025f);
        var axis = nearPixel - center;
        if (axis.Length < .55f) return Fallback();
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
        if (photoPlanes != null && curvature < .6f && orientFromPhoto)
        {
            var down = Screen(origin + vertical * origin.Z * .025f) - center;
            var verticalAngle = MathF.Atan2(down.Y, down.X);
            var projectedHeight = height * down.Length / (origin.Z * .025f);
            guides = GuideFrame(photoPlanes, center, horizontalAngle, verticalAngle, width * derivative, projectedHeight);
            if (guides is { } axes) roll = axes.Horizontal.Angle - horizontalAngle;
            else if (MaterialHeading(photoPlanes, center, horizontalAngle, imageWidth) is { } heading)
                roll = heading - horizontalAngle;
        }
        if (curvature < .80f && (guides.HasValue || previous is { Planar: true } && previous.Anchor == documentPoint))
            planar = true;
        // Lift an image direction onto the estimated tangent plane. The second
        // axis stays orthogonal in 3D even when the projected axes are skewed.
        h = Lift(horizontalAngle + (previous?.ManualAngle is null or 0 ? roll : 0));
        if (h == Vector3.Zero) return Fallback();
        vertical = Down(normal, h);
        var downStep = Screen(origin + vertical * origin.Z * .025f) - center;
        var physicalVertical = MathF.Atan2(downStep.Y, downStep.X);
        if (guides is { } fittedAxes) verticalCorrection = Math.Clamp(fittedAxes.Vertical.Angle - physicalVertical, -.21f, .21f);
        var guidedVertical = Lift(physicalVertical + verticalCorrection);
        if (previous?.ManualAngle is null or 0 && guidedVertical != Vector3.Zero && MathF.Abs(Vector3.Dot(h, guidedVertical)) < .27f) vertical = guidedVertical;
        var manualScale = previous?.ManualScale ?? 1;
        var manualAngle = previous?.ManualAngle ?? 0;
        if (manualAngle != 0)
        {
            var rotation = Quaternion.CreateFromAxisAngle(normal, -manualAngle * (MathF.PI / 180));
            h = Vector3.Transform(h, rotation);
            vertical = Vector3.Transform(vertical, rotation);
            if (roll != 0)
            {
                // The guide angle and the editor angle share the image-space reference.
                h = Lift(horizontalAngle + manualAngle * MathF.PI / 180);
                vertical = Down(normal, h);
            }
        }

        Vector3 Lift(float angle)
        {
            var ray = Ray(center + new SKPoint(MathF.Cos(angle) * 8, MathF.Sin(angle) * 8));
            var denominator = Vector3.Dot(normal, ray);
            return MathF.Abs(denominator) < .01f ? default : Normalize(ray * (Vector3.Dot(origin, normal) / denominator) - origin);
        }
        // A closed axial receiver constrains its camera independently of the
        // artwork footprint. Resolve it before the local chart classification.
        if (photoPlanes?.Length == 8 + 3 * map.Width * map.Height &&
            (ReceiverFromOutline(center, photoPlanes)?.At(center, map, origin, normal) ??
             CylindricalWall(center, origin, normal, photoPlanes)) is { } calibrated &&
            !HasConcentratedTurn(center, origin, calibrated.Axis, Math.Max(imageWidth, width * derivative) * .65f) &&
            ProjectRound(calibrated) is { } fittedReceiver)
            return fittedReceiver;
        var crease = false;
        var faces = !planar ? FitFaces(documentPoint, center, origin, normal, h, vertical, width, height,
            roll, width * derivative, photoPlanes, previous == null, imageWidth, out crease) : null;
        if (faces != null && (crease || faces.Atlas?.FaceCount > 2))
            return FaceSettings(faces);
        var support = imageWidth > 0 ? imageWidth : width * derivative / manualScale;
        var rounded = FitRoundSurface(center, origin, normal, support, photoPlanes);
        rounded ??= FitStraightCylinder(center, origin, normal, support);
        if (rounded == null && allowReducedPlacement)
            rounded = FitRoundSurface(center, origin, normal, support, photoPlanes, local: true);
        if (faces != null && (rounded == null || rounded.Value.Sphere))
            return FaceSettings(faces);
        if (rounded is { } surface &&
            ProjectRound(surface) is { } projected)
            return projected;
        if (faces != null) return FaceSettings(faces);

        PhotoSurfaceMesh? ProjectRound(RoundSurface surface)
        {
            var ratio = previous?.ReferenceDepthRatio ?? 0;
            var initialSpan = previous == null && map.ModelSha256 == PanoramaExperiment.ModelSha256 ? imageWidth : 0;
            var alongWidth = previous?.CylinderAlongArtworkWidth ?? cylinderAlongArtworkWidth;
            var result = ProjectRoundSurface(surface, documentPoint, origin.Z, width, height, manualScale, manualAngle, ratio,
                initialSpan, alongWidth);
            if (result != null || !allowReducedPlacement) return result;
            // Reduce the footprint on the same receiver when a silhouette or
            // an occluder leaves too little of an oversized chart visible.
            foreach (var scale in new[] { .65f, .42f, .28f })
                if (ProjectRoundSurface(surface, documentPoint, origin.Z, width * scale, height * scale,
                    manualScale, manualAngle, ratio, initialSpan * scale, alongWidth) is { } compact) return compact;
            return null;
        }

        PhotoSurfaceMesh FaceSettings(PhotoSurfaceMesh mesh) =>
            mesh with { VerticalCorrection = verticalCorrection, ManualScale = manualScale, ManualAngle = manualAngle };

        if (curvature > .80f)
        {
            var macro = SheetNormal(center, origin, normal, Math.Max(imageWidth, width * derivative / manualScale));
            var across = Normalize(ViewX - macro * macro.X);
            var turn = manualAngle != 0 ? manualAngle * MathF.PI / 180 : roll;
            h = Vector3.Transform(across, Quaternion.CreateFromAxisAngle(macro, -turn));
            vertical = Down(macro, h);
            if (previous == null)
            {
                var macroStep = Screen(origin + across * origin.Z * .025f) - center;
                width = imageWidth * origin.Z * .025f / Math.Max(.55f, macroStep.Length);
                height = width / Math.Clamp(aspect, .16f, 7f);
            }
        }
        if (previous == null && !planar && guides == null && Math.Abs(roll) > .02f)
        {
            // When texture supplies the sheet axes, lift the initial screen
            // rectangle into that frame. Preserve its aspect and both lifted extents.
            var extentX = 0f;
            var extentY = 0f;
            foreach (var sx in new[] { -.5f, .5f })
                foreach (var sy in new[] { -.5f, .5f })
                {
                    var ray = Ray(center + new SKPoint(imageWidth * sx, imageWidth * sy / aspect));
                    var denom = Vector3.Dot(normal, ray);
                    if (Math.Abs(denom) < .1f) continue;
                    var delta = ray * (Vector3.Dot(normal, origin) / denom) - origin;
                    extentX = Math.Max(extentX, 2 * Math.Abs(Vector3.Dot(delta, h)));
                    extentY = Math.Max(extentY, 2 * Math.Abs(Vector3.Dot(delta, vertical)));
                }
            var fit = Math.Clamp(Math.Max(extentX / width, extentY / height), 1, 2);
            width *= fit;
            height *= fit;
        }
        var positions = new SKPoint[Side * Side];
        var alpha = new byte[positions.Length];
        var chart = new SurfacePoint[positions.Length];
        var deltaX = width / (Side - 1);
        var deltaY = height / (Side - 1);
        if (!planar) TraceSurface(chart, new(origin, normal), h, vertical, deltaX, deltaY);
        var visible = 0;
        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                var i = y * Side + x;
                var planarPoint = origin + h * ((x - Mid) * deltaX) + vertical * ((y - Mid) * deltaY);
                var world = planar ? planarPoint : Vector3.Lerp(planarPoint, chart[i].Position, curvature);
                if (!float.IsFinite(world.Z) || world.Z <= 0) return Fallback();
                var pixel = Screen(world);
                positions[i] = toDocument.MapPoint(pixel);
                alpha[i] = Visibility(pixel, world, planar ? normal : chart[i].Normal);
                if (alpha[i] > 100) visible++;
            }
        }
        if (photoPlanes != null && curvature > .8f && manualAngle == 0 && Oscillates(chart))
            RegisterMaterialRow(positions, chart, alpha, photoPlanes, inverse);
        if (visible < positions.Length * .26f || !(planar
            ? new MockupQuad(positions[0], positions[Side - 1], positions[^1], positions[^Side]).IsValid
            : Unfold(positions, chart, alpha, inverse))) return Fallback();
        return new(documentPoint, width, height, roll, planar, positions, alpha,
            VerticalCorrection: verticalCorrection, ManualScale: manualScale, ManualAngle: manualAngle, VisibilityVersion: 1);
    }

    private PhotoSurfaceMesh? LocalPatch(SKPoint anchor, SKMatrix inverse, Vector3 origin, Vector3 normal,
        float imageWidth, float aspect, PhotoSurfaceMesh? previous)
    {
        var view = Normalize(origin);
        if (Vector3.Dot(normal, view) > 0) normal = -normal;
        // Near a silhouette the exact tangent can project to a line.
        if (Vector3.Dot(normal, view) > -.30f) normal = Normalize(normal - view * .45f);
        var h = Normalize(ViewX - normal * normal.X);
        var v = Down(normal, h);
        var angle = previous?.ManualAngle ?? 0;
        var rotation = Quaternion.CreateFromAxisAngle(normal, -angle * MathF.PI / 180);
        h = Vector3.Transform(h, rotation);
        v = Vector3.Transform(v, rotation);
        var width = Math.Clamp(imageWidth * .42f, 12, 42) * origin.Z / map.Focal;
        var height = width / Math.Clamp(aspect, .16f, 7f);
        var scale = previous?.ManualScale ?? 1;
        var curvature = Curvature(origin, normal, h, v, width, height);
        if (curvature > .002f && Build(curved: true) is { } fitted) return fitted;
        return Build(curved: false);

        PhotoSurfaceMesh? Build(bool curved)
        {
            var points = new SKPoint[Side * Side];
            var alpha = new byte[points.Length];
            var chart = new SurfacePoint[points.Length];
            var dx = width / (Side - 1);
            var dy = height / (Side - 1);
            if (curved) TraceSurface(chart, new(origin, normal), h, v, dx, dy);
            for (var y = 0; y < Side; y++)
            for (var x = 0; x < Side; x++)
            {
                var i = y * Side + x;
                var plane = origin + h * ((x - Mid) * dx) + v * ((y - Mid) * dy);
                var point = curved ? Vector3.Lerp(plane, chart[i].Position, curvature) : plane;
                if (!(point.Z > 0 && float.IsFinite(point.Z))) return null;
                var pixel = Screen(point);
                points[i] = toDocument.MapPoint(pixel);
                alpha[i] = Visibility(pixel, point, curved ? chart[i].Normal : normal);
            }
            var mesh = new PhotoSurfaceMesh(anchor, width, height, 0, !curved, points, alpha,
                ManualScale: scale, ManualAngle: angle, VisibilityVersion: 1);
            if (!mesh.Corners.IsValid || curved && !Unfold(points, chart, alpha, inverse)) return null;
            // When the click lies in a tiny depth hole, neighbouring samples establish
            // the receiver. Visibility still clips real obstructions across the patch.
            if (alpha.Any(a => a > 100)) return mesh;
            if (curved) return null;
            alpha[Mid * Side + Mid] = 255;
            return mesh;
        }
    }

    private bool MeasureNearby(SKPoint pixel, out Vector3 point, out Vector3 normal)
    {
        point = normal = default;
        if (!(pixel.X >= 0 && pixel.Y >= 0 && pixel.X < map.Width && pixel.Y < map.Height)) return false;
        var cx = (int)pixel.X;
        var cy = (int)pixel.Y;
        var limit = 4.5f * 4.5f;
        var nearest = limit;
        var depthDistance = limit;
        var nearestDepth = 0f;
        var depthPixel = pixel;
        for (var y = Math.Max(0, cy - 4); y <= Math.Min(map.Height - 1, cy + 4); y++)
        for (var x = Math.Max(0, cx - 4); x <= Math.Min(map.Width - 1, cx + 4); x++)
        {
            var sample = new SKPoint(x + .5f, y + .5f);
            var distance = (sample - pixel).LengthSquared;
            var depth = map.Depth[y * map.Width + x];
            if (!(depth > 0 && float.IsFinite(depth)) || distance >= limit) continue;
            if (distance < depthDistance)
            {
                depthDistance = distance;
                nearestDepth = depth;
                depthPixel = sample;
            }
            if (distance >= nearest || !Measure(sample, out var measured, out var n)) continue;
            nearest = distance;
            normal = n;
            point = measured;
        }
        if (point.Z > 0) return true;
        if (nearestDepth <= 0) return false;
        point = Ray(depthPixel) * nearestDepth;
        normal = -Vector3.UnitZ;
        return true;
    }

    private void TraceSurface(SurfacePoint[] chart, SurfacePoint anchor, Vector3 h, Vector3 v, float dx, float dy)
    {
        var acrossFirst = new SurfacePoint[chart.Length];
        var center = Mid * Side + Mid;
        chart[center] = acrossFirst[center] = anchor;
        TraceLine(chart, center, Side, h, v, dy);
        TraceLine(acrossFirst, center, 1, v, h, dx);
        for (var i = 0; i < Side; i++)
        {
            TraceLine(chart, i * Side + Mid, 1, v, h, dx);
            TraceLine(acrossFirst, Mid * Side + i, Side, h, v, dy);
        }
        for (var y = 0; y < Side; y++)
        for (var x = 0; x < Side; x++)
        {
            var i = y * Side + x;
            var a = chart[i];
            var b = acrossFirst[i];
            if (x == Mid || y == Mid)
            {
                // Keep the directly measured rays as fixed anchors for both sweeps.
                if (y == Mid) chart[i] = b;
                continue;
            }
            if (Math.Abs(a.Position.Z - b.Position.Z) > anchor.Position.Z * .035f ||
                Vector3.Dot(a.Normal, b.Normal) < .90f) continue;
            var midpoint = (a.Position + b.Position) * .5f;
            if (midpoint.Z > 0 && Measure(Screen(midpoint), out var point, out var normal, transport: true) &&
                Math.Abs(point.Z - midpoint.Z) <= midpoint.Z * .023f &&
                Vector3.Dot(normal, a.Normal) > .90f && Vector3.Dot(normal, b.Normal) > .90f)
                chart[i] = new(point, normal);
        }

        void TraceLine(SurfacePoint[] path, int start, int stride, Vector3 section, Vector3 axis, float step)
        {
            for (var sign = -1; sign <= 1; sign += 2)
                for (var i = 1; i <= Mid; i++)
                {
                    var next = start + i * sign * stride;
                    path[next] = Advance(path[next - sign * stride], section, axis, sign * step);
                }
        }
    }

    private bool Unfold(SKPoint[] points, SurfacePoint[] chart, byte[] coverage, SKMatrix inverse)
    {
        var outline = new MockupQuad(points[0], points[Side - 1], points[^1], points[^Side]);
        if (!outline.IsValid) return false;
        var basis = outline.Matrix;
        var winding = MathF.Sign(Cross(outline.TopRight - outline.TopLeft, outline.BottomLeft - outline.TopLeft));
        var cells = (Side - 1) * (Side - 1);
        Span<float> areas = stackalloc float[cells];
        var count = 0;
        for (var y = 0; y < Side - 1; y++)
        for (var x = 0; x < Side - 1; x++)
        {
            var (first, second) = Cell(y * Side + x);
            if (first > 0 && second > 0) areas[count++] = (first + second) * .5f;
        }
        if (count == 0) return false;
        areas[..count].Sort();
        var threshold = Math.Max(.001f, areas[count / 2] * .20f);
        var correction = new float[points.Length];
        for (var pass = 0; pass <= 7; pass++)
        {
            Array.Clear(correction);
            var folded = false;
            var impaired = false;
            for (var y = 0; y < Side - 1; y++)
            for (var x = 0; x < Side - 1; x++)
            {
                var a = y * Side + x;
                var (first, second) = Cell(a);
                var minimum = Math.Min(first, second);
                folded |= minimum <= .001f;
                if (minimum >= threshold) continue;
                impaired = true;
                for (var yy = Math.Max(0, y - 1); yy <= Math.Min(Side - 1, y + 2); yy++)
                for (var xx = Math.Max(0, x - 1); xx <= Math.Min(Side - 1, x + 2); xx++)
                {
                    var i = yy * Side + xx;
                    var weight = yy >= y && yy <= y + 1 && xx >= x && xx <= x + 1 ? .59f : .10f;
                    correction[i] = Math.Max(correction[i], weight);
                }
            }
            if (!impaired || pass == 7) return !folded;

            for (var y = 0; y < Side; y++)
            for (var x = 0; x < Side; x++)
            {
                var i = y * Side + x;
                if (correction[i] == 0 || (x == Mid && y == Mid)) continue;
                var regular = basis.MapPoint(x / (float)(Side - 1), y / (float)(Side - 1));
                points[i] += MockupSurfaceDetails.Scale(regular - points[i], correction[i]);
                var measured = inverse.MapPoint(points[i]);
                coverage[i] = Visibility(measured, Ray(measured) * chart[i].Position.Z, chart[i].Normal);
            }
        }
        return false;

        (float First, float Second) Cell(int a)
        {
            var b = a + 1;
            var c = a + Side;
            var d = c + 1;
            return (Cross(points[b] - points[a], points[d] - points[a]) * winding,
                Cross(points[d] - points[a], points[c] - points[a]) * winding);
        }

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

    private Vector3 SheetNormal(SKPoint center, Vector3 origin, Vector3 local, float pixelsWide)
    {
        var positive = Vector3.Zero;
        var negative = Vector3.Zero;
        var positiveCount = 0;
        var negativeCount = 0;
        var radius = Math.Clamp(pixelsWide * .65f, 8, Math.Min(map.Width, map.Height) * .45f);
        for (var y = -8; y <= 8; y++)
            for (var x = -8; x <= 8; x++)
            {
                if (x * x + y * y > 64 || !Measure(center + new SKPoint(x * radius / 8, y * radius / 8), out var p, out var n) ||
                    Math.Abs(p.Z - origin.Z) > .30f * origin.Z || n.Z >= 0) continue;
                if (n.X > 0) { positive += n; positiveCount++; }
                else { negative += n; negativeCount++; }
            }
        var sum = positive + negative;
        if (Math.Min(positiveCount, negativeCount) > (positiveCount + negativeCount) * .15f)
            sum = positive / positiveCount + negative / negativeCount;
        return sum.LengthSquared() > 0 ? Normalize(sum) : local;
    }

    private SurfacePoint Advance(SurfacePoint last, Vector3 sectionNormal, Vector3 axis, float length)
    {
        Vector3 Tangent(Vector3 n)
        {
            var t = Normalize(Vector3.Cross(sectionNormal, n));
            return Vector3.Dot(t, axis) < 0 ? -t : t;
        }
        var steps = Math.Clamp((int)MathF.Ceiling(Math.Abs(length) * map.Focal / (2 * last.Position.Z)), 1, 32);
        var ds = length / steps;
        var offset = Vector3.Dot(last.Position, sectionNormal);
        for (var i = 0; i < steps; i++)
        {
            var tangent = Tangent(last.Normal);
            var mid = last.Position + tangent * (.5f * ds);
            if (mid.Z > 0 && Measure(Screen(mid), out var measuredMid, out var midNormal, transport: true) &&
                Math.Abs(measuredMid.Z - mid.Z) < last.Position.Z * .035f)
                tangent = Tangent(midNormal);
            var predicted = last.Position + tangent * ds;
            if (predicted.Z <= 0 || !Measure(Screen(predicted), out var point, out var normal, transport: true) ||
                Math.Abs(point.Z - predicted.Z) > .035f * predicted.Z)
            {
                last = new(predicted, last.Normal);
                continue;
            }
            // Intersect the measured tangent plane with the section plane.
            var correction = sectionNormal - normal * Vector3.Dot(normal, sectionNormal);
            if (correction.LengthSquared() > .16f)
                point -= correction * ((Vector3.Dot(point, sectionNormal) - offset) / correction.LengthSquared());
            last = new(point, normal);
        }
        return last;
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
        return Ramp(.05f, 1.5f, deviation[19]);
    }

    private byte Visibility(SKPoint pixel, Vector3 expected, Vector3 normal) =>
        (byte)MathF.Round(255 * Ramp(-.42f, .42f, VisibilityField(pixel, expected, normal)));

    // Confidence in the fitted surface is not opacity. Clipping requires a
    // spatially supported depth contradiction, not a residual at one vertex.
    private float VisibilityField(SKPoint pixel, Vector3 expected, Vector3 normal, bool onFace = false)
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
                if (onFace && depth > 0)
                {
                    // A foreground surface with a different orientation needs less
                    // depth separation than a parallel occluder.
                    obstruction = Math.Max(obstruction, Ramp(.012f, .045f, -relative) *
                        (1 - Ramp(.74f, .92f, agreement)));
                }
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

    private bool Measure(SKPoint pixel, out Vector3 point, out Vector3 normal, bool transport = false)
    {
        point = normal = default;
        if (!(pixel.X >= 0 && pixel.Y >= 0 && pixel.X < map.Width && pixel.Y < map.Height)) return false;
        var cx = (int)pixel.X;
        var cy = (int)pixel.Y;
        var source = cy * map.Width + cx;
        var reference = map.Depth[source];
        if (!(reference > 0 && float.IsFinite(reference))) return false;
        var n = Normal(source);
        if (!(n.LengthSquared() is >= .3f and < 4)) return false;
        float depth = 0, mass = 0;
        for (var y = Math.Max(0, cy - 2); y <= Math.Min(map.Height - 1, cy + 2); y++)
            for (var x = Math.Max(0, cx - 2); x <= Math.Min(map.Width - 1, cx + 2); x++)
            {
                var i = y * map.Width + x;
                var z = map.Depth[i];
                var nn = Normal(i);
                var relative = (z - reference) / reference;
                var agreement = Vector3.Dot(n, nn);
                if (!(z > 0 && MathF.Abs(relative) <= .023f && agreement >= .59f)) continue;
                var dx = x + .5f - pixel.X;
                var dy = y + .5f - pixel.Y;
                var weight = 1 / (1 + dx * dx + dy * dy);
                if (transport)
                    weight *= MathF.Exp(-.5f * relative * relative / (.009f * .009f)) * agreement * agreement;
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
