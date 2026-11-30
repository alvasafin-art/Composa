using System.Numerics;
using System.Text.Json;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class PhotoSurfaceBoxTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void Artwork_uses_one_uv_at_analytic_box_edges(int count)
    {
        const int w = 400, h = 310;
        const float focal = 350;
        var yaw = .54f;
        var pitch = count == 2 ? .014f : .54f;
        var rotation = Quaternion.CreateFromYawPitchRoll(yaw, pitch, -.064f);
        var inverse = Quaternion.Conjugate(rotation);
        var center = new Vector3(.09f, .17f, 3.65f);
        var size = new Vector3(.96f, .63f, .69f);
        var camera = Vector3.Transform(-center, inverse);
        var sides = new[] { camera.X, camera.Y, camera.Z }.Select((v, i) =>
            MathF.Abs(v) > size[i] ? Math.Sign(v) : 0).ToArray();
        Assert.Equal(count, sides.Count(v => v != 0));
        var pick = new Vector3(sides[0] * (size.X - .24f), count == 2 ? .14f : sides[1] * (size.Y - .23f), sides[2] * size.Z);
        var anchor = Project(Vector3.Transform(pick, rotation) + center);
        var depths = new float[w * h];
        var normals = new float[depths.Length * 3];
        using var photo = Pixels.NewColor(w, h);
        var photoPixels = new PixelBuffer(photo);
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var i = y * w + x;
            var hit = Probe(x + .5f, y + .5f);
            var normal = hit.Face < 0 ? -Vector3.UnitZ : Normal(hit.Face);
            depths[i] = hit.Face < 0 ? 8 : hit.Z;
            normals[i * 3] = normal.X;
            normals[i * 3 + 1] = normal.Y;
            normals[i * 3 + 2] = normal.Z;
            var grain = .012f * MathF.Sin(x + 1.7f * y) + .017f * MathF.Sin(x * .11f + y * .073f);
            var light = Vector3.Normalize(new(-.4f, -.8f, -1));
            var shade = hit.Face < 0 ? .32f + .09f * y / h : .62f + .30f * MathF.Max(0, Vector3.Dot(normal, light));
            var color = hit.Face < 0 ? new Vector3(.76f, .89f, 1) : new Vector3(1, .72f, .46f);
            if (hit.Face == 0) color *= .77f;
            photoPixels.Write(x, y, new PixelValue(shade * color.X + grain, shade * color.Y + grain, shade * color.Z + grain, 1));
        }
        Pixels.Invalidate(photo);
        var map = new MoGeMap(w, h, focal, depths, normals);
        var projection = new PhotoSurfaceProjection(map, SKMatrix.Identity, w, h);
        var fitted = projection.Fit(anchor, 151, 1.32f, null);
        Assert.NotNull(fitted);
        Assert.NotNull(fitted.Atlas);
        var atlas = fitted.Atlas;
        Assert.Equal(count, atlas.FaceCount);
        Assert.Equal(count == 2 ? 1 : 3, atlas.Seams.Length);
        var trueEdges = new List<(SKPoint A, SKPoint B)>();
        for (var i = 0; i < 3; i++)
        for (var j = i + 1; j < 3; j++)
        {
            if (sides[i] == 0 || sides[j] == 0) continue;
            var k = 3 - i - j;
            var a = Vector3.Zero;
            a[i] = size[i] * sides[i]; a[j] = size[j] * sides[j]; a[k] = -size[k];
            var b = a; b[k] = size[k];
            trueEdges.Add((Project(Vector3.Transform(a, rotation) + center), Project(Vector3.Transform(b, rotation) + center)));
        }
        var marks = new List<object>();
        var trueEdgesMatched = new HashSet<int>();
        foreach (var seam in atlas.Seams)
        {
            var errors = trueEdges.Select(e => Math.Max(LineDistance(seam[0], e.A, e.B), LineDistance(seam[1], e.A, e.B))).ToArray();
            var which = Array.IndexOf(errors, errors.Min());
            trueEdgesMatched.Add(which);
            Assert.True(errors[which] < 1.35f, $"Seam {which} misses its physical projected edge by {errors[which]:F3}px.");
            var middle = new SKPoint((seam[0].X + seam[1].X) * .5f, (seam[0].Y + seam[1].Y) * .5f);
            var direction = seam[1] - seam[0];
            var m = new SKPoint(direction.Y / direction.Length, -direction.X / direction.Length);
            var ua = UV(middle + new SKPoint(m.X * .08f, m.Y * .08f), atlas);
            var ub = UV(middle - new SKPoint(m.X * .08f, m.Y * .08f), atlas);
            Assert.True(ua.HasValue && ub.HasValue, $"Both faces must reach seam {which} at {middle}.");
            var jump = SKPoint.Distance(ua.Value, ub.Value);
            Assert.InRange(jump, 0, .006f);
            marks.Add(new { edge = which, errorPx = errors[which], uvJump = jump });
        }
        Assert.Equal(trueEdges.Count, trueEdgesMatched.Count);

        var sidesProof = new List<object>();
        for (var axis = 0; axis < sides.Length; axis++)
        {
            if (sides[axis] == 0) continue;
            var points = Enumerable.Range(0, atlas.Points.Length).Where(i => atlas.Coverage[i] > 245 &&
                Probe(atlas.Points[i].X, atlas.Points[i].Y).Face == axis &&
                trueEdges.All(edge => LineDistance(atlas.Points[i], edge.A, edge.B) > 1)).ToArray();
            Assert.True(points.Length > 18, $"Face {axis} only has {points.Length} interior UV vertices.");
            // Invert the calibrated camera for each on-face vertex and fit a
            // plane-affine map from a broad UV triangle. All other points are held out.
            var p = points[0];
            var q = points.MaxBy(i => SKPoint.Distance(atlas.UV[p], atlas.UV[i]));
            var s = points.MaxBy(i => LineDistance(atlas.UV[i], atlas.UV[p], atlas.UV[q]));
            var a = WorldOnFace(atlas.Points[p], axis);
            var b = WorldOnFace(atlas.Points[q], axis);
            var c = WorldOnFace(atlas.Points[s], axis);
            double square = 0;
            foreach (var i in points)
            {
                var (u, v, t) = Barycentric(atlas.UV[i], atlas.UV[p], atlas.UV[q], atlas.UV[s]);
                square += Math.Pow(SKPoint.Distance(Project(a * u + b * v + c * t), atlas.Points[i]), 2);
            }
            var rms = Math.Sqrt(square / points.Length);
            Assert.True(rms < .05, $"Face {axis} has unwanted interior bends: {rms:F3}px.");
            sidesProof.Add(new { axis, samples = points.Length, rmsPx = rms });
        }

        using var grid = Pixels.NewColor(441, 335);
        using (var graphics = new SKCanvas(grid))
        using (var pen = new SKPaint { Color = new SKColor(20, 38, 57), StrokeWidth = 3, IsAntialias = true })
        {
            graphics.Clear(new SKColor(230, 242, 201));
            for (var x = 22; x < grid.Width; x += 52) graphics.DrawLine(x, 0, x, grid.Height, pen);
            for (var y = 13; y < grid.Height; y += 40) graphics.DrawLine(0, y, grid.Width, y, pen);
            using var point = new SKPaint { Color = new SKColor(168, 13, 78), IsAntialias = true };
            graphics.DrawCircle(133, 225, 37, point);
        }
        var placement = new MockupSurfaceDetails(MockupSurfaceKind.PhotoSurface, default, default, Photo: fitted);
        using var rendered = new MockupSurfaceMapping(fitted.Corners, placement).Render(grid, SKRectI.Create(w, h), false);
        int leaked = 0, visible = 0;
        for (var y = 0; y < rendered.Bitmap.Height; y++)
        for (var x = 0; x < rendered.Bitmap.Width; x++)
        {
            if (rendered.Bitmap.GetPixel(x, y).Alpha < 127) continue;
            var xx = rendered.Bounds.Left + x + .5f;
            var yy = rendered.Bounds.Top + y + .5f;
            if (Probe(xx, yy).Face < 0 && Probe(xx - 1, yy).Face < 0 && Probe(xx + 1, yy).Face < 0 &&
                Probe(xx, yy - 1).Face < 0 && Probe(xx, yy + 1).Face < 0) leaked++;
            visible++;
        }
        Assert.True(leaked < Math.Max(4, visible * .004), $"Visible leaks: {leaked} pixels out of {visible}.");
        var document = new Document(w, h);
        var receiver = Layer.Raster("Calibrated box", photo);
        document.InsertAboveActive(receiver);
        var owner = new EditorSession(document);
        var art = new Document(grid.Width, grid.Height);
        art.InsertAboveActive(Layer.Raster("UV test artwork", grid));
        var draft = new SmartMockupDraft(owner, receiver);
        draft.ReplaceContent(art);
        var props = draft.Current;
        var placed = draft.ProposePhotoSurface(props, map, photo, receiver.Matrix, anchor);
        Assert.NotNull(placed);
        Assert.True(draft.ApplyPhotoSurface(props, placed));
        var startScale = draft.Current.Shape!.Photo!;
        Assert.True(draft.SetPhotoSizeAndAngle(1.63f, 18, remember: true));
        var rotated = draft.Current;
        var rotatedMesh = rotated.Shape!.Photo!;
        Assert.Equal(startScale.WorldWidth * 1.63f, rotatedMesh.WorldWidth, 5);
        Assert.Equal(startScale.Anchor, rotatedMesh.Anchor);
        var sidePoint = pick;
        sidePoint.X = size.X * sides[0];
        sidePoint.Z = (size.Z - .24f) * sides[2];
        var movedCenter = Project(Vector3.Transform(sidePoint, rotation) + center);
        draft.Slide(rotated, anchor, movedCenter);
        var moved = draft.Current.Shape!.Photo!;
        Assert.InRange(SKPoint.Distance(movedCenter, moved.Anchor), 0, .0001f);
        Assert.Equal((1.63f, 18f, rotatedMesh.WorldWidth, rotatedMesh.WorldHeight),
            (moved.ManualScale, moved.ManualAngle, moved.WorldWidth, moved.WorldHeight));
        static double Heading(PhotoSurfaceMesh mesh)
        {
            var p = PhotoSurfaceMesh.Center * PhotoSurfaceMesh.Side + PhotoSurfaceMesh.Center;
            var a = mesh.Points[p]; var b = mesh.Points[p + 1];
            return Math.Atan2(b.Y - a.Y, b.X - a.X) * 180 / Math.PI;
        }
        var angleChange = Heading(moved) - Heading(rotatedMesh);
        Assert.True(Math.Abs(angleChange) > .5, "Changing the receiving face must change projected local axes.");
        draft.Remember(rotated);
        draft.Undo(false);
        Assert.Same(rotatedMesh, draft.Current.Shape!.Photo);
        draft.Undo(true);
        Assert.Same(moved, draft.Current.Shape!.Photo);
        if (Environment.GetEnvironmentVariable("COMPOSA_SCENE_SURFACE_FIX_QA") is { } qa)
        {
            var output = Path.Combine(qa, "analytic");
            Directory.CreateDirectory(output);
            using var result = Pixels.Clone(photo);
            using (var graphics = new SKCanvas(result))
                graphics.DrawImage(Pixels.ImageOf(rendered.Bitmap), rendered.Bounds.Left, rendered.Bounds.Top);
            ImageFiles.Save(photo, Path.Combine(output, $"box-{count}-faces-photo.png"), ExportFormat.Png);
            ImageFiles.Save(grid, Path.Combine(output, "box-uv-source.png"), ExportFormat.Png);
            ImageFiles.Save(result, Path.Combine(output, $"box-{count}-faces-fit.png"), ExportFormat.Png);
            var plain = new SmartMockupDraft(owner, receiver);
            plain.ReplaceContent(art);
            var anchorWorld = WorldOnFace(anchor, 2);
            var n = Normal(2);
            var xAxis = Vector3.Normalize(Vector3.UnitX - n * Vector3.Dot(n, Vector3.UnitX));
            var yAxis = Vector3.Normalize(Vector3.Cross(n, xAxis));
            if (yAxis.Y < 0) yAxis = -yAxis;
            var ux = xAxis * (fitted.WorldWidth * .5f);
            var vy = yAxis * (fitted.WorldHeight * .5f);
            Assert.True(plain.SetSurfaceGeometry(new MockupQuad(Project(anchorWorld - ux - vy), Project(anchorWorld + ux - vy),
                Project(anchorWorld + ux + vy), Project(anchorWorld - ux + vy)), null));
            using var onePlane = DocumentRenderer.Flatten(plain.Preview(false));
            ImageFiles.Save(onePlane, Path.Combine(output, $"box-{count}-faces-fixed-before.png"), ExportFormat.Png);
            File.WriteAllText(Path.Combine(output, $"box-{count}-faces.json"), JsonSerializer.Serialize(new
            { count, anchor = new[] { anchor.X, anchor.Y }, visible, leaked, edges = marks, faces = sidesProof,
                physicalEdges = trueEdges.Select(edge => new[] {new[] {edge.A.X,edge.A.Y},new[] {edge.B.X,edge.B.Y}}),
                fixedWorldSize = new[] {fitted.WorldWidth,fitted.WorldHeight},
                resizedWorldSize = new[] {moved.WorldWidth,moved.WorldHeight},
                movedAnchor = new[] {moved.Anchor.X,moved.Anchor.Y}, angleChange, manualAngle = moved.ManualAngle },
                new JsonSerializerOptions { WriteIndented = true }));
        }

        SKPoint Project(Vector3 p) => new(w * .5f + p.X * focal / p.Z, h * .5f + p.Y * focal / p.Z);
        Vector3 Ray(float x, float y) => new((x - w * .5f) / focal, (y - h * .5f) / focal, 1);
        Vector3 Normal(int axis)
        {
            var local = Vector3.Zero;
            local[axis] = sides[axis];
            return Vector3.Transform(local, rotation);
        }
        Vector3 WorldOnFace(SKPoint point, int axis)
        {
            var normal = Normal(axis);
            var r = Ray(point.X, point.Y);
            return r * ((Vector3.Dot(normal, center) + size[axis]) / Vector3.Dot(normal, r));
        }
        (int Face, float Z) Probe(float x, float y)
        {
            var direction = Vector3.Transform(Ray(x, y), inverse);
            float front = 0, back = float.PositiveInfinity;
            var face = -1;
            for (var i = 0; i < 3; i++)
            {
                if (MathF.Abs(direction[i]) < 1e-7f)
                {
                    if (MathF.Abs(camera[i]) > size[i]) return (-1, 0);
                    continue;
                }
                var first = (-size[i] - camera[i]) / direction[i];
                var second = (size[i] - camera[i]) / direction[i];
                if (first > second) (first, second) = (second, first);
                if (first > front) { face = i; front = first; }
                back = MathF.Min(back, second);
                if (back < front) return (-1, 0);
            }
            return (face, front);
        }
    }

    [Fact]
    public async Task Replay_calibrated_box_photos_with_the_native_moge_map()
    {
        var qa = Environment.GetEnvironmentVariable("COMPOSA_SCENE_SURFACE_FIX_QA");
        if (qa == null || Environment.GetEnvironmentVariable("COMPOSA_SCENE_SURFACE_FIX_BOX_MODEL") != "1") return;
        var output = Path.Combine(qa, "analytic");
        var analyzer = new MoGeDepth(Path.Combine(qa, "map-cache"));
        var evidence = new List<object>();
        foreach (var count in new[] { 2, 3 })
        {
            using var input = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, $"box-{count}-faces.json")));
            var p = input.RootElement.GetProperty("anchor");
            var anchor = new SKPoint(p[0].GetSingle(), p[1].GetSingle());
            using var photo = ImageFiles.Load(Path.Combine(output, $"box-{count}-faces-photo.png"));
            using var art = ImageFiles.Load(Path.Combine(output, "box-uv-source.png"));
            var map = await analyzer.Analyze(photo, CancellationToken.None);
            var fitter = new PhotoSurfaceProjection(map, SKMatrix.Identity, photo.Width, photo.Height);
            var raw = fitter.Fit(anchor, 151, art.Width / (float)art.Height, null);
            var fit = fitter.Fit(anchor, 151, art.Width / (float)art.Height, null, MoGeDepth.PrepareInput(photo).Pixels);
            var known = input.RootElement.GetProperty("physicalEdges").EnumerateArray().Select(edge => (
                new SKPoint(edge[0][0].GetSingle(), edge[0][1].GetSingle()),
                new SKPoint(edge[1][0].GetSingle(), edge[1][1].GetSingle()))).ToArray();
            float[] Errors(PhotoSurfaceMesh? mesh) => mesh?.Atlas?.Seams.Select(seam => known.Min(edge =>
                Math.Max(LineDistance(seam[0], edge.Item1, edge.Item2), LineDistance(seam[1], edge.Item1, edge.Item2)))).ToArray() ?? [];
            if (fit != null && fit.Corners.IsValid)
            {
                using var result = Pixels.Clone(photo);
                var shape = new MockupSurfaceDetails(MockupSurfaceKind.PhotoSurface, default, default, Photo: fit);
                if (MockupSurfaceMapping.Accepts(fit.Corners, shape))
                {
                    using var pixels = new MockupSurfaceMapping(fit.Corners, shape).Render(art, photo.Info.Rect, false);
                    using (var graphics = new SKCanvas(result))
                        graphics.DrawImage(Pixels.ImageOf(pixels.Bitmap), pixels.Bounds.Left, pixels.Bounds.Top);
                    ImageFiles.Save(result, Path.Combine(output, $"box-{count}-faces-native-moge.png"), ExportFormat.Png);
                }
            }
            evidence.Add(new { expected = count, detected = fit?.Atlas?.FaceCount ?? (fit == null ? 0 : 1),
                knownFocal = 350, mogeFocal = map.Focal, accepted = fit != null, rawSeamErrorPx = Errors(raw),
                guidedSeamErrorPx = Errors(fit), seams = fit?.Atlas?.Seams });
        }
        File.WriteAllText(Path.Combine(output, "box-native-moge.json"),
            JsonSerializer.Serialize(new { inferences = analyzer.InferenceCount, cases = evidence }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static float LineDistance(SKPoint p, SKPoint a, SKPoint b)
    {
        var d = b - a;
        return MathF.Abs(d.X * (p.Y - a.Y) - d.Y * (p.X - a.X)) / d.Length;
    }

    private static (float A, float B, float C) Barycentric(SKPoint p, SKPoint a, SKPoint b, SKPoint c)
    {
        var s = b - a; var t = c - a; var q = p - a;
        var d = s.X * t.Y - s.Y * t.X;
        var u = (q.X * t.Y - q.Y * t.X) / d;
        var v = (s.X * q.Y - s.Y * q.X) / d;
        return (1 - u - v, u, v);
    }

    private static SKPoint? UV(SKPoint point, PhotoSurfaceAtlas atlas)
    {
        for (var i = 0; i < atlas.Triangles.Length; i += 3)
        {
            var a = atlas.Triangles[i]; var b = atlas.Triangles[i + 1]; var c = atlas.Triangles[i + 2];
            var (u, v, t) = Barycentric(point, atlas.Points[a], atlas.Points[b], atlas.Points[c]);
            if (!(u >= -.001f && v >= -.001f && t >= -.001f)) continue;
            return new(atlas.UV[a].X * u + atlas.UV[b].X * v + atlas.UV[c].X * t,
                atlas.UV[a].Y * u + atlas.UV[b].Y * v + atlas.UV[c].Y * t);
        }
        return null;
    }
}
