using Composa.Editing;
using Composa.Model;
using SkiaSharp;
using static Composa.Model.MockupSurfaceDetails;
using Composa.Vision;

namespace Composa.Rendering;

/// <summary>Maps one artwork texture to linked projective faces, a visible cylinder, or a smooth cloth lattice.</summary>
internal sealed class MockupSurfaceMapping
{
    private readonly MockupSurfaceDetails details;
    private readonly SKMatrix outside, faceLeft, faceRight, leftInverse, rightInverse;
    private readonly SKPoint firstRim, secondRim;
    private readonly float halfArc, edge, perspective;
    private readonly SKPoint[] fabric = [];

    public MockupSurfaceMapping(MockupQuad quad, MockupSurfaceDetails details)
    {
        this.details = details;
        outside = quad.Matrix;
        var a = details.CylinderBasePoint(outside, .5f, 0);
        var b = details.CylinderBasePoint(outside, .5f, 1);
        var axis = b - a;
        firstRim = details.First - a;
        secondRim = details.Second - b;
        halfArc = details.Arc * MathF.PI / 360;
        edge = MathF.Cos(halfArc);
        if (details.Kind == MockupSurfaceKind.Cylinder && axis.LengthSquared > 0)
        {
            // The front generator projects taller than the side generators in perspective.
            var front = details.Second - details.First;
            var ratio = (front.X * axis.X + front.Y * axis.Y) / axis.LengthSquared;
            if (ratio > 1 && ratio > edge)
                perspective = Math.Clamp((ratio - 1) / (ratio - edge), 0, Math.Max(0, edge));
        }
        if (details.Kind == MockupSurfaceKind.LinkedPlanes)
        {
            var left = new MockupQuad(quad.TopLeft, details.First, details.Second, quad.BottomLeft);
            var right = new MockupQuad(details.First, quad.TopRight, quad.BottomRight, details.Second);
            if (!left.IsValid || !right.IsValid) return;
            faceLeft = left.Matrix;
            faceRight = right.Matrix;
            faceLeft.TryInvert(out leftInverse);
            faceRight.TryInvert(out rightInverse);
            Valid = true;
        }
        else
        {
            if (details.Fabric is { } supports)
                fabric = [supports.Top - a, supports.Right - outside.MapPoint(1, .5f), supports.Bottom - b,
                    supports.Left - outside.MapPoint(0, .5f), supports.Center - outside.MapPoint(.5f, .5f)];
            Valid = details.Kind is MockupSurfaceKind.Cylinder or MockupSurfaceKind.Fabric or MockupSurfaceKind.PhotoSurface && CheckSurface();
        }
    }

    public bool Valid { get; }

    private bool CheckSurface()
    {
        if (details.Kind == MockupSurfaceKind.PhotoSurface && details.Photo?.IsValid != true ||
            details.Kind == MockupSurfaceKind.Fabric && fabric.Length != 5 ||
            details.Kind == MockupSurfaceKind.Cylinder && (details.Arc is < 25 or > 178 || details.Rim is < -MaximumRim or > MaximumRim))
            return false;
        if (details.Photo?.Atlas is { IsValid: true } || details.Photo?.Stamp is { IsValid: true }) return true;
        var divisions = details.Kind == MockupSurfaceKind.PhotoSurface ? PhotoSurfaceMesh.Side - 1 : 10;
        var expected = MathF.Sign(Cross(outside.MapPoint(1, 0) - outside.MapPoint(0, 0), outside.MapPoint(0, 1) - outside.MapPoint(0, 0)));
        for (var y = 0; y < divisions; y++)
        for (var x = 0; x < divisions; x++)
        {
            var a = Point(x / (float)divisions, y / (float)divisions);
            var b = Point((x + 1) / (float)divisions, y / (float)divisions);
            var c = Point((x + 1) / (float)divisions, (y + 1) / (float)divisions);
            var d = Point(x / (float)divisions, (y + 1) / (float)divisions);
            if (!(Cross(b - a, c - a) * expected > .001f && Cross(c - a, d - a) * expected > .001f))
                return false;
        }
        return true;
    }

    public static bool Accepts(MockupQuad quad, MockupSurfaceDetails? value) => value == null ||
        (quad.IsValid && value.ExtraPoints.All(point => float.IsFinite(point.X) && float.IsFinite(point.Y)) &&
            float.IsFinite(value.Join) && value.Join is >= .10f and <= .90f && float.IsFinite(value.Arc) && float.IsFinite(value.Rim) &&
            new MockupSurfaceMapping(quad, value).Valid);

    private static float Cross(SKPoint a, SKPoint b) => a.X * b.Y - a.Y * b.X;
    private static SKPoint Lerp(SKPoint a, SKPoint b, float amount) => a + Scale(b - a, amount);

    public SKPoint Point(float u, float v)
    {
        if (details.Kind == MockupSurfaceKind.PhotoSurface) return details.Photo!.At(u, v).Point;
        if (details.Kind == MockupSurfaceKind.LinkedPlanes)
        {
            var seam = Lerp(faceLeft.MapPoint(1, v), faceRight.MapPoint(0, v), .5f);
            // Both faces use the same world point on the edge for a given V.
            return u <= details.Join
                ? faceLeft.MapPoint(u / details.Join, leftInverse.MapPoint(seam).Y)
                : faceRight.MapPoint((u - details.Join) / (1 - details.Join), rightInverse.MapPoint(seam).Y);
        }
        if (details.Kind == MockupSurfaceKind.Cylinder)
        {
            var (across, along) = details.CylinderBendsVertically ? (v, u) : (u, v);
            var theta = (2 * across - 1) * halfArc;
            var cosine = MathF.Cos(theta);
            var denominator = 1 - perspective * cosine;
            var curved = MathF.Sin(theta) / MathF.Sin(halfArc) * (1 - perspective * edge) / denominator;
            var arc = (cosine - edge) / (1 - edge) * (1 - perspective) / denominator;
            return details.CylinderBasePoint(outside, (1 + curved) * .5f, along) + Scale(Lerp(firstRim, secondRim, along), arc);
        }
        var um = 4 * u * (1 - u);
        var vm = 4 * v * (1 - v);
        return outside.MapPoint(u, v) + Scale(fabric[0], um * (1 - v) * (1 - 2 * v)) +
            Scale(fabric[1], u * (2 * u - 1) * vm) + Scale(fabric[2], um * v * (2 * v - 1)) +
            Scale(fabric[3], (1 - u) * (1 - 2 * u) * vm) + Scale(fabric[4], um * vm);
    }

    public SKPoint[][] Lines()
    {
        if (details.Photo?.Atlas is { Seams.Length: > 0 } atlas) return atlas.Seams;
        var horizontal = details.Kind is MockupSurfaceKind.Fabric or MockupSurfaceKind.PhotoSurface ? new[] { 0f, .25f, .5f, .75f, 1f } : [0f, 1f];
        var vertical = details.Kind switch
        {
            MockupSurfaceKind.LinkedPlanes => new[] { 0f, details.Join, 1f },
            MockupSurfaceKind.Cylinder => [0f, .5f, 1f],
            _ => [0f, .25f, .5f, .75f, 1f]
        };
        if (details.Kind == MockupSurfaceKind.Cylinder && details.CylinderBendsVertically)
            (horizontal, vertical) = (vertical, horizontal);
        return horizontal.Select(v => Enumerable.Range(0, 33).Select(i => Point(i / 32f, v)).ToArray())
            .Concat(vertical.Select(u => Enumerable.Range(0, 25).Select(i => Point(u, i / 24f)).ToArray())).ToArray();
    }

    public WarpedPixels RenderLit(SKBitmap texture, SKRectI canvasBounds, bool interactive, MockupIllumination? illumination,
        SKMatrix photoPlacement, double strength, double textureStrength = 0, MockupMasking? masking = null, MoGeMap? geometry = null)
    {
        var mapped = details.Photo is { Stamp: { } stamp } mesh && geometry != null
            ? SurfaceStampRenderer.Render(texture, canvasBounds, interactive, stamp, mesh.ManualAngle, geometry)
            : Render(texture, canvasBounds, interactive);
        if (illumination == null || strength <= 0 && textureStrength <= 0 && masking?.Active != true) return mapped;
        try
        {
            var bounds = mapped.Bounds;
            var placement = SKMatrix.CreateScale(bounds.Width, bounds.Height)
                .PostConcat(SKMatrix.CreateTranslation(bounds.Left, bounds.Top));
            var lit = illumination.Apply(mapped.Bitmap, placement, photoPlacement, strength, textureStrength, masking, geometry);
            if (ReferenceEquals(lit, mapped.Bitmap)) return mapped;
            mapped.Dispose();
            return new(lit, bounds);
        }
        catch { mapped.Dispose(); throw; }
    }

    public WarpedPixels Render(SKBitmap texture, SKRectI canvasBounds, bool interactive)
    {
        var photo = details.Kind == MockupSurfaceKind.PhotoSurface ? details.Photo : null;
        if (photo?.Atlas is { } atlas)
            return RenderTriangles(texture, canvasBounds, interactive, atlas.Points,
                atlas.UV.Select(p => new SKPoint(p.X * texture.Width, p.Y * texture.Height)).ToArray(),
                atlas.Coverage.Select(a => SKColors.White.WithAlpha(a)).ToArray(), atlas.Triangles);
        var nx = photo != null ? PhotoSurfaceMesh.Side - 1 : interactive ? 28 : 80;
        var ny = photo != null ? PhotoSurfaceMesh.Side - 1 : interactive ? 12 : 40;
        if (details.Kind == MockupSurfaceKind.Cylinder && details.CylinderBendsVertically)
            (nx, ny) = (ny, nx);
        var positions = new SKPoint[(nx + 1) * (ny + 1)];
        var uv = new SKPoint[positions.Length];
        var coverage = photo == null ? null : new SKColor[positions.Length];
        var indices = new ushort[nx * ny * 6];
        for (var y = 0; y <= ny; y++)
        for (var x = 0; x <= nx; x++)
        {
            var v = y / (float)ny;
            var u = x / (float)nx;
            if (details.Kind == MockupSurfaceKind.LinkedPlanes)
                u = x <= nx / 2 ? u * 2 * details.Join : details.Join + (u * 2 - 1) * (1 - details.Join);
            var i = y * (nx + 1) + x;
            positions[i] = photo == null ? Point(u, v) : photo.Points[i];
            if (coverage != null) coverage[i] = SKColors.White.WithAlpha(photo!.Coverage[i]);
            uv[i] = new(u * texture.Width, v * texture.Height);
        }
        var at = 0;
        for (var y = 0; y < ny; y++)
        for (var x = 0; x < nx; x++)
        {
            var a = (ushort)(y * (nx + 1) + x);
            var b = (ushort)(a + 1);
            var d = (ushort)(a + nx + 1);
            var c = (ushort)(d + 1);
            indices[at++] = a;
            indices[at++] = b;
            indices[at++] = c;
            indices[at++] = a;
            indices[at++] = c;
            indices[at++] = d;
        }
        return RenderTriangles(texture, canvasBounds, interactive, positions, uv, coverage, indices);
    }

    private WarpedPixels RenderTriangles(SKBitmap texture, SKRectI canvasBounds, bool interactive,
        SKPoint[] positions, SKPoint[] uv, SKColor[]? coverage, ushort[] indices)
    {
        var extent = new SKRect(positions.Min(p => p.X), positions.Min(p => p.Y), positions.Max(p => p.X), positions.Max(p => p.Y));
        extent.Inflate(2, 2);
        extent.Intersect((SKRect)canvasBounds);
        var bounds = extent.IsEmpty ? SKRectI.Create(1, 1) : Geometry.RoundOut(extent);
        var scale = interactive ? Math.Min(1f, 285f / Math.Max(bounds.Width, bounds.Height)) : 1;
        var w = Math.Max(1, (int)MathF.Ceiling(bounds.Width * scale));
        var h = Math.Max(1, (int)MathF.Ceiling(bounds.Height * scale));
        if (!DocumentLimits.FitsSurface(w, h, texture.BytesPerPixel))
            throw new InvalidOperationException("The mockup surface exceeds the supported surface dimensions.");
        var image = Pixels.NewLike(texture, w, h);
        try
        {
            // Draw the UV triangles once at sample resolution, then resolve the
            // entire coverage. Independently antialiasing triangles would cut
            // transparent seams through the shared interior of the artwork.
            // Bound scratch memory per tile even for large RGB16 documents.
            var factor = interactive || (long)w * h > 2_250_000 ? 2 : 4;
            // Average subpixel radiance in linear light. Averaging encoded RGB
            // darkens thin bright lines and type as the surface turns away.
            using var linear = texture.ColorSpace?.ToLinearGamma() ?? SKColorSpace.CreateSrgbLinear();
            var sampleType = texture.ColorType == SKColorType.RgbaF32 ? SKColorType.RgbaF32 : SKColorType.RgbaF16;
            const int tileSize = 512;
            using var shader = Pixels.ImageOf(texture).ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Linear));
            using var paint = new SKPaint { Shader = shader, Color = SKColors.White, BlendMode = SKBlendMode.Src };
            using var mesh = SKVertices.CreateCopy(SKVertexMode.Triangles, positions, uv, coverage, indices);
            using var output = new SKCanvas(image);
            using var copy = new SKPaint { BlendMode = SKBlendMode.Src };
            for (var y = 0; y < h; y += tileSize)
            for (var x = 0; x < w; x += tileSize)
            {
                var tw = Math.Min(tileSize, w - x);
                var th = Math.Min(tileSize, h - y);
                using var samples = new SKBitmap(new SKImageInfo(tw * factor, th * factor, sampleType, SKAlphaType.Premul, linear));
                using (var canvas = new SKCanvas(samples))
                {
                    canvas.Clear(SKColors.Transparent);
                    canvas.Translate(-x * factor, -y * factor);
                    canvas.Scale((float)w / bounds.Width * factor, (float)h / bounds.Height * factor);
                    canvas.Translate(-bounds.Left, -bounds.Top);
                    canvas.DrawVertices(mesh, SKBlendMode.Modulate, paint);
                }

                using var half = factor == 4 ? new SKBitmap(new SKImageInfo(tw * 2, th * 2, sampleType, SKAlphaType.Premul, linear)) : null;
                if (half != null)
                {
                    using var resolve = new SKCanvas(half);
                    using var sampledImage = SKImage.FromBitmap(samples);
                    resolve.DrawImage(sampledImage, SKRect.Create(half.Width, half.Height),
                        new SKSamplingOptions(SKFilterMode.Linear), copy);
                }
                using var tileImage = SKImage.FromBitmap(half ?? samples);
                output.DrawImage(tileImage, SKRect.Create(x, y, tw, th),
                    new SKSamplingOptions(SKFilterMode.Linear), copy);
            }
            return new(image, bounds);
        }
        catch { image.Dispose(); throw; }
    }
}
