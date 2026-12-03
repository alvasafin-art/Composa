using System.Numerics;
using Composa.ColorManagement;
using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

internal sealed class SceneModelRaster(SKBitmap pixels, SKRectI bounds) : IDisposable
{
    public SKBitmap Pixels { get; } = pixels;
    public SKRectI Bounds { get; } = bounds;
    public void Dispose() => Pixels.Dispose();
}

/// <summary>Perspective-correct triangle rendering in camera space. Real-photo samples share the same depth scale.</summary>
internal static class SceneModelRenderer
{
    private static readonly Vector3 ShadowRay = Vector3.Normalize(new(.62f, .83f, .33f));
    private static readonly Vector3 KeyLight = -ShadowRay;
    private static readonly float[] Srgb = Enumerable.Range(0, 256).Select(i => (float)RgbProfile.Srgb.Transfer.Decode(i / 255d)).ToArray();
    private const float Degrees = MathF.PI / 180;

    private readonly record struct Vertex(Vector3 Camera, Vector2 UV, float Light);
    private readonly record struct Triangle(Vertex A, Vertex B, Vertex C, GlbMaterial Material);
    private readonly record struct Projected(SKPoint Position, Vector2 UV, float InvZ, float Light);

    public static SceneModelRaster Render(SceneModelEffect effect, Document document, int width, int height, bool interactive,
        SceneCameraProjection? whole = null, SceneCameraProjection? motion = null, Func<int, int, float>? photoZ = null,
        CancellationToken cancellation = default)
    {
        var state = effect.Controls.Validated();
        var map = effect.Map;
        var source = whole ?? new SceneCameraProjection(map, effect.Width, effect.Height, new SceneCameraPose());
        var cameraPose = motion ?? new SceneCameraProjection(map, effect.Width, effect.Height, new SceneCameraPose());
        var backProject = photoZ == null ? source : cameraPose;
        var z = state.FloorDepth > .001f ? state.FloorDepth : SceneCameraProjection.SampleDepth(map, state.FloorPoint.X, state.FloorPoint.Y, nearestValid: true);
        if (!float.IsFinite(z) || z <= 0) z = 3;
        var up = state.Up;
        var calibrationPoint = backProject.BackProject(state.FloorPoint.X * effect.Width, state.FloorPoint.Y * effect.Height, z);
        var anchorRay = backProject.BackProject(state.Position.X * effect.Width, state.Position.Y * effect.Height, 1);
        var distance = Vector3.Dot(up, anchorRay);
        var anchorZ = MathF.Abs(distance) > .003f ? Vector3.Dot(up, calibrationPoint) / distance : z;
        if (anchorZ < z * .15f || anchorZ > z * 5f) anchorZ = z;
        var anchor = anchorRay * anchorZ;
        var axisX = Vector3.Normalize(Vector3.Cross(Vector3.UnitZ, up));
        var axisZ = Vector3.Cross(axisX, up);
        var extent = effect.Asset.Maximum - effect.Asset.Minimum;
        var pivot = (effect.Asset.Maximum + effect.Asset.Minimum) * .5f;
        pivot.Y = effect.Asset.Minimum.Y;
        var scale = state.Size * effect.Width * z / backProject.SourceFocal / Math.Max(extent.X, Math.Max(extent.Y, extent.Z));
        var rotation = Quaternion.CreateFromYawPitchRoll(state.Yaw * Degrees, state.Pitch * Degrees, state.Roll * Degrees);
        var sx = width / (float)effect.Width;
        var sy = height / (float)effect.Height;
        var transformedUp = Whole(calibrationPoint + up) - Whole(calibrationPoint);
        var transformedPlane = Whole(calibrationPoint);
        var triangles = new List<(Projected A, Projected B, Projected C, GlbMaterial Material)>();
        var shadows = new List<(Projected A, Projected B, Projected C, GlbMaterial Material)>();
        foreach (var primitive in effect.Asset.Primitives)
        {
            cancellation.ThrowIfCancellationRequested();
            var sourceVertices = primitive.Vertices;
            var surface = new Vector3[sourceVertices.Length];
            var normals = new Vector3[sourceVertices.Length];
            for (var i = 0; i < surface.Length; i++)
            {
                surface[i] = anchor + Basis(Vector3.Transform(sourceVertices[i].Position - pivot, rotation)) * scale;
                normals[i] = Basis(Vector3.Transform(sourceVertices[i].Normal, rotation));
            }
            for (var k = 0; k < primitive.Indices.Length; k += 3)
            {
                if ((k & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                var a = primitive.Indices[k];
                var b = primitive.Indices[k + 1];
                var c = primitive.Indices[k + 2];
                var n = Vector3.Cross(surface[b] - surface[a], surface[c] - surface[a]);
                if (n.LengthSquared() < 1e-15f) continue;
                n = Vector3.Normalize(n);
                var tri = new Triangle(new(Whole(surface[a]), sourceVertices[a].Uv, Illumination(normals[a], n)),
                    new(Whole(surface[b]), sourceVertices[b].Uv, Illumination(normals[b], n)),
                    new(Whole(surface[c]), sourceVertices[c].Uv, Illumination(normals[c], n)), primitive.Material);
                var direction = Vector3.Cross(tri.B.Camera - tri.A.Camera, tri.C.Camera - tri.A.Camera);
                if (primitive.Material.DoubleSided || Vector3.Dot(direction, -tri.A.Camera) >= 0)
                    ClipAndProject(tri, triangles);
                if (state.Shadow > 0)
                    ClipAndProject(new(ShadowVertex(surface[a], sourceVertices[a].Uv), ShadowVertex(surface[b], sourceVertices[b].Uv),
                        ShadowVertex(surface[c], sourceVertices[c].Uv), primitive.Material), shadows);
            }
        }

        var frame = new SKRect(0, 0, width, height);
        if (triangles.Count + shadows.Count == 0)
            return new(Pixels.NewWorkingColor(1, 1, document.WorkingDepth, document.Profile), SKRectI.Create(1, 1));
        var bounds = SKRect.Empty;
        foreach (var (a, b, c, _) in triangles.Concat(shadows))
        {
            var box = new SKRect(Math.Min(a.Position.X, Math.Min(b.Position.X, c.Position.X)), Math.Min(a.Position.Y, Math.Min(b.Position.Y, c.Position.Y)),
                Math.Max(a.Position.X, Math.Max(b.Position.X, c.Position.X)), Math.Max(a.Position.Y, Math.Max(b.Position.Y, c.Position.Y)));
            bounds = SKRect.Union(bounds, box);
        }
        var sigma = state.Softness * Math.Min(sx, sy);
        bounds.Inflate(sigma * 3 + 2, sigma * 3 + 2);
        bounds.Intersect(frame);
        if (bounds.IsEmpty) return new(Pixels.NewWorkingColor(1, 1, document.WorkingDepth, document.Profile), SKRectI.Create(1, 1));
        var crop = Geometry.RoundOut(bounds);
        if (!DocumentLimits.FitsSurface(crop.Width, crop.Height, 16) || (long)crop.Width * crop.Height > 28_000_000)
            throw new InvalidOperationException("The projected GLB exceeds the supported raster memory.");
        var aa = !interactive && crop.Width * crop.Height <= 460_000 ? 2 : 1;
        var w = crop.Width * aa;
        var h = crop.Height * aa;
        var depth = new float[w * h];
        Array.Fill(depth, float.PositiveInfinity);
        using var linear = Pixels.NewWorkingColor(w, h, ColorDepth.Sixteen, RgbProfile.Srgb);
        var target = new PixelBuffer(linear);
        if (shadows.Count > 0)
        {
            var coverage = new byte[w * h];
            foreach (var tri in shadows) Draw(tri, coverage);
            using var mask = Pixels.NewMask(w, h);

            unsafe
            {
                for (var y = 0; y < h; y++)
                    coverage.AsSpan(y * w, w).CopyTo(new Span<byte>((byte*)mask.GetPixels() + y * mask.RowBytes, w));
            }
            using var soft = Pixels.NewMask(w, h);
            using (var canvas = new SKCanvas(soft))
            using (var blur = SKImageFilter.CreateBlur(sigma * aa, sigma * aa))
            using (var paint = new SKPaint { ImageFilter = blur })
            using (var image = SKImage.FromBitmap(mask)) canvas.DrawImage(image, 0, 0, paint);
            unsafe
            {
                var data = (byte*)soft.GetPixels();
                for (var y = 0; y < h; y++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    for (var x = 0; x < w; x++)
                    {
                        var coverageValue = data[y * soft.RowBytes + x] / 255f;
                        if (coverageValue < .003f) continue;
                        var px = crop.Left + (x + .5f) / aa;
                        var py = crop.Top + (y + .5f) / aa;
                        var known = DepthAt((int)px, (int)py);
                        if (known <= 0) continue;
                        var mapped = ReceiverDepth(px, py);
                        if (mapped <= 0 || MathF.Abs(known - mapped) > mapped * (.10f + state.OcclusionBias)) continue;
                        target.Write(x, y, new PixelValue(0, 0, 0, coverageValue * state.Shadow));
                    }
                }
            }
        }
        foreach (var triangle in triangles.Where(item => item.Material.Alpha != GlbAlpha.Blend)) Draw(triangle, null);
        foreach (var triangle in triangles.Where(item => item.Material.Alpha == GlbAlpha.Blend)
                     .OrderBy(item => item.A.InvZ + item.B.InvZ + item.C.InvZ)) Draw(triangle, null);

        using var averaged = aa == 1 ? null : Pixels.NewWorkingColor(crop.Width, crop.Height, ColorDepth.Sixteen, RgbProfile.Srgb);
        if (averaged != null)
        {
            var output = new PixelBuffer(averaged);
            for (var y = 0; y < crop.Height; y++)
                for (var x = 0; x < crop.Width; x++)
                    output.Write(x, y, (target.Read(x * 2, y * 2) + target.Read(x * 2 + 1, y * 2) + target.Read(x * 2, y * 2 + 1) + target.Read(x * 2 + 1, y * 2 + 1)) * .25f);
        }
        var working = Pixels.ConvertWorking(averaged ?? linear, document.WorkingDepth, document.Profile);
        return new(working, crop);

        Vector3 Basis(Vector3 p) => axisX * p.X + up * p.Y + axisZ * p.Z;
        Vector3 Whole(Vector3 p) => source.Transform(cameraPose.Transform(p));
        float Illumination(Vector3 vertex, Vector3 normal) =>
            .56f + .44f * Math.Max(0, Vector3.Dot(vertex.LengthSquared() > 1e-7f ? Vector3.Normalize(vertex) : normal, KeyLight));
        Vertex ShadowVertex(Vector3 value, Vector2 uv)
        {
            var denominator = Vector3.Dot(up, ShadowRay);
            var shift = MathF.Abs(denominator) < .06f ? 0 : Vector3.Dot(up, calibrationPoint - value) / denominator;
            return new(Whole(value + ShadowRay * Math.Max(0, shift)), uv, 1);
        }

        float DepthAt(int x, int y) => photoZ?.Invoke(x, y) ??
            SceneCameraProjection.SampleDepth(map, (x + .5f) / width, (y + .5f) / height);
        float ReceiverDepth(float x, float y)
        {
            var focal = source.DestinationFocal * cameraPose.DestinationFocal / cameraPose.SourceFocal;
            var ray = new Vector3((x / sx - effect.Width * .5f) / focal, (y / sy - effect.Height * .5f) / focal, 1);
            var divisor = Vector3.Dot(ray, transformedUp);
            return MathF.Abs(divisor) < .001f ? 0 : Vector3.Dot(transformedUp, transformedPlane) / divisor;
        }

        void ClipAndProject(Triangle t, List<(Projected A, Projected B, Projected C, GlbMaterial Material)> sink)
        {
            const float near = .02f;
            if (t.A.Camera.Z >= near && t.B.Camera.Z >= near && t.C.Camera.Z >= near)
            {
                sink.Add((Project(t.A), Project(t.B), Project(t.C), t.Material));
                return;
            }
            Span<Vertex> inputs = [t.A, t.B, t.C];
            Span<Vertex> clipped = stackalloc Vertex[5];
            var count = 0;
            var previous = inputs[^1];
            foreach (var current in inputs)
            {
                if ((previous.Camera.Z >= near) != (current.Camera.Z >= near))
                {
                    var u = (near - previous.Camera.Z) / (current.Camera.Z - previous.Camera.Z);
                    clipped[count++] = new(Vector3.Lerp(previous.Camera, current.Camera, u), Vector2.Lerp(previous.UV, current.UV, u), previous.Light + (current.Light - previous.Light) * u);
                }
                if (current.Camera.Z >= near) clipped[count++] = current;
                previous = current;
            }
            for (var i = 2; i < count; i++) sink.Add((Project(clipped[0]), Project(clipped[i - 1]), Project(clipped[i]), t.Material));
        }

        Projected Project(Vertex v)
        {
            var image = cameraPose.ImageThrough(source, v.Camera);
            return new(new(image.X * sx, image.Y * sy), v.UV, 1 / v.Camera.Z, v.Light);
        }

        void Draw((Projected A, Projected B, Projected C, GlbMaterial Material) triangle, byte[]? coverage)
        {
            cancellation.ThrowIfCancellationRequested();
            var (a, b, c, material) = triangle;
            var det = Cross(b.Position - a.Position, c.Position - a.Position);
            if (!float.IsFinite(det) || MathF.Abs(det) < 1e-6f) return;
            var inverse = 1 / det;
            int Min(float f, int start, int max) => Math.Clamp((int)MathF.Floor(Math.Clamp(f - start, -1, max + 1) * aa), 0, max * aa);
            int Max(float f, int start, int max) => Math.Clamp((int)MathF.Ceiling(Math.Clamp(f - start, -1, max + 1) * aa), 0, max * aa);
            var left = Min(Math.Min(a.Position.X, Math.Min(b.Position.X, c.Position.X)), crop.Left, crop.Width);
            var right = Max(Math.Max(a.Position.X, Math.Max(b.Position.X, c.Position.X)), crop.Left, crop.Width);
            var top = Min(Math.Min(a.Position.Y, Math.Min(b.Position.Y, c.Position.Y)), crop.Top, crop.Height);
            var bottom = Max(Math.Max(a.Position.Y, Math.Max(b.Position.Y, c.Position.Y)), crop.Top, crop.Height);
            if (left >= right || top >= bottom) return;
            var ab = b.Position - a.Position;
            var ac = c.Position - a.Position;
            var sampler = material.Texture is { } texture ? new PixelBuffer(texture.Pixels) : default;
            for (var y = top; y < bottom; y++)
                for (var x = left; x < right; x++)
                {
                    var p = new SKPoint(crop.Left + (x + .5f) / aa, crop.Top + (y + .5f) / aa);
                    var q = p - a.Position;
                    var wb = Cross(q, ac) * inverse;
                    var wc = Cross(ab, q) * inverse;
                    var wa = 1 - wb - wc;
                    if (wa < 0 || wb < 0 || wc < 0) continue;
                    wa *= a.InvZ; wb *= b.InvZ; wc *= c.InvZ;
                    var sampleZ = 1 / (wa + wb + wc);
                    var index = y * w + x;
                    if (coverage == null)
                    {
                        if (sampleZ >= depth[index]) continue;
                        var known = state.Occlude ? DepthAt((int)p.X, (int)p.Y) : 0;
                        if (known > 0 && sampleZ > known * (1 + state.OcclusionBias) + .01f) continue;
                    }
                    if (coverage != null && material.Alpha == GlbAlpha.Opaque)
                    {
                        coverage[index] = 255;
                        continue;
                    }
                    var uv = (a.UV * wa + b.UV * wb + c.UV * wc) * sampleZ;
                    var value = material.Color * (material.Texture is { } binding ? Texel(binding, sampler, uv) : Vector4.One);
                    if (material.Alpha == GlbAlpha.Mask && value.W < material.Cutoff) continue;
                    var alpha = material.Alpha == GlbAlpha.Blend ? value.W : 1;
                    if (alpha < .003f) continue;
                    if (coverage != null)
                    {
                        coverage[index] = Math.Max(coverage[index], (byte)MathF.Round(alpha * 255));
                        continue;
                    }
                    var energy = material.Unlit ? 1 : (a.Light * wa + b.Light * wb + c.Light * wc) * sampleZ;
                    var colored = new PixelValue(Encode(value.X * energy) * alpha, Encode(value.Y * energy) * alpha, Encode(value.Z * energy) * alpha, alpha);
                    target.Write(x, y, colored + target.Read(x, y) * (1 - alpha));
                    if (material.Alpha != GlbAlpha.Blend) depth[index] = sampleZ;
                }
        }
    }

    private static float Cross(SKPoint a, SKPoint b) => a.X * b.Y - a.Y * b.X;
    private static float Encode(float v) => v <= .0031308f ? v * 12.92f : 1.055f * MathF.Pow(Math.Clamp(v, 0, 1), 1 / 2.4f) - .055f;

    private static Vector4 Texel(GlbTexture texture, PixelBuffer pixels, Vector2 uv)
    {
        float x = uv.X * pixels.Width - .5f, y = uv.Y * pixels.Height - .5f;
        if (texture.Nearest) return Fetch((int)MathF.Floor(x + .5f), (int)MathF.Floor(y + .5f));
        var left = (int)MathF.Floor(x);
        var top = (int)MathF.Floor(y);
        return Vector4.Lerp(Vector4.Lerp(Fetch(left, top), Fetch(left + 1, top), x - left),
            Vector4.Lerp(Fetch(left, top + 1), Fetch(left + 1, top + 1), x - left), y - top);

        Vector4 Fetch(int i, int j)
        {
            var value = pixels.Read(Wrap(i, pixels.Width, texture.WrapS), Wrap(j, pixels.Height, texture.WrapT)).Straight;
            float Decode(float v) => Srgb[Math.Clamp((int)MathF.Round(v * 255), 0, 255)];
            return new(Decode(value.R), Decode(value.G), Decode(value.B), value.A);
        }
        static int Wrap(int i, int size, int mode)
        {
            if (mode == 33071) return Math.Clamp(i, 0, size - 1);
            var n = mode == 33648 ? size * 2 : size;
            var j = (i % n + n) % n;
            return j < size ? j : n - 1 - j;
        }
    }
}
