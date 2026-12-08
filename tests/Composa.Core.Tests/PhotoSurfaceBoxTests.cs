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
        // Check physical dimensions while changing faces, independent of the screen-size preference.
        draft.SetFixedScreenSize(false);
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
                movedAnchor = new[] {moved.Anchor.X,moved.Anchor.Y}, angleChange, manualAngle = moved.ManualAngle,
                camera = new { center = new[] {center.X,center.Y,center.Z}, half=new[] {size.X,size.Y,size.Z},
                    rotation=new[] {rotation.X,rotation.Y,rotation.Z,rotation.W}, anchorDepth=Probe(anchor.X,anchor.Y).Z },
                referenceAtlas = new ReferenceAtlas(atlas.Points.Select(p => new[] {p.X,p.Y}).ToArray(),
                    atlas.UV.Select(p => new[] {p.X,p.Y}).ToArray(), atlas.Coverage, atlas.Triangles) },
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
            var truth = input.RootElement.GetProperty("camera");
            var rotation = new Quaternion(truth.GetProperty("rotation")[0].GetSingle(), truth.GetProperty("rotation")[1].GetSingle(),
                truth.GetProperty("rotation")[2].GetSingle(), truth.GetProperty("rotation")[3].GetSingle());
            Vector3 Vec(string key)
            {
                var a = truth.GetProperty(key);
                return new Vector3(a[0].GetSingle(), a[1].GetSingle(), a[2].GetSingle());
            }
            var center = Vec("center");
            var half = Vec("half");
            var origin = Vector3.Transform(-center, Quaternion.Conjugate(rotation));
            var actualDepth = truth.GetProperty("anchorDepth").GetSingle();
            var estimatedDepth = map.Depth[(int)(anchor.Y * map.Height / photo.Height) * map.Width +
                (int)(anchor.X * map.Width / photo.Width)];
            var scale = actualDepth / estimatedDepth;
            var metricMap = new MoGeMap(map.Width, map.Height, map.Focal, map.Depth.Select(z => z * scale).ToArray(), map.Normal);
            var fixedSize = input.RootElement.GetProperty("fixedWorldSize");
            var fixedSizeFit = fit == null ? null : new PhotoSurfaceProjection(metricMap, SKMatrix.Identity, photo.Width, photo.Height)
                .Fit(anchor, 0, 1, fit with { WorldWidth = fixedSize[0].GetSingle(), WorldHeight = fixedSize[1].GetSingle(),
                    ManualAngle = 0, Roll = 0 }, MoGeDepth.PrepareInput(photo).Pixels);

            var reference = JsonSerializer.Deserialize<ReferenceAtlas>(
                input.RootElement.GetProperty("referenceAtlas").GetRawText())!;
            var knownAtlas = new PhotoSurfaceAtlas(count, reference.Screen.Select(a => new SKPoint(a[0], a[1])).ToArray(),
                reference.Texture.Select(a => new SKPoint(a[0], a[1])).ToArray(), reference.Coverage, reference.Indices, []);
            var interior = new List<object>();
            object? coverage = null;
            if (fixedSizeFit?.Atlas is { } observed)
            {
                using var result = Pixels.Clone(photo);
                var recipe = new MockupSurfaceDetails(MockupSurfaceKind.PhotoSurface, default, default, Photo: fixedSizeFit);
                using (var mapped = new MockupSurfaceMapping(fixedSizeFit.Corners, recipe).Render(art, photo.Info.Rect, false))
                using (var surface = new SKCanvas(result))
                    surface.DrawImage(Pixels.ImageOf(mapped.Bitmap), mapped.Bounds.Left, mapped.Bounds.Top);
                ImageFiles.Save(result, Path.Combine(output, $"box-{count}-faces-native-fixed-size.png"), ExportFormat.Png);
                coverage = MeasureAtlasCoverage(photo, count, fixedSizeFit, knownAtlas, FaceAt, known, output);
                for (var face = 0; face < 3; face++)
                {
                    var err = new List<double>(); var lengthH = new List<double>(); var lengthV = new List<double>();
                    var angleH = new List<double>(); var angleV = new List<double>();
                    var onFace = 0; var siteCount = 0; var pixels = 0;
                    for (var y = 1; y < photo.Height - 1; y++)
                    for (var x = 1; x < photo.Width - 1; x++)
                        if (FaceAt(new SKPoint(x + .5f, y + .5f)) == face && result.GetPixel(x, y) != photo.GetPixel(x, y)) pixels++;
                    for (var j = 2; j < 39; j++)
                    for (var i = 2; i < 39; i++)
                    {
                        var site = new SKPoint(i / 40f, j / 40f);
                        var h = site + new SKPoint(.019f, 0); var v = site + new SKPoint(0, .019f);
                        if (Projection(knownAtlas, site) is not { } expectedPoint || Projection(knownAtlas, h) is not { } expectedH ||
                            Projection(knownAtlas, v) is not { } expectedV || FaceAt(expectedPoint) != face ||
                            FaceAt(expectedH) != face || FaceAt(expectedV) != face || known.Any(e =>
                                LineDistance(expectedPoint, e.Item1, e.Item2) < 2)) continue;
                        siteCount++;
                        if (Projection(observed, site) is not { } pos || Projection(observed, h) is not { } posH ||
                            Projection(observed, v) is not { } posV) continue;
                        if (FaceAt(pos) == face) onFace++;
                        err.Add(SKPoint.Distance(pos, expectedPoint));
                        Add(expectedH - expectedPoint, posH - pos, angleH, lengthH);
                        Add(expectedV - expectedPoint, posV - pos, angleV, lengthV);
                        static void Add(SKPoint exact, SKPoint actual, List<double> angle, List<double> length)
                        {
                            if (exact.Length < .1f || actual.Length < .1f) return;
                            var cross = exact.X * actual.Y - exact.Y * actual.X;
                            var dot = exact.X * actual.X + exact.Y * actual.Y;
                            angle.Add(Math.Abs(Math.Atan2(cross, dot) * 180 / Math.PI));
                            length.Add(actual.Length / exact.Length);
                        }
                    }
                    if (siteCount == 0) continue;
                    var rms = err.Count == 0 ? double.PositiveInfinity : Math.Sqrt(err.Average(v => v * v));
                    var hAngle = Median(angleH) ?? 180; var vAngle = Median(angleV) ?? 180;
                    var hRatio = Median(lengthH) ?? 0; var vRatio = Median(lengthV) ?? 0;
                    Assert.InRange(rms, 0, 7.3);
                    Assert.InRange(hAngle, 0, 4.1); Assert.InRange(vAngle, 0, 4.1);
                    Assert.InRange(hRatio, .84, 1.19); Assert.InRange(vRatio, .84, 1.19);
                    Assert.True(onFace >= siteCount * .69, $"The calibrated face {face} did not retain enough of its UV interior.");
                    Assert.True(pixels > 500, $"The final raster does not show the artwork on face {face}.");
                    interior.Add(new { face, top = face == 1, expectedSites = siteCount, samples = err.Count, sameFace = onFace, artworkPixels = pixels,
                        rmsPx = rms, horizontalAngleMedian = hAngle, verticalAngleMedian = vAngle,
                        horizontalLengthRatio = hRatio, verticalLengthRatio = vRatio });
                }
            }
            Assert.Equal(count, fit?.Atlas?.FaceCount);
            Assert.Equal(count, fixedSizeFit?.Atlas?.FaceCount);
            Assert.Equal(count, interior.Count);
            evidence.Add(new { expected = count, detected = fit?.Atlas?.FaceCount ?? (fit == null ? 0 : 1),
                knownFocal = 350, mogeFocal = map.Focal, accepted = fit != null, rawSeamErrorPx = Errors(raw),
                guidedSeamErrorPx = Errors(fit), seams = fit?.Atlas?.Seams,
                commonPhysicalSize = new[] { fixedSize[0].GetSingle(), fixedSize[1].GetSingle() }, anchorDepthRatio = scale,
                fixedSizeFaces = fixedSizeFit?.Atlas?.FaceCount, coverage, interior });

            static double? Median(List<double> x) => x.Count == 0 ? null : x.Order().ElementAt(x.Count / 2);
            int FaceAt(SKPoint p)
            {
                var ray = Vector3.Transform(new Vector3((p.X - photo.Width * .5f) / 350, (p.Y - photo.Height * .5f) / 350, 1),
                    Quaternion.Conjugate(rotation));
                var result = -1; float near = 0, far = float.PositiveInfinity;
                for (var i = 0; i < 3; i++)
                {
                    if (MathF.Abs(ray[i]) < 1e-7f)
                    {
                        if (MathF.Abs(origin[i]) > half[i]) return -1;
                        continue;
                    }
                    var lo = (-half[i] - origin[i]) / ray[i]; var hi = (half[i] - origin[i]) / ray[i];
                    if (lo > hi) (lo, hi) = (hi, lo);
                    if (lo > near) { near = lo; result = i; }
                    far = MathF.Min(far, hi);
                    if (far < near) return -1;
                }
                return result;
            }
        }
        File.WriteAllText(Path.Combine(output, "box-native-moge.json"),
            JsonSerializer.Serialize(new { inferences = analyzer.InferenceCount, cases = evidence }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static object MeasureAtlasCoverage(SKBitmap photo, int count, PhotoSurfaceMesh model, PhotoSurfaceAtlas calibrated,
        Func<SKPoint, int> trace, (SKPoint A, SKPoint B)[] edges, string output)
    {
        const int samples = 8;
        var w = photo.Width;
        var h = photo.Height;
        using var white = Pixels.NewColor(100, 81);
        white.Erase(SKColors.White);
        using var translucent = Pixels.NewColor(100, 81);
        translucent.Erase(SKColors.White.WithAlpha(114));
        var shape = new MockupSurfaceDetails(MockupSurfaceKind.PhotoSurface, default, default, Photo: model);
        var mapping = new MockupSurfaceMapping(model.Corners, shape);
        using var render = mapping.Render(white, photo.Info.Rect, false);
        using var transparent = mapping.Render(translucent, photo.Info.Rect, false);
        var light = new MockupIllumination(photo);
        using var lit = mapping.RenderLit(white, photo.Info.Rect, false, light, SKMatrix.Identity, .85);
        var sourceAlpha = IndependentCoverage(calibrated, requireHit: true);
        var geometryAlpha = IndependentCoverage(model.Atlas!, requireHit: false);
        using var actual = Pixels.NewColor(w, h);
        using var expected = Pixels.NewColor(w, h);
        var actualPixels = new SKColor[w * h];
        var expectedPixels = new SKColor[w * h];
        var foldCount = 0; var outlineCount = 0; var densityCount = 0; var lightChanges = 0;
        var semiMaxError = 0; var insideStrong = 0; var exteriorLeak = 0;
        double foldError = 0, outlineError = 0, fractionalError = 0, deficiency = 0;
        var fractionalCount = 0;
        for (var y = 3; y < h - 3; y++)
        for (var x = 3; x < w - 3; x++)
        {
            var index = y * w + x;
            var reference = sourceAlpha[index] / 64f;
            var shapeOnly = geometryAlpha[index] / 64f;
            var outputAlpha = Value(render, x, y);
            var alpha = outputAlpha / 255f;
            actualPixels[index] = new SKColor(outputAlpha, outputAlpha, outputAlpha);
            var expectedByte = (byte)MathF.Round(reference * 255);
            expectedPixels[index] = new SKColor(expectedByte, expectedByte, expectedByte);
            if (Value(lit, x, y) != outputAlpha) lightChanges++;
            var point = new SKPoint(x + .5f, y + .5f);
            if (shapeOnly >= .99f)
            {
                densityCount++;
                deficiency += 1 - alpha;
                if (alpha >= .99f) insideStrong++;
                semiMaxError = Math.Max(semiMaxError, Math.Abs(Value(transparent, x, y) - Math.Round(114 * alpha)) > 2 ? 1 : 0);
            }
            if (shapeOnly is > 0 and < 1)
            {
                fractionalError += Math.Abs(shapeOnly - alpha);
                fractionalCount++;
            }
            if (reference == 1 && edges.Any(e => LineDistance(point, e.A, e.B) <= 2))
            {
                foldCount++;
                foldError += 1 - alpha;
            }
            var inside = sourceAlpha[(y - 3) * w + x] > 0 || sourceAlpha[(y + 3) * w + x] > 0 ||
                sourceAlpha[y * w + x - 3] > 0 || sourceAlpha[y * w + x + 3] > 0;
            var outside = sourceAlpha[(y - 3) * w + x] < 64 || sourceAlpha[(y + 3) * w + x] < 64 ||
                sourceAlpha[y * w + x - 3] < 64 || sourceAlpha[y * w + x + 3] < 64;
            if (inside && outside)
            {
                outlineCount++;
                outlineError += Math.Abs(reference - alpha);
            }
            if (alpha > .07f && trace(point) < 0 && trace(point + new SKPoint(2, 0)) < 0 &&
                trace(point - new SKPoint(2, 0)) < 0 && trace(point + new SKPoint(0, 2)) < 0 &&
                trace(point - new SKPoint(0, 2)) < 0) exteriorLeak++;
        }
        actual.Pixels = actualPixels;
        expected.Pixels = expectedPixels;
        ImageFiles.Save(actual, Path.Combine(output, $"box-{count}-render-alpha.png"), ExportFormat.Png);
        ImageFiles.Save(expected, Path.Combine(output, $"box-{count}-physical-alpha.png"), ExportFormat.Png);
        Assert.True(lightChanges == 0, "Lighting must never alter alpha.");
        Assert.True(semiMaxError == 0, "Input alpha and geometric alpha must multiply.");
        Assert.True(foldCount > 100 && fractionalCount > 70 && outlineCount > 300);
        if (Environment.GetEnvironmentVariable("COMPOSA_COVERAGE_REQUIRE_CURRENT") == "1")
        {
            Assert.True(deficiency / densityCount < .011, $"Expected opaque visible faces, lost {deficiency / densityCount:P2}.");
            Assert.True(fractionalError / fractionalCount < .13, "Expected an area-sampled silhouette in final rendering.");
            Assert.True(foldError / foldCount < .065, "A fold must not reveal its receiving photo through opaque artwork.");
        }
        return new { samplesPerAxis = samples, foldCount, foldMeanDeficit = foldError / foldCount,
            outlineCount, physicalOutlineMae = outlineError / outlineCount, densityCount, opaqueRatio = (double)insideStrong / densityCount,
            visibleMeanDeficit = deficiency / densityCount, fractionalCount, meshSubpixelMae = fractionalError / fractionalCount,
            exteriorLeak, lightChanges, semiMaxError };

        byte[] IndependentCoverage(PhotoSurfaceAtlas atlas, bool requireHit)
        {
            var pitch = w * samples;
            var height = h * samples;
            var mask = new bool[pitch * height];
            for (var i = 0; i < atlas.Triangles.Length; i += 3)
            {
                var a = atlas.Points[atlas.Triangles[i]];
                var b = atlas.Points[atlas.Triangles[i + 1]];
                var c = atlas.Points[atlas.Triangles[i + 2]];
                var left = Math.Max(0, (int)MathF.Floor(Math.Min(a.X, Math.Min(b.X, c.X)) * samples));
                var right = Math.Min(pitch, (int)MathF.Ceiling(Math.Max(a.X, Math.Max(b.X, c.X)) * samples));
                var top = Math.Max(0, (int)MathF.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y)) * samples));
                var bottom = Math.Min(height, (int)MathF.Ceiling(Math.Max(a.Y, Math.Max(b.Y, c.Y)) * samples));
                for (var y = top; y < bottom; y++)
                for (var x = left; x < right; x++)
                {
                    var k = y * pitch + x;
                    if (mask[k]) continue;
                    var ray = new SKPoint((x + .5f) / samples, (y + .5f) / samples);
                    var (u, v, t) = Barycentric(ray, a, b, c);
                    if (u >= 0 && v >= 0 && t >= 0 && (!requireHit || trace(ray) >= 0)) mask[k] = true;
                }
            }
            var sum = new byte[w * h];
            for (var y = 0; y < height; y++)
            for (var x = 0; x < pitch; x++)
                if (mask[y * pitch + x]) sum[y / samples * w + x / samples]++;
            return sum;
        }

        static byte Value(WarpedPixels frame, int x, int y) => frame.Bounds.Contains(x, y)
            ? frame.Bitmap.GetPixel(x - frame.Bounds.Left, y - frame.Bounds.Top).Alpha : (byte)0;
    }

    public sealed record ReferenceAtlas(float[][] Screen, float[][] Texture, byte[] Coverage, ushort[] Indices);

    private static SKPoint? Projection(PhotoSurfaceAtlas atlas, SKPoint uv)
    {
        for (var i = 0; i < atlas.Triangles.Length; i += 3)
        {
            var a = atlas.Triangles[i]; var b = atlas.Triangles[i + 1]; var c = atlas.Triangles[i + 2];
            var (u, v, t) = Barycentric(uv, atlas.UV[a], atlas.UV[b], atlas.UV[c]);
            if (!(u >= -.0001f && v >= -.0001f && t >= -.0001f)) continue;
            if (u*atlas.Coverage[a] + v*atlas.Coverage[b] + t*atlas.Coverage[c] < 150) return null;
            return new(atlas.Points[a].X*u + atlas.Points[b].X*v + atlas.Points[c].X*t,
                atlas.Points[a].Y*u + atlas.Points[b].Y*v + atlas.Points[c].Y*t);
        }
        return null;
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
