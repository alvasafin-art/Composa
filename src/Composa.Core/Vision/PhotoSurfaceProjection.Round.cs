using System.Numerics;
using Composa.Model;
using SkiaSharp;

namespace Composa.Vision;

internal sealed partial class PhotoSurfaceProjection
{
    // Printed parallels constrain a sphere's axis independently of its silhouette.
    // A cone/cylinder has a measurable axis: its normals lie on a small circle.
    internal readonly record struct RoundSurface(bool Sphere, Vector3 Axis, Vector3 AnchorNormal, float Radius, float Slope, Vector3 Origin, AxialReceiver? Receiver = null);

    private RoundSurface? FitRoundSurface(SKPoint center, Vector3 origin, Vector3 normal, float pixelsWide, byte[]? rgb,
        bool local = false)
    {
        const int span = 17;
        if (Math.Min(map.Width, map.Height) < 24) return null;
        var step = Math.Clamp(pixelsWide * (local ? .43f : .85f) / 8, local ? 1 : 2,
            Math.Max(2, Math.Min(map.Width, map.Height) / 28f));
        var samples = new List<SurfacePoint>(span * span);
        var seen = new bool[span * span];
        var queue = new Queue<(int X, int Y, SurfacePoint Point, int Pixel)>();
        queue.Enqueue((8, 8, new(origin, normal), (int)center.Y * map.Width + (int)center.X));
        seen[8 * span + 8] = true;
        var area = map.Width * map.Height;
        var hasColor = rgb?.Length == 8 + 3 * area;
        while (queue.TryDequeue(out var item))
        {
            samples.Add(item.Point);
            Visit(item.X - 1, item.Y);
            Visit(item.X + 1, item.Y);
            Visit(item.X, item.Y - 1);
            Visit(item.X, item.Y + 1);

            void Visit(int x, int y)
            {
                if ((uint)x >= span || (uint)y >= span || seen[y * span + x]) return;
                var screen = center + new SKPoint((x - 8) * step, (y - 8) * step);
                if (!Measure(screen, out var p, out var n) || Vector3.Dot(n, normal) < .28f ||
                    MathF.Abs(p.Z - origin.Z) > origin.Z * .25f || Vector3.Dot(n, item.Point.Normal) < .88f) return;
                var index = (int)screen.Y * map.Width + (int)screen.X;
                var delta = p - item.Point.Position;
                if (Vector3.Dot(n, item.Point.Normal) < .96f && Vector3.Dot(delta, n - item.Point.Normal) < 0) return;
                var edge = false;
                for (var channel = 0; hasColor && channel < 3; channel++)
                {
                    var offset = 8 + channel * area;
                    edge |= Math.Abs(rgb![offset + item.Pixel] - rgb[offset + index]) > 36;
                }
                // A printed edge alone is permeable. Stop if depth also leaves the local tangent plane.
                if (MathF.Abs(Vector3.Dot(delta, item.Point.Normal)) > origin.Z * (edge ? .012f : .026f)) return;
                seen[y * span + x] = true;
                queue.Enqueue((x, y, new(p, n), index));
            }
        }
        if (samples.Count < (local ? 45 : 65)) return null;

        var mean = Vector3.Zero;
        foreach (var sample in samples) mean += sample.Normal;
        mean /= samples.Count;
        var normalVariance = 1 - mean.LengthSquared();
        if (normalVariance < (local ? .009f : .017f)) return null;
        var scale = step * 8 * origin.Z / map.Focal;
        var poleAtAnchor = Down(normal, Normalize(ViewX - normal * normal.X));
        var sphere = local ? null : Estimate(true, poleAtAnchor, 0, .065f);
        if (sphere is { } measured) return OrientSphere(measured, rgb);

        if (!local && rgb != null && hasColor && Estimate(true, poleAtAnchor, 0, .45f) != null &&
            FitSphereSilhouette(center, origin, samples, rgb, poleAtAnchor) is { } sphericalOutline)
            return OrientSphere(sphericalOutline, rgb);

        var axis = LeastVarianceAxis(samples.Select(s => s.Normal), mean);
        if (axis == default) return null;
        if (axis.Y < 0) axis = -axis;
        var tilt = Vector3.Dot(mean, axis);
        if (MathF.Abs(tilt) > .73f ||
            samples.Average(s => MathF.Pow(Vector3.Dot(s.Normal - mean, axis), 2)) > (local ? .004f : .002f)) return null;
        return HasConcentratedTurn(center, origin, axis, step * 8)
            ? null : Estimate(false, axis, -tilt / MathF.Sqrt(1 - tilt * tilt), local ? .22f : .18f);

        RoundSurface? Estimate(bool isSphere, Vector3 axis, float slope, float tolerance)
        {
            var radial = isSphere ? normal : Normalize(normal - axis * Vector3.Dot(normal, axis));
            float sum = 0, variance = 0, energy = 0;
            foreach (var sample in samples)
            {
                var delta = sample.Position - origin;
                var direction = sample.Normal;
                if (!isSphere)
                {
                    direction = Normalize(direction - axis * Vector3.Dot(direction, axis));
                    var along = Vector3.Dot(delta, axis);
                    delta -= along * (axis + slope * direction);
                }
                var change = direction - radial;
                sum += Vector3.Dot(change, delta);
                variance += change.LengthSquared();
                energy += delta.LengthSquared();
            }
            if (variance < samples.Count * .012f) return null;
            var radius = sum / variance;
            var residual = MathF.Max(0, energy - radius * sum) / samples.Count;
            return radius > scale * .22f && radius < scale * 7 && residual < scale * scale * tolerance * tolerance
                ? new(isSphere, axis, normal, radius, slope, origin) : null;
        }
    }

    private RoundSurface? FitStraightCylinder(SKPoint center, Vector3 origin, Vector3 normal, float pixelsWide)
    {
        var reach = Math.Clamp(pixelsWide * .48f, 12, Math.Max(12, Math.Min(map.Width, map.Height) / 7f));
        var stride = Math.Max(2, (int)(reach / 12));
        var samples = new List<SurfacePoint>();
        var minX = Math.Max(0, (int)(center.X - reach));
        var minY = Math.Max(0, (int)(center.Y - reach * .65f));
        var maxX = Math.Min(map.Width - 1, (int)(center.X + reach));
        var maxY = Math.Min(map.Height - 1, (int)(center.Y + reach * .65f));
        for (var y = minY; y <= maxY; y += stride)
        for (var x = minX; x <= maxX; x += stride)
        {
            var i = y * map.Width + x;
            var z = map.Depth[i];
            if (!(z > 0) || Math.Abs(z - origin.Z) > .13f * origin.Z) continue;
            var n = Normalize(Normal(i));
            if (Vector3.Dot(n, normal) < .55f) continue;
            samples.Add(new(Ray(new(x + .5f, y + .5f)) * z, n));
        }
        if (samples.Count < 96) return null;

        // A straight cylinder's normals lie in a plane through zero. A centered
        // fit can mistake a narrow visible arc for a small section of a cone.
        var axis = LeastVarianceAxis(samples.Select(point => point.Normal), Vector3.Zero);
        if (axis == Vector3.Zero) return null;
        var inliers = samples.Where(point => Math.Abs(Vector3.Dot(point.Normal, axis)) < .16f).ToArray();
        if (inliers.Length < samples.Count * .78f) return null;
        axis = LeastVarianceAxis(inliers.Select(point => point.Normal), Vector3.Zero);
        if (axis == Vector3.Zero || Math.Abs(Vector3.Dot(axis, normal)) > .14f ||
            HasConcentratedTurn(center, origin, axis, reach * .65f)) return null;

        var mean = inliers.Aggregate(Vector3.Zero, (sum, point) => sum + point.Normal) / inliers.Length;
        var variation = 1 - mean.LengthSquared();
        var axialVariation = inliers.Average(point => MathF.Pow(Vector3.Dot(point.Normal, axis), 2));
        // An asymmetric shell can fit a circle across one strip while still curving along the generator.
        if (axialVariation > .018f * variation) return null;

        var radial = Perpendicular(normal);
        float numerator = 0, denominator = 0, pointEnergy = 0;
        foreach (var sample in inliers)
        {
            var change = Perpendicular(sample.Normal) - radial;
            var delta = sample.Position - origin;
            delta -= axis * Vector3.Dot(delta, axis);
            numerator += Vector3.Dot(change, delta);
            denominator += change.LengthSquared();
            pointEnergy += delta.LengthSquared();
        }
        if (denominator < inliers.Length * .022f) return null;
        var radius = numerator / denominator;
        var spread = reach * origin.Z / map.Focal;
        var residual = Math.Max(0, (pointEnergy - radius * numerator) / inliers.Length);
        return radius > .38f * spread && radius < 4 * spread && residual < .024f * radius * radius
            ? new(false, axis, radial, radius, 0, origin) : null;

        Vector3 Perpendicular(Vector3 direction) => Normalize(direction - axis * Vector3.Dot(direction, axis));
    }

    // A box has two low-curvature plateaus separated by a short angular transition.
    // Compare changes in azimuth per unit of measured arc length across its putative axis.
    private bool HasConcentratedTurn(SKPoint center, Vector3 origin, Vector3 axis, float radius)
    {
        var along = Screen(origin + axis * (.025f * origin.Z)) - Screen(origin);
        if (along.Length < .01f || radius < 6) return false;
        var across = new SKPoint(along.Y / along.Length, -along.X / along.Length);
        Span<float> angles = stackalloc float[16];
        Span<float> lengths = stackalloc float[16];
        var last = default(Vector3);
        var radial = default(Vector3);
        for (var i = 0; i <= angles.Length; i++)
        {
            var offset = radius * (i - 8) / 8f;
            var p = center + new SKPoint(across.X * offset, across.Y * offset);
            if (!Measure(p, out var point, out var n) || Math.Abs(point.Z - origin.Z) > origin.Z * .20f) return false;
            var next = Normalize(n - axis * Vector3.Dot(n, axis));
            if (next == Vector3.Zero) return false;
            if (i > 0)
            {
                var delta = point - last;
                lengths[i - 1] = (delta - axis * Vector3.Dot(delta, axis)).Length();
                angles[i - 1] = MathF.Atan2(Vector3.Dot(Vector3.Cross(radial, next), axis), Vector3.Dot(radial, next));
            }
            last = point;
            radial = next;
        }

        var totalTurn = Turn(angles);
        if (Math.Abs(totalTurn) < .28f) return false;
        for (var i = 3; i <= angles.Length - 7; i++)
        {
            var middle = Math.Abs(Turn(angles.Slice(i, 4)));
            if (middle < .65f * Math.Abs(totalTurn)) continue;
            var rate = middle / Math.Max(1e-6f, Turn(lengths.Slice(i, 4)));
            if (Variation(angles[..i]) < rate * .30f * Turn(lengths[..i]) &&
                Variation(angles[(i + 4)..]) < rate * .30f * Turn(lengths[(i + 4)..]))
                return true;
        }
        return false;

        static float Turn(ReadOnlySpan<float> values)
        {
            var sum = 0f;
            foreach (var value in values) sum += value;
            return sum;
        }

        static float Variation(ReadOnlySpan<float> values)
        {
            var sum = 0f;
            foreach (var value in values) sum += Math.Abs(value);
            return sum;
        }
    }

    private RoundSurface OrientSphere(RoundSurface sphere, byte[]? rgb)
    {
        if (rgb == null || rgb.Length != 8 + 3 * map.Width * map.Height) return sphere;
        var center = sphere.Origin - sphere.Radius * sphere.AnchorNormal;
        var area = map.Width * map.Height;
        var normals = new Vector3[area];
        var mask = new sbyte[area];
        int Luma(int i) => (rgb[8 + i] * 54 + rgb[8 + area + i] * 183 + rgb[8 + 2 * area + i] * 19) >> 8;
        const int reach = 5;
        for (var y = reach; y < map.Height - reach; y++)
            for (var x = reach; x < map.Width - reach; x++)
            {
                var ray = Ray(new SKPoint(x + .5f, y + .5f));
                var t = Vector3.Dot(ray, center);
                var disc = t * t - ray.LengthSquared() * (center.LengthSquared() - sphere.Radius * sphere.Radius);
                if (disc <= .16f * sphere.Radius * sphere.Radius) continue;
                var z = (t - MathF.Sqrt(disc)) / ray.LengthSquared();
                var i = y * map.Width + x;
                if (Math.Abs(z - map.Depth[i]) > .10f * z) continue;
                var surround = 0;
                for (var dy = -reach; dy <= reach; dy += reach)
                    for (var dx = -reach; dx <= reach; dx += reach)
                        surround += Luma(i + dy * map.Width + dx);
                var contrast = Luma(i) - surround / 9;
                if (Math.Abs(contrast) < 6) continue;
                mask[i] = (sbyte)Math.Sign(contrast);
                normals[i] = Normalize(ray * z - center);
            }
        // Points on a printed parallel share a plane in normal space. Fit
        // individual stripes first, so the spacing between stripes is immaterial.
        var bands = new List<(Vector3 Pole, float Distance, int Count)>();
        var queue = new Queue<int>();
        var samples = new List<Vector3>();
        for (var seed = 0; seed < area; seed++)
        {
            var sign = mask[seed];
            if (sign == 0) continue;
            queue.Enqueue(seed);
            mask[seed] = 0;
            samples.Clear();
            var minX = map.Width;
            var maxX = 0;
            while (queue.TryDequeue(out var i))
            {
                samples.Add(normals[i]);
                minX = Math.Min(minX, i % map.Width);
                maxX = Math.Max(maxX, i % map.Width);
                for (var dy = -1; dy <= 1; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var j = i + dy * map.Width + dx;
                        if (mask[j] != sign) continue;
                        mask[j] = 0;
                        queue.Enqueue(j);
                    }
            }
            if (samples.Count < 32 || maxX - minX < map.Focal * sphere.Radius / center.Z * .55f) continue;
            var mean = samples.Aggregate(Vector3.Zero, (sum, n) => sum + n) / samples.Count;
            var pole = LeastVarianceAxis(samples, mean);
            if (pole.Y < 0) pole = -pole;
            if (pole.Y < .35f || samples.Average(n => MathF.Pow(Vector3.Dot(n - mean, pole), 2)) > .0003f) continue;
            bands.Add((pole, Math.Abs(Vector3.Dot(sphere.AnchorNormal - mean, pole)), samples.Count));
        }
        if (bands.Count < 2) return sphere;
        var nearest = bands.MinBy(b => b.Distance);
        var consistent = bands.Where(b => Vector3.Dot(b.Pole, nearest.Pole) > .985f).ToArray();
        if (consistent.Length < 2) return sphere;
        var axis = Normalize(consistent.Aggregate(Vector3.Zero, (sum, b) => sum + b.Pole * (b.Count / (.001f + b.Distance * b.Distance))));
        return sphere with { Axis = axis };
    }

    private static Vector3 LeastVarianceAxis(IEnumerable<Vector3> directions, Vector3 mean)
    {
        // Inverse iteration on the covariance of normals. Its least-variance
        // direction is the cone axis. The adjugate avoids inverting a rank-two matrix.
        float xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
        foreach (var vector in directions)
        {
            var d = vector - mean;
            xx += d.X * d.X; xy += d.X * d.Y; xz += d.X * d.Z;
            yy += d.Y * d.Y; yz += d.Y * d.Z; zz += d.Z * d.Z;
        }
        var rowX = new Vector3(yy * zz - yz * yz, xz * yz - xy * zz, xy * yz - xz * yy);
        var rowY = new Vector3(rowX.Y, xx * zz - xz * xz, xy * xz - xx * yz);
        var rowZ = new Vector3(rowX.Z, rowY.Z, xx * yy - xy * xy);
        var axis = new[] { rowX, rowY, rowZ }.MaxBy(r => r.LengthSquared());
        for (var i = 0; i < 5; i++)
        {
            if (axis.LengthSquared() < 1e-16f) return default;
            axis = Vector3.Normalize(axis);
            axis = new(Vector3.Dot(rowX, axis), Vector3.Dot(rowY, axis), Vector3.Dot(rowZ, axis));
        }
        return Normalize(axis);
    }

    // Tangent rays of a sphere form a cone, even when its centre is off-axis.
    // A closed colour contour can therefore constrain the radius when monocular
    // depth is noisy. Check the recovered normals against the interior samples.
    private RoundSurface? FitSphereSilhouette(SKPoint seed, Vector3 origin, List<SurfacePoint> interior, byte[] rgb, Vector3 tangentPole)
    {
        var edges = ClosedContour(seed, rgb);
        if (edges == null) return null;
        var rays = edges.Select(p => Normalize(Ray(p))).ToArray();
        var mean = rays.Aggregate(Vector3.Zero, (sum, r) => sum + r) / rays.Length;
        var axis = LeastVarianceAxis(rays, mean);
        if (axis.Z < 0) axis = -axis;
        var cosine = Vector3.Dot(axis, mean);
        var sineSquared = 1 - cosine * cosine;
        if (cosine < .6f || sineSquared < 1e-4f ||
            rays.Count(r => MathF.Abs(Vector3.Dot(r, axis) - cosine) < .025f * sineSquared) < rays.Length * .94f)
            return null;
        var sinRadius = MathF.Sqrt(sineSquared);
        var seedRay = Normalize(origin);
        var near = Near(seedRay);
        if (!(near > 0)) return null;
        var distance = origin.Length() / near;
        // Silhouette rays determine R / |C|. Estimate the one remaining
        // distance from interior hits; suppress grazing rays and depth outliers.
        var scales = new List<(float Value, float Weight)>();
        foreach (var sample in interior)
        {
            var ray = Normalize(sample.Position);
            var hit = Near(ray);
            if (hit <= 0) continue;
            var facing = -Vector3.Dot(ray, sample.Normal);
            if (facing > .25f) scales.Add((sample.Position.Length() / hit, facing * facing));
        }
        if (scales.Count > 8)
        {
            scales.Sort((a, b) => a.Value.CompareTo(b.Value));
            var half = scales.Sum(p => p.Weight) * .5f;
            foreach (var p in scales)
            {
                half -= p.Weight;
                if (half > 0) continue;
                distance = p.Value;
                break;
            }
        }
        origin = seedRay * (near * distance);
        var center = axis * distance;
        var supported = 0;
        foreach (var s in interior)
        {
            var ray = Normalize(s.Position);
            var t = Near(ray);
            if (t <= 0) continue;
            var hit = ray * (t * distance);
            if (Vector3.Dot(Normalize(hit - center), s.Normal) > .90f &&
                MathF.Abs(hit.Z - s.Position.Z) < .09f * origin.Z) supported++;
        }
        return supported >= interior.Count * .8f
            ? new(true, tangentPole, Normalize(origin - center), distance * sinRadius, 0, origin) : null;

        float Near(Vector3 ray)
        {
            var d = Vector3.Dot(ray, axis);
            var discriminant = d * d - cosine * cosine;
            return discriminant > 0 ? d - MathF.Sqrt(discriminant) : -1;
        }
    }

    private List<SKPoint>? ClosedContour(SKPoint seed, byte[] rgb)
    {
        const int spokes = 48;
        var edges = new List<SKPoint>(spokes);

        var area = map.Width * map.Height;
        for (var i = 0; i < spokes; i++)
        {
            var angle = 2 * MathF.PI * i / spokes;
            var direction = new SKPoint(MathF.Cos(angle), MathF.Sin(angle));
            var best = 32f;
            SKPoint? border = null;
            for (var r = 5; ; r++)
            {
                var point = seed + MockupSurfaceDetails.Scale(direction, r);
                if (point.X < 3 || point.Y < 3 || point.X >= map.Width - 3 || point.Y >= map.Height - 3) break;
                var a = point - direction;
                var b = point + direction;
                var ia = (int)a.Y * map.Width + (int)a.X;
                var ib = (int)b.Y * map.Width + (int)b.X;
                var contrast = 0;
                for (var c = 0; c < 3; c++)
                    contrast = Math.Max(contrast, Math.Abs(rgb[8 + c * area + ia] - rgb[8 + c * area + ib]));
                if (contrast <= best) continue;
                best = contrast;
                border = point;
            }
            if (border is not { } edge) continue;
            edges.Add(edge);
        }
        return edges.Count >= spokes * .9f ? edges : null;
    }

    internal static (bool AlongWidth, float BaseAngle) CylinderArtworkFrame(SKPoint screenAxis, bool? previousAlongWidth)
    {
        // A cylinder axis has no intrinsic sign. In the image, orient the generator
        // toward the right edge for U or toward the bottom edge for V.
        var alongWidth = previousAlongWidth ?? MathF.Abs(screenAxis.X) > MathF.Abs(screenAxis.Y);
        var baseAngle = alongWidth ? MathF.CopySign(MathF.PI / 2, screenAxis.X) : screenAxis.Y < 0 ? MathF.PI : 0;
        return (alongWidth, baseAngle);
    }

    private PhotoSurfaceMesh? ProjectRoundSurface(RoundSurface surface, SKPoint anchor, float measuredDepth,
        float width, float height, float manualScale, float manualAngle, float referenceDepthRatio, float initialSpan,
        bool? cylinderAlongArtworkWidth)
    {
        var axis = surface.Axis;
        var normal = surface.AnchorNormal;
        var axialNormal = Vector3.Dot(normal, axis);
        var radial = Normalize(normal - axialNormal * axis);
        var east = Vector3.Cross(radial, axis);
        var radius = surface.Radius;
        var origin = surface.Origin;
        var focal = surface.Receiver?.Focal ?? map.Focal;
        // Map and receiver convert pixel spans to lengths with Z/f. Freeze the
        // depth ratio at first placement so dragging preserves the physical size.
        var depthRatio = surface.Receiver is not { Calibrated: true } ? 0 : referenceDepthRatio > 0 ? referenceDepthRatio : origin.Z / measuredDepth;
        var cameraScale = focal / map.Focal;
        var physicalWidth = width * (depthRatio > 0 ? depthRatio : 1) / cameraScale;
        var physicalHeight = height * (depthRatio > 0 ? depthRatio : 1) / cameraScale;
        var ringRadius = surface.Sphere ? radius * MathF.Sqrt(Math.Max(0, 1 - axialNormal * axialNormal)) : radius;
        var baseLatitude = MathF.Asin(Math.Clamp(axialNormal, -1, 1));
        var originOfRadius = origin - radius * (surface.Sphere ? normal : radial);
        var angle = manualAngle * MathF.PI / 180;
        var alongAxis = surface.Sphere
            ? axis * MathF.Cos(baseLatitude) - radial * MathF.Sin(baseLatitude)
            : (axis + radial * surface.Slope) / MathF.Sqrt(1 + surface.Slope * surface.Slope);
        bool? alongWidth = null;
        if (!surface.Sphere)
        {
            // Project the local generator, including the taper, at this anchor.
            var screenAxis = Project(origin + alongAxis * (origin.Z * .005f)) -
                Project(origin - alongAxis * (origin.Z * .005f));
            var frame = CylinderArtworkFrame(screenAxis, cylinderAlongArtworkWidth);
            alongWidth = frame.AlongWidth;
            angle += frame.BaseAngle;
        }
        var (sin, cos) = MathF.SinCos(angle);
        if (initialSpan > 0 && origin.Z > 0)
        {
            // Size along the artwork's actual U direction on the fitted receiver.
            var tangent = east * cos + alongAxis * sin;
            var step = tangent * (origin.Z * .005f);
            var projected = (Project(origin + step) - Project(origin - step)).Length;
            if (projected > .05f && float.IsFinite(projected))
            {
                var targetWidth = initialSpan * origin.Z * .01f / projected;
                var scale = targetWidth / physicalWidth;
                width *= scale;
                height *= scale;
                physicalWidth = targetWidth;
                physicalHeight *= scale;
            }
        }
        var acrossWidth = MathF.Abs(cos) * physicalWidth + MathF.Abs(sin) * physicalHeight;
        if (ringRadius <= acrossWidth / (1.8f * MathF.PI)) return null;
        var halfHeight = (MathF.Abs(sin) * physicalWidth + MathF.Abs(cos) * physicalHeight) * .5f;
        if (surface.Sphere && MathF.Abs(baseLatitude) + halfHeight / radius >= MathF.PI * .5f ||
            !surface.Sphere && radius <= MathF.Abs(surface.Slope) * halfHeight / MathF.Sqrt(1 + surface.Slope * surface.Slope))
            return null;
        var locations = new SKPoint[Side * Side];
        var coverage = new byte[locations.Length];
        var uv = new SKPoint[locations.Length];
        var clipped = false;
        var receiver = surface.Receiver;
        for (var y = 0; y < Side; y++)
            for (var x = 0; x < Side; x++)
            {
                var i = y * Side + x;
                uv[i] = new(x / (float)(Side - 1), y / (float)(Side - 1));
                var point = Evaluate(uv[i]);
                if (!(point.Position.Z > 0)) return null;
                var pixel = Project(point.Position);
                locations[i] = toDocument.MapPoint(pixel);
                var visible = Vector3.Dot(point.Position, point.Normal) <= 0 &&
                    (receiver == null || MathF.Abs(Vector3.Dot(point.Position - receiver.Center, axis)) <= receiver.HalfHeight);
                if (visible) coverage[i] = Coverage(pixel, point);
                else clipped = true;
            }
        if (coverage.Count(a => a > 100) < locations.Length * .26f) return null;
        PhotoSurfaceAtlas? atlas = null;
        if (clipped)
        {
            var positions = new List<SKPoint>();
            var texture = new List<SKPoint>();
            var alpha = new List<byte>();
            var triangles = new List<ushort>();
            var polygon = new List<SKPoint>(8);
            var next = new List<SKPoint>(8);
            for (var y = 0; y < Side - 1; y++)
                for (var x = 0; x < Side - 1; x++)
                {
                    var i = y * Side + x;
                    Clip(i, i + 1, i + Side + 1);
                    Clip(i, i + Side + 1, i + Side);
                }
            atlas = new(1, positions.ToArray(), texture.ToArray(), alpha.ToArray(), triangles.ToArray(), []);

            void Clip(int a, int b, int c)
            {
                polygon.Clear();
                polygon.Add(uv[a]);
                polygon.Add(uv[b]);
                polygon.Add(uv[c]);
                Cut(0);
                if (receiver != null) { Cut(-1); Cut(1); }
                if (polygon.Count < 3) return;
                var start = positions.Count;
                foreach (var coord in polygon)
                {
                    var point = Evaluate(coord);
                    var pixel = Project(point.Position);
                    positions.Add(toDocument.MapPoint(pixel));
                    texture.Add(coord);
                    alpha.Add(Coverage(pixel, point));
                }
                for (var j = start + 2; j < positions.Count; j++)
                {
                    triangles.Add((ushort)start);
                    triangles.Add((ushort)(j - 1));
                    triangles.Add((ushort)j);
                }
            }

            // Clip against the silhouette in UV, then against each end circle.
            void Cut(int end)
            {
                if (polygon.Count == 0) return;
                next.Clear();
                var last = polygon[^1];
                var wasInside = Inside(last);
                foreach (var coord in polygon)
                {
                    var inside = Inside(coord);
                    if (wasInside != inside)
                    {
                        var lo = inside ? coord : last;
                        var hi = inside ? last : coord;
                        for (var k = 0; k < 12; k++)
                        {
                            var mid = MockupSurfaceDetails.Scale(lo + hi, .5f);
                            if (Inside(mid)) lo = mid; else hi = mid;
                        }
                        next.Add(lo);
                    }
                    if (inside) next.Add(coord);
                    last = coord;
                    wasInside = inside;
                }
                (next, polygon) = (polygon, next);

                bool Inside(SKPoint coord)
                {
                    var p = Evaluate(coord);
                    return end == 0 ? Vector3.Dot(p.Position, p.Normal) <= 0 :
                        end * Vector3.Dot(p.Position - receiver!.Center, axis) <= receiver.HalfHeight;
                }
            }
        }
        var mesh = new PhotoSurfaceMesh(anchor, width, height, 0, false, locations, coverage, atlas,
            ManualScale: manualScale, ManualAngle: manualAngle, VisibilityVersion: 2)
        {
            ReferenceDepthRatio = depthRatio,
            CylinderAlongArtworkWidth = alongWidth,
            Cylinder = surface.Sphere ? null : receiver ?? new(originOfRadius, axis, radius, surface.Slope, focal, float.PositiveInfinity, Calibrated: false),
            CylinderMap = surface.Sphere ? null : new(map)
        };
        return mesh.Corners.IsValid && mesh.IsValid ? mesh : null;

        SKPoint Project(Vector3 p) => new(map.Width * .5f + focal * p.X / p.Z, map.Height * .5f + focal * p.Y / p.Z);

        byte Coverage(SKPoint pixel, SurfacePoint point)
        {
            // Occlusion is measured in the original depth camera.
            var p = point.Position * new Vector3(cameraScale, cameraScale, 1);
            var n = Normalize(point.Normal * new Vector3(1 / cameraScale, 1 / cameraScale, 1));
            return Visibility(pixel, p, n);
        }

        SurfacePoint Evaluate(SKPoint coords)
        {
            var x = (coords.X - .5f) * physicalWidth;
            var y = (coords.Y - .5f) * physicalHeight;
            var theta = (cos * x - sin * y) / ringRadius;
            var along = sin * x + cos * y;
            var direction = radial * MathF.Cos(theta) + east * MathF.Sin(theta);
            if (surface.Sphere)
            {
                var latitude = baseLatitude + along / radius;
                var n = direction * MathF.Cos(latitude) + axis * MathF.Sin(latitude);
                return new(originOfRadius + radius * n, n);
            }
            var rise = along / MathF.Sqrt(1 + surface.Slope * surface.Slope);
            return new(originOfRadius + rise * axis + (radius + rise * surface.Slope) * direction,
                Normalize(direction - surface.Slope * axis));
        }
    }
}
