using System.Numerics;
using Composa.Model;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public class PhotoSurfaceCylinderWallTests
{
    [Theory]
    [InlineData(12, .22f, 860)]
    [InlineData(-19, .27f, 1030)]
    public void Printed_wall_and_smaller_lid_define_one_camera_across_placement_sizes(int roll, float pitch, float focal)
    {
        const int w = 400, h = 480;
        const float radius = .9f, width = 1.85f, height = .94f;
        var rotation = Quaternion.CreateFromYawPitchRoll(0, pitch, roll * MathF.PI / 180);
        var inverse = Quaternion.Conjugate(rotation);
        var center = new Vector3(.10f, -.04f, 8.2f);
        var start = Vector3.Transform(-center, inverse);
        var depth = new float[w * h];
        var normals = new float[w * h * 3];
        var rgb = new byte[8 + w * h * 3];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var ray = Vector3.Transform(new Vector3((x + .5f - w / 2f) / focal, (y + .5f - h / 2f) / focal, 1), inverse);
            var z = 24f;
            var n = -Vector3.UnitZ;
            byte color = 226;
            Side(-1.22f, 1.22f, radius, radius, 155);
            Side(-1.48f, -1.22f, .69f, radius, 140);
            Side(-1.55f, -1.48f, .69f, .69f, 48);
            Side(1.22f, 1.35f, radius, .78f, 95);
            var capZ = (-1.55f - start.Y) / ray.Y;
            var cap = start + capZ * ray;
            if (capZ > 0 && capZ < z && cap.X * cap.X + cap.Z * cap.Z < .69f * .69f)
            {
                z = capZ;
                n = Vector3.Transform(-Vector3.UnitY, rotation);
                color = 180;
            }
            var i = y * w + x;
            depth[i] = z;
            normals[3 * i] = n.X;
            normals[3 * i + 1] = n.Y;
            normals[3 * i + 2] = n.Z;
            for (var c = 0; c < 3; c++) rgb[8 + c * w * h + i] = color;

            void Side(float low, float high, float lowRadius, float highRadius, byte shade)
            {
                var slope = (highRadius - lowRadius) / (high - low);
                var r = lowRadius + (start.Y - low) * slope;
                var a = ray.X * ray.X + ray.Z * ray.Z - MathF.Pow(ray.Y * slope, 2);
                var b = start.X * ray.X + start.Z * ray.Z - r * slope * ray.Y;
                var c = start.X * start.X + start.Z * start.Z - r * r;
                var discriminant = b * b - a * c;
                if (discriminant <= 0) return;
                var t = (-b - MathF.Sqrt(discriminant)) / a;
                var hit = start + t * ray;
                if (t <= 0 || t >= z || hit.Y < low || hit.Y > high) return;
                z = t;
                n = Vector3.Transform(Vector3.Normalize(new(hit.X, -slope * (lowRadius + (hit.Y - low) * slope), hit.Z)), rotation);
                color = shade == 155 && (x / 18 + y / 31) % 3 == 0 ? (byte)55 : shade;
            }
        }

        var map = new MoGeMap(w, h, focal * .60f, depth, normals);
        var projection = new PhotoSurfaceProjection(map, SKMatrix.Identity, w, h);
        var anchor = Project(0, 0);
        var dimensions = new PhotoSurfaceMesh(anchor, width / .60f, height / .60f, 0, false, [], []);
        var mesh = projection.Fit(anchor, 90, width / height, dimensions, rgb);
        Assert.NotNull(mesh);
        Assert.True(mesh.ReferenceDepthRatio > 0);
        Check(mesh, 0);
        var moved = projection.Fit(Project(.55f, 0), 90, width / height, mesh, rgb);
        Assert.NotNull(moved);
        Assert.Equal(mesh.ReferenceDepthRatio, moved.ReferenceDepthRatio);
        Check(moved, .55f);

        // Preserve the local fit if this camera has no photometric rim evidence.
        // The silhouette still has shoulders, so a complete cylinder is also invalid.
        var blank = new byte[rgb.Length];
        Array.Fill(blank, (byte)155, 8, blank.Length - 8);
        var ambiguous = projection.Fit(anchor, 90, width / height, dimensions, blank);
        Assert.NotNull(ambiguous);
        Assert.Equal(0, ambiguous.ReferenceDepthRatio);

        SKPoint Project(float angle, float rise)
        {
            var p = Vector3.Transform(new Vector3(radius * MathF.Sin(angle), rise, -radius * MathF.Cos(angle)), rotation) + center;
            return new(w / 2f + focal * p.X / p.Z, h / 2f + focal * p.Y / p.Z);
        }

        void Check(PhotoSurfaceMesh grid, float initialAngle)
        {
            var residuals = grid.Points.Select((p, i) => SKPoint.Distance(p,
                Project(initialAngle + (i % 17 / 16f - .5f) * width / radius, (i / 17 / 16f - .5f) * height)));
            Assert.InRange(Math.Sqrt(residuals.Average(e => e * e)), 0, 2);
        }
    }
}
