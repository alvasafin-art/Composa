using System.Numerics;
using Composa.Model;
using SkiaSharp;

namespace Composa.Vision;

internal sealed partial class PhotoSurfaceProjection
{
    private readonly record struct Face(Vector3 Normal, float Offset)
    {
        public float Distance(Vector3 p) => Vector3.Dot(Normal, p) - Offset;
    }

    private readonly record struct FaceFrame(Vector3 Center, Vector3 X, Vector3 Y)
    {
        public Vector3 World(Vector2 uv) => Center + X * uv.X + Y * uv.Y;
        public Vector2 UV(Vector3 point)
        {
            point -= Center;
            var xx = Vector3.Dot(X, X);
            var yy = Vector3.Dot(Y, Y);
            var xy = Vector3.Dot(X, Y);
            var dx = Vector3.Dot(point, X);
            var dy = Vector3.Dot(point, Y);
            var det = xx * yy - xy * xy;
            return new((yy * dx - xy * dy) / det, (xx * dy - xy * dx) / det);
        }

        public FaceFrame Unfold(Face from, Face to)
        {
            var cross = Vector3.Cross(from.Normal, to.Normal);
            var axis = Vector3.Normalize(cross);
            var pivot = (Vector3.Cross(to.Normal, axis) * from.Offset +
                Vector3.Cross(axis, from.Normal) * to.Offset) / cross.Length();
            var rotation = Quaternion.CreateFromAxisAngle(axis, MathF.Atan2(cross.Length(), Vector3.Dot(from.Normal, to.Normal)));
            return new(pivot + Vector3.Transform(Center - pivot, rotation), Vector3.Transform(X, rotation), Vector3.Transform(Y, rotation));
        }
    }

    private PhotoSurfaceMesh? FitFaces(SKPoint documentPoint, SKPoint pixel, Vector3 origin, Vector3 normal,
        Vector3 h, Vector3 v, float width, float height, float roll, float pixelsWide, byte[]? photoPlanes, bool initialSize, float referencePixels, out bool crease)
    {
        crease = false;
        var pixelsHigh = SKPoint.Distance(Screen(origin + v * (height * .5f)), Screen(origin - v * (height * .5f)));
        // Receiver identification is independent of an artwork resize.
        // Include a margin beyond the initially visible patch to sample both
        // plateaus when the anchor lies close to the join.
        var support = referencePixels > 0 && photoPlanes != null ? referencePixels * 1.35f : pixelsWide;
        var data = FindFaces(pixel, origin, normal, support, pixelsHigh * support / pixelsWide, photoPlanes);
        if (data == null) return null;
        var (planes, neighbors) = data.Value;
        // Smoothed normal modes can occur on curved moulding. Require spatial
        // support in RGB before converting those modes into a hard crease.
        if (photoPlanes != null && AlignFaceEdges(planes, photoPlanes, pixel, support) == 0) return null;
        var first = planes[0];
        if (planes.Length == 2)
        {
            var other = planes[1];
            var axis = Normalize(Vector3.Cross(first.Normal, other.Normal));
            var difference = first.Normal / first.Offset - other.Normal / other.Offset;
            var imageNormal = new SKPoint(difference.X, difference.Y);
            var length = imageNormal.LengthSquared;
            if (length > 1e-6f)
            {
                var offset = map.Focal * Vector3.Dot(difference, Ray(pixel)) / length;
                var join = pixel - new SKPoint(imageNormal.X * offset, imageNormal.Y * offset);
                if (Measure(join, out var atJoin, out _))
                    crease = HasConcentratedTurn(join, atJoin, axis, Math.Clamp(support * .30f, 8, 32));
            }
        }
        // The click defines the center in image space. Intersect its ray with the
        // fitted primary plane so the chart still starts exactly under the pointer.
        var ray = Ray(pixel);
        origin = ray * (first.Offset / Vector3.Dot(first.Normal, ray));
        var oldHorizontal = Normalize(Vector3.UnitX - normal * Vector3.Dot(normal, Vector3.UnitX));
        var oldVertical = Down(normal, oldHorizontal);
        var horizontal = Normalize(Vector3.UnitX - first.Normal * first.Normal.X);
        var vertical = Down(first.Normal, horizontal);
        // The vertical crease of a box gives the intrinsic up/down direction
        // on both sides even when the camera looks down on the receiver.
        var down = vertical;
        foreach (var face in planes.Skip(1))
        {
            var edge = Normalize(Vector3.Cross(first.Normal, face.Normal));
            var agreement = Vector3.Dot(edge, vertical);
            if (MathF.Abs(agreement) > .90f)
            {
                down = MathF.CopySign(1, agreement) * edge;
                break;
            }
        }
        vertical = down;
        horizontal = Normalize(Vector3.Cross(first.Normal, vertical));
        if (horizontal.X < 0) horizontal = -horizontal;
        h = Normalize(horizontal * Vector3.Dot(h, oldHorizontal) + vertical * Vector3.Dot(h, oldVertical));
        v = Down(first.Normal, h);
        var root = new FaceFrame(origin, h, v);
        var frames = new FaceFrame[planes.Length];
        frames[0] = root;
        for (var i = 1; i < frames.Length; i++) frames[i] = frames[neighbors[i]].Unfold(planes[neighbors[i]], planes[i]);

        if (planes.Length == 3 && Adjacent(planes[0], planes[1], planes[2], out var joined))
        {
            // Three faces meet with an angle deficit. Keep the primary face
            // metric and distribute the closure across the two other affine charts.
            // The common third edge receives the same UV direction on each face.
            var common = InteriorEdge(planes[1], planes[2], planes[0]);
            var j = root.UV(joined);
            var a = frames[1].UV(joined + common) - j;
            var b = frames[2].UV(joined + common) - j;
            var sum = a + b;
            if (Math.Abs(j.X) < width * .5f && Math.Abs(j.Y) < height * .5f && sum.LengthSquared() > .08f)
            {
                var share = Vector2.Normalize(sum) * ((a.Length() + b.Length()) * .5f);
                var edge1 = InteriorEdge(planes[0], planes[1], planes[2]);
                var edge2 = InteriorEdge(planes[0], planes[2], planes[1]);
                if (CloseFrame(edge1, out var f1) && CloseFrame(edge2, out var f2))
                {
                    frames[1] = f1;
                    frames[2] = f2;
                }

                bool CloseFrame(Vector3 edge, out FaceFrame frame)
                {
                    var uv = root.UV(joined + edge) - j;
                    var determinant = uv.X * share.Y - uv.Y * share.X;
                    frame = default;
                    if (MathF.Abs(determinant) < .16f) return false;
                    var x = (edge * share.Y - common * uv.Y) / determinant;
                    var y = (-edge * share.X + common * uv.X) / determinant;
                    frame = new(joined - x * j.X - y * j.Y, x, y);
                    return true;
                }
            }
        }

        if (initialSize && planes.Length == 2)
        {
            // Equal half-widths on either side of a fold project onto the
            // bisector with a chord/arc ratio of cos(dihedral / 2).
            var cosine = Math.Clamp(Vector3.Dot(first.Normal, planes[1].Normal), -1, 1);
            var bisectorDensity = MathF.Sqrt((1 + cosine) * .5f);
            var recession = Math.Max(Math.Abs(frames[0].X.Z), Math.Abs(frames[1].X.Z));
            var perspective = width * recession / (2 * root.Center.Z);
            var adjusted = width / Math.Max(.4f, bisectorDensity - perspective);
            height *= adjusted / width;
            width = adjusted;
        }
        var positions = new List<SKPoint>();
        var tex = new List<SKPoint>();
        var colors = new List<byte>();
        var triangles = new List<ushort>();
        var seams = new List<SKPoint[]>();
        var present = new List<int>();
        const int cells = 26;
        for (var face = 0; face < frames.Length; face++)
        {
            var local = frames[face];
            var before = triangles.Count;
            var whole = Clip(Rectangle(0, 0, 1, 1), face);
            if (whole.Count < 3 || Area(whole) < .004f) continue;
            present.Add(face);
            for (var y = 0; y < cells; y++)
                for (var x = 0; x < cells; x++)
                {
                    var cut = Clip(Rectangle(x / (float)cells, y / (float)cells, (x + 1f) / cells, (y + 1f) / cells), face);
                    if (cut.Count < 3 || Area(cut) < 1e-9f) continue;
                    cut = ClipOcclusion(cut, local, planes[face]);
                    if (cut.Count < 3 || Area(cut) < 1e-9f) continue;
                    var start = positions.Count;
                    foreach (var uv in cut)
                    {
                        var world = local.World(Metres(uv));
                        var point = Screen(world);
                        positions.Add(toDocument.MapPoint(point));
                        tex.Add(new SKPoint(uv.X, uv.Y));
                        colors.Add(255);
                    }
                    for (var k = 1; k < cut.Count - 1; k++)
                    {
                        triangles.Add((ushort)start);
                        triangles.Add((ushort)(start + k));
                        triangles.Add((ushort)(start + k + 1));
                    }
                }

            if (triangles.Count == before) continue;
            for (var other = face + 1; other < planes.Length; other++)
            {
                var onEdge = whole.Where(p => MathF.Abs(planes[other].Distance(local.World(Metres(p)))) < .00018f).ToArray();
                if (onEdge.Length < 2) continue;
                var (a, b) = (onEdge[0], onEdge[1]);
                for (var i = 0; i < onEdge.Length; i++)
                    for (var j = i + 1; j < onEdge.Length; j++)
                        if (Vector2.DistanceSquared(onEdge[i], onEdge[j]) > Vector2.DistanceSquared(a, b)) (a, b) = (onEdge[i], onEdge[j]);
                if (Vector2.DistanceSquared(a, b) > .002f)
                    seams.Add([toDocument.MapPoint(Screen(local.World(Metres(a)))), toDocument.MapPoint(Screen(local.World(Metres(b))))]);
            }
        }

        if (present.Count < 2 || seams.Count == 0 || triangles.Count == 0) return null;
        var outline = new SKPoint[Side * Side];
        var alpha = new byte[outline.Length];
        for (var y = 0; y < Side; y++)
            for (var x = 0; x < Side; x++)
            {
                var uv = Metres(new Vector2(x / (float)(Side - 1), y / (float)(Side - 1)));
                var index = y * Side + x;
                var minimum = float.PositiveInfinity;
                foreach (var face in present)
                {
                    var world = frames[face].World(uv);
                    float outside = 0;
                    for (var other = 0; other < planes.Length; other++)
                        if (other != face) outside = MathF.Max(outside, planes[other].Distance(world));
                    if (outside >= minimum) continue;
                    minimum = outside;
                    var mapped = Screen(world);
                    outline[index] = toDocument.MapPoint(mapped);
                    alpha[index] = Visibility(mapped, world, planes[face].Normal);
                }
            }
        var atlas = new PhotoSurfaceAtlas(present.Count, positions.ToArray(), tex.ToArray(), colors.ToArray(), triangles.ToArray(), seams.ToArray());
        var mesh = new PhotoSurfaceMesh(documentPoint, width, height, roll, false, outline, alpha, atlas, VisibilityVersion: 1);
        return atlas.IsValid && mesh.Corners.IsValid ? mesh : null;

        Vector2 Metres(Vector2 uv) => new((uv.X - .5f) * width, (uv.Y - .5f) * height);
        static List<Vector2> Rectangle(float x, float y, float right, float bottom) =>
            [new(x, y), new(right, y), new(right, bottom), new(x, bottom)];

        List<Vector2> ClipOcclusion(List<Vector2> input, FaceFrame frame, Face face)
        {
            var polygon = new List<Vector2>(input.Count + 2);
            var previous = input[^1];
            var before = Visible(previous);
            foreach (var point in input)
            {
                var after = Visible(point);
                if ((before > 0) != (after > 0))
                {
                    var low = previous;
                    var high = point;
                    for (var i = 0; i < 7; i++)
                    {
                        var mid = (low + high) * .5f;
                        if ((Visible(mid) > 0) == (before > 0)) low = mid; else high = mid;
                    }
                    polygon.Add((low + high) * .5f);
                }
                if (after > 0) polygon.Add(point);
                previous = point;
                before = after;
            }
            return polygon;

            float Visible(Vector2 uv)
            {
                var world = frame.World(Metres(uv));
                return VisibilityField(Screen(world), world, face.Normal, onFace: true);
            }
        }

        List<Vector2> Clip(List<Vector2> input, int face)
        {
            for (var other = 0; other < planes.Length && input.Count > 0; other++)
            {
                if (other == face) continue;
                var plane = planes[other];
                var local = frames[face];
                var output = new List<Vector2>(input.Count + 1);
                var vertex = input[^1];
                var old = plane.Distance(local.World(Metres(vertex)));
                foreach (var next in input)
                {
                    var distance = plane.Distance(local.World(Metres(next)));
                    if ((old <= 0) != (distance <= 0))
                        output.Add(Vector2.Lerp(vertex, next, Math.Clamp(old / (old - distance), 0, 1)));
                    if (distance <= 0) output.Add(next);
                    vertex = next;
                    old = distance;
                }
                input = output;
            }
            return input;
        }
    }

    private static float Area(IReadOnlyList<Vector2> polygon)
    {
        float sum = 0;
        for (var i = 0; i < polygon.Count; i++)
        {
            var p = polygon[i];
            var q = polygon[(i + 1) % polygon.Count];
            sum += p.X * q.Y - p.Y * q.X;
        }
        return MathF.Abs(sum) * .5f;
    }

    private static bool Adjacent(Face a, Face b, Face c, out Vector3 junction)
    {
        var p = Vector3.Cross(b.Normal, c.Normal);
        var denominator = Vector3.Dot(a.Normal, p);
        junction = default;
        if (MathF.Abs(denominator) < .18f) return false;
        junction = (p * a.Offset + Vector3.Cross(c.Normal, a.Normal) * b.Offset +
            Vector3.Cross(a.Normal, b.Normal) * c.Offset) / denominator;
        return junction.Z > 0;
    }

    private static Vector3 InteriorEdge(Face a, Face b, Face other)
    {
        var edge = Vector3.Normalize(Vector3.Cross(a.Normal, b.Normal));
        return Vector3.Dot(edge, other.Normal) > 0 ? -edge : edge;
    }


    private (Face[] Planes, int[] Parents)? FindFaces(SKPoint pixel, Vector3 origin, Vector3 normal, float width, float height, byte[]? photoPlanes)
    {
        var radius = Math.Clamp((int)MathF.Ceiling(width * .70f), 10, Math.Min(map.Width, map.Height) / 2);
        var left = Math.Max(0, (int)pixel.X - radius);
        var right = Math.Min(map.Width - 1, (int)pixel.X + radius);
        var verticalReach = Math.Clamp((int)MathF.Ceiling(height * .71f + width * .12f), 10, Math.Min(radius, map.Height / 2));
        var top = Math.Max(0, (int)pixel.Y - verticalReach);
        var bottom = Math.Min(map.Height - 1, (int)pixel.Y + verticalReach);
        const int stride = 2;
        const float sameNormal = .976f;
        var tolerance = origin.Z * .016f;
        var columns = (right - left) / stride + 1;
        var rows = (bottom - top) / stride + 1;
        var points = new SurfacePoint[columns * rows];
        for (var y = 0; y < rows; y++)
            for (var x = 0; x < columns; x++)
            {
                var sx = left + x * stride;
                var sy = top + y * stride;
                var i = sy * map.Width + sx;
                var depth = map.Depth[i];
                if (depth <= 0 || MathF.Abs(depth - origin.Z) > origin.Z * .42f) continue;
                var n = Normalize(Normal(i));
                var direction = Ray(new SKPoint(sx + .5f, sy + .5f));
                if (Vector3.Dot(n, direction) > 0) n = -n;
                if (Vector3.Dot(n, Normalize(direction)) > -.14f) continue;
                points[y * columns + x] = new(direction * depth, n);
            }

        if (Vector3.Dot(normal, origin) > 0) normal = -normal;
        var first = Refine(new Face(normal, Vector3.Dot(normal, origin)), out var count);
        if (count < Math.Max(28, points.Length / 36) || MathF.Abs(first.Distance(origin)) > tolerance * 1.3f) return null;
        var candidates = new List<Face> { first };
        var parents = new List<int> { -1 };
        var seeds = points.Where(p => p.Position.Z > 0 && Vector3.Dot(p.Normal, first.Normal) < .90f)
            .GroupBy(p => ((int)MathF.Round(p.Normal.X * 7), (int)MathF.Round(p.Normal.Y * 7),
                (int)MathF.Round(p.Normal.Z * 7)))
            .OrderByDescending(group => group.Count()).Take(26).Select(group => group.First()).ToArray();

        while (candidates.Count < 3)
        {
            var max = 0;
            var chosen = default(Face);
            var parent = -1;
            foreach (var sample in seeds)
            {
                if (sample.Position.Z <= 0 || candidates.Any(p => Vector3.Dot(p.Normal, sample.Normal) > .881f)) continue;
                var face = Refine(new Face(sample.Normal, Vector3.Dot(sample.Normal, sample.Position)), out var support);
                if (support <= max || support < Math.Max(31, points.Length / 34)) continue;
                if (candidates.Any(p => Vector3.Dot(p.Normal, face.Normal) > .881f)) continue;
                for (var other = 0; other < candidates.Count; other++)
                {
                    var adjacent = candidates[other];
                    // Learned normals can turn gradually across a sharp crease.
                    // A measured RGB line between two depth-supported planes also
                    // establishes adjacency when their pure normal regions are apart.
                    if (photoPlanes?.Length == 8 + 3 * map.Width * map.Height
                            ? FindVisibleEdge(adjacent, face, adjacent.Normal / adjacent.Offset - face.Normal / face.Offset,
                                photoPlanes, pixel, width, requireNormalJump: true) == null
                            : !Touches(adjacent, face)) continue;
                    max = support;
                    chosen = face;
                    parent = other;
                    break;
                }
            }
            if (parent < 0) break;
            candidates.Add(chosen);
            parents.Add(parent);
        }
        if (candidates.Count <= 1) return null;
        return (candidates.ToArray(), parents.ToArray());

        bool Matches(Face f, SurfacePoint p) => p.Position.Z > 0 && Vector3.Dot(f.Normal, p.Normal) >= sameNormal &&
            MathF.Abs(f.Distance(p.Position)) <= tolerance;

        Face Refine(Face f, out int support)
        {
            Vector3 sum = default, center = default;
            support = 0;
            foreach (var p in points)
            {
                if (!Matches(f, p)) continue;
                sum += p.Normal;
                center += p.Position;
                support++;
            }
            if (support == 0) return f;
            var n = Normalize(sum);
            return new(n, Vector3.Dot(n, center / support));
        }

        bool Touches(Face a, Face b)
        {
            var hit = 0;
            var edge = Vector3.Cross(a.Normal, b.Normal).Length();
            if (edge < .32f) return false;
            for (var y = 0; y < rows; y++)
                for (var x = 0; x < columns; x++)
                {
                    var origin = points[y * columns + x];
                    if (!Matches(a, origin) || MathF.Abs(b.Distance(origin.Position)) > tolerance * 2.6f) continue;
                    for (var dy = -2; dy <= 2; dy++)
                        for (var dx = -2; dx <= 2; dx++)
                        {
                            if ((uint)(x + dx) >= columns || (uint)(y + dy) >= rows) continue;
                            var neighbor = points[(y + dy) * columns + x + dx];
                            if (!Matches(b, neighbor) || MathF.Abs(a.Distance(neighbor.Position)) > tolerance * 2.6f ||
                                Vector3.Distance(origin.Position, neighbor.Position) > tolerance * 4.6f) continue;
                            hit++;
                            if (hit >= 10) return true;
                        }
                }
            return false;
        }
    }
}
