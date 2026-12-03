using System.Numerics;
using Composa.Model;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public class PhotoSurfaceReceiverTests
{
    [Theory]
    [InlineData(.17f, 21, 1.55f)]
    [InlineData(-.21f, -17, .82f)]
    [InlineData(0, -8, 1.38f)]
    public void Moving_the_same_artwork_keeps_its_physical_size_on_a_closed_receiver(float slope, int roll, float focalBias)
    {
        const int w = 480, h = 414;
        const float focal = 382, halfHeight = .96f, radius = .89f, width = .88f, height = .48f;
        var center = new Vector3(.22f, -.09f, 3.85f);
        var rotation = Quaternion.CreateFromYawPitchRoll(0, .065f, roll * MathF.PI / 180);
        var inv = Quaternion.Conjugate(rotation);
        var origin = Vector3.Transform(-center, inv);
        var photo = new byte[8 + 3 * w * h];
        var depth = new float[w * h];
        var normals = new float[3 * w * h];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var ray = Vector3.Transform(new Vector3((x + .5f - w / 2f) / focal, (y + .5f - h / 2f) / focal, 1), inv);
            var r = radius + slope * origin.Y;
            var a = ray.X * ray.X + ray.Z * ray.Z - MathF.Pow(slope * ray.Y, 2);
            var b = ray.X * origin.X + ray.Z * origin.Z - r * slope * ray.Y;
            var c = origin.X * origin.X + origin.Z * origin.Z - r * r;
            var discriminant = b * b - a * c;
            if (discriminant <= 0) continue;
            var z = (-b - MathF.Sqrt(discriminant)) / a;
            var hit = origin + z * ray;
            if (Math.Abs(hit.Y) > halfHeight) continue;
            var n = Vector3.Transform(Vector3.Normalize(new(hit.X, -slope * (radius + slope * hit.Y), hit.Z)), rotation);
            var i = y * w + x;
            depth[i] = z + .19f * (z - center.Z + radius);
            normals[3 * i] = n.X;
            normals[3 * i + 1] = n.Y;
            normals[3 * i + 2] = n.Z;
            for (var channel = 0; channel < 3; channel++) photo[8 + channel * w * h + i] = slope < 0 ? (byte)12 : (byte)180;
        }

        var map = new MoGeMap(w, h, focal * focalBias, depth, normals);
        var fit = new PhotoSurfaceProjection(map, SKMatrix.Identity, w, h);
        const float firstAngle = -.2f;
        var firstAnchor = Project(firstAngle, 0, 0, 0);
        var depthIndex = (int)firstAnchor.Pixel.Y * w + (int)firstAnchor.Pixel.X;
        var units = depth[depthIndex] / firstAnchor.Z / focalBias;
        var requested = new PhotoSurfaceMesh(firstAnchor.Pixel, width * units, height * units, 0, false, [], []);
        var front = fit.Fit(firstAnchor.Pixel, 100, width / height, requested, photo);
        Assert.NotNull(front);
        Assert.True(front.ReferenceDepthRatio > 0);
        Check(front, firstAngle, 0);

        const float sideAngle = .91f;
        var side = fit.Fit(Project(sideAngle, 0, 0, 0).Pixel, 100, width / height, front, photo);
        Assert.NotNull(side);
        Assert.Equal(front.ReferenceDepthRatio, side.ReferenceDepthRatio);
        Check(side, sideAngle, 0);

        // A label extending past the physical rim must be cut at the rim.
        const float nearRim = halfHeight - .13f;
        var rim = fit.Fit(Project(0, nearRim, 0, 0).Pixel, 100, width / height, front, photo);
        Assert.NotNull(rim?.Atlas);
        Assert.All(rim.Atlas.UV, uv =>
            Assert.True(nearRim + (uv.Y - .5f) * height / MathF.Sqrt(1 + slope * slope) <= halfHeight + .025f));

        void Check(PhotoSurfaceMesh mesh, float angle, float rise)
        {
            var errors = new List<float>();
            for (var i = 0; i < mesh.Points.Length; i++)
            {
                var truth = Project(angle, rise, (i % 17 / 16f - .5f) * width, (i / 17 / 16f - .5f) * height);
                if (truth.Visible) errors.Add(SKPoint.Distance(mesh.Points[i], truth.Pixel));
            }
            Assert.InRange(Math.Sqrt(errors.Average(e => e * e)), 0, .8);
            Assert.InRange(errors.Max(), 0, 1.6f);
        }

        (SKPoint Pixel, float Z, bool Visible) Project(float angle, float rise, float u, float v)
        {
            var theta = angle + u / (radius + slope * rise);
            var y = rise + v / MathF.Sqrt(1 + slope * slope);
            var radial = new Vector3(MathF.Sin(theta), 0, -MathF.Cos(theta));
            var n = Vector3.Transform(radial - slope * Vector3.UnitY, rotation);
            var p = center + Vector3.Transform(radial * (radius + slope * y) + Vector3.UnitY * y, rotation);
            return (new(w / 2f + focal * p.X / p.Z, h / 2f + focal * p.Y / p.Z), p.Z, Vector3.Dot(p, n) < 0);
        }
    }
}
