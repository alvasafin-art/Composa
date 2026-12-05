using System.Numerics;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public class PhotoSurfaceRoundTests
{
    [Theory]
    [InlineData(18, 40, null, false, 0)]
    [InlineData(-18, -40, null, false, 180)]
    [InlineData(40, -18, null, true, 90)]
    [InlineData(-40, 18, null, true, -90)]
    [InlineData(45, 46, true, true, 90)]
    [InlineData(46, 45, false, false, 0)]
    [InlineData(-46, -45, false, false, 180)]
    public void Cylinder_keeps_the_artwork_facing_right_and_down_across_fit_updates(int x, int y,
        bool? previousAlongWidth, bool alongWidth, int degrees)
    {
        var frame = PhotoSurfaceProjection.CylinderArtworkFrame(new(x, y), previousAlongWidth);
        Assert.Equal(alongWidth, frame.AlongWidth);
        Assert.Equal(degrees, frame.BaseAngle * 180 / MathF.PI, 4);
    }

    [Fact]
    public void Tilted_sideways_cylinder_places_artwork_along_the_axis_with_vertical_curvature()
    {
        const int w = 480, h = 640;
        const float focal = 420, radius = .46f;
        var axis = Vector3.Normalize(new(1, -.29f, .32f));
        var center = new Vector3(-.65f, .9f, 4);
        var depth = new float[w * h];
        var normals = new float[depth.Length * 3];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var ray = new Vector3((x + .5f - w * .5f) / focal, (y + .5f - h * .5f) / focal, 1);
            var d = ray - axis * Vector3.Dot(ray, axis);
            var c = center - axis * Vector3.Dot(center, axis);
            var da = d.LengthSquared();
            var db = Vector3.Dot(d, c);
            var discriminant = db * db - da * (c.LengthSquared() - radius * radius);
            if (discriminant <= 0) continue;
            var z = (db - MathF.Sqrt(discriminant)) / da;
            var delta = ray * z - center;
            var rise = Vector3.Dot(delta, axis);
            if (Math.Abs(rise) > 1.18f) continue;
            var n = Vector3.Normalize(delta - axis * rise);
            var i = y * w + x;
            depth[i] = z;
            normals[3 * i] = n.X;
            normals[3 * i + 1] = n.Y;
            normals[3 * i + 2] = n.Z;
        }

        var radial = Vector3.Normalize(-Vector3.UnitZ + axis * axis.Z);
        var point = center + radius * radial;
        SKPoint Project(Vector3 p) => new(w * .5f + focal * p.X / p.Z, h * .5f + focal * p.Y / p.Z);
        var anchor = Project(point);
        var projection = new PhotoSurfaceProjection(new(w, h, focal, depth, normals), SKMatrix.Identity, w, h);
        var dimensions = new PhotoSurfaceMesh(anchor, .84f, .46f, 0, false, [], []);
        var fit = projection.Fit(anchor, 93, .84f / .46f, dimensions);
        Assert.NotNull(fit);
        Assert.False(fit.Planar);
        Assert.True(fit.CylinderAlongArtworkWidth == true);
        Assert.InRange((fit.At(1, .5f).Point - Project(point + axis * .42f)).Length, 0, 2);
        var east = Vector3.Cross(radial, axis);
        var theta = -.23f / radius;
        var edge = center + radius * (radial * MathF.Cos(theta) + east * MathF.Sin(theta));
        Assert.InRange((fit.At(.5f, 1).Point - Project(edge)).Length, 0, 2);

        foreach (var turn in new[] { -.25f, .17f, .30f })
        {
            var movedPoint = center + axis * .10f + radius * (radial * MathF.Cos(turn) + east * MathF.Sin(turn));
            var moved = projection.Fit(Project(movedPoint), 93, .84f / .46f, fit, orientFromPhoto: false);
            Assert.NotNull(moved);
            Assert.Same(fit.Cylinder, moved.Cylinder);
            Assert.InRange((moved.At(1, .5f).Point - Project(movedPoint + axis * .42f)).Length, 0, 2);
            Assert.Equal(0, moved.ManualAngle);
        }
    }

    [Theory]
    [InlineData(true, 0, 0, true)]
    [InlineData(true, 0, 0, false)]
    [InlineData(true, 50, 0, true)]
    [InlineData(true, 50, 0, false)]
    [InlineData(false, 0, 14, false)]
    [InlineData(false, 50, 14, false)]
    public void Photo_fit_projects_a_metric_grid_and_clips_the_far_side(bool sphere, int azimuth, int cameraRoll, bool noisyDepth)
    {
        const int w = 400, h = 320;
        const float focal = 350, radius = 1, distance = 4, width = 1.2f, height = .7f;
        var slope = sphere ? 0 : .24f;
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, cameraRoll * MathF.PI / 180);
        var depth = new float[w*h];
        var normals = new float[3*w*h];
        var photo = new byte[8 + 3*w*h];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            var ray = Vector3.Transform(new Vector3((x + .5f - w/2)/focal, (y + .5f - h/2)/focal, 1),
                Quaternion.Conjugate(rotation));
            var a = sphere ? ray.LengthSquared() : 1 + ray.X*ray.X - slope*slope*ray.Y*ray.Y;
            var b = -2*(distance + radius*slope*ray.Y);
            var discriminant = b*b - 4*a*(distance*distance - radius*radius);
            if (discriminant <= 0) continue;
            var z = (-b - MathF.Sqrt(discriminant))/(2*a);
            var local = ray*z - new Vector3(0, 0, distance);
            var n = sphere ? local : new Vector3(local.X, -slope*(radius + slope*local.Y), local.Z);
            n = Vector3.Transform(Vector3.Normalize(n), rotation);
            var i = y*w + x;
            depth[i] = noisyDepth ? z + .28f*(z - (distance-radius)) : z;
            for (var channel = 0; channel < 3; channel++) photo[8+channel*w*h+i]=180;
            if (noisyDepth) n = Vector3.Normalize(new(n.X*1.25f, n.Y*.85f, n.Z));
            normals[i*3] = n.X; normals[i*3+1] = n.Y; normals[i*3+2] = n.Z;
        }

        var anchor = Project(.5f, .5f).Pixel;
        var projection = new PhotoSurfaceProjection(new(w, h, focal, depth, normals), SKMatrix.Identity, w, h);
        var size = new PhotoSurfaceMesh(anchor, width, height, 0, false, [], []);
        var fit = projection.Fit(anchor, 105, width/height, size, photo);
        Assert.NotNull(fit);
        var mapping = new MockupSurfaceDetails(MockupSurfaceKind.PhotoSurface, default, default, Photo: fit);
        Assert.True(MockupSurfaceMapping.Accepts(fit.Corners, mapping));
        for (var i = 0; i < fit.Points.Length; i++)
        {
            var truth = Project(i%17 / 16f, i/17 / 16f);
            if (truth.Facing < -.03f) Assert.Equal(0, fit.Coverage[i]);
            if (truth.Facing > .02f) Assert.InRange(SKPoint.Distance(truth.Pixel, fit.Points[i]), 0, noisyDepth ? 2.5f : .55f);
        }
        if (azimuth > 0)
        {
            Assert.NotNull(fit.Atlas);
            Assert.All(fit.Atlas.UV, uv => Assert.True(Project(uv.X, uv.Y).Facing >= (noisyDepth ? -.08f : -.018f)));
        }

        (SKPoint Pixel, float Facing) Project(float u, float v)
        {
            var theta = azimuth*MathF.PI/180 + (u-.5f)*width/radius;
            var radial = new Vector3(MathF.Sin(theta), 0, -MathF.Cos(theta));
            var meridian = (v-.5f)*height;
            var y = sphere ? radius*MathF.Sin(meridian/radius) : meridian/MathF.Sqrt(1+slope*slope);
            var r = sphere ? radius*MathF.Cos(meridian/radius) : radius + slope*y;
            var displacement = radial*r + Vector3.UnitY*y;
            var n = Vector3.Transform(Vector3.Normalize(sphere ? displacement : radial - Vector3.UnitY*slope), rotation);
            var p = Vector3.Transform(displacement, rotation) + new Vector3(0, 0, distance);
            return (new(w*.5f + focal*p.X/p.Z, h*.5f + focal*p.Y/p.Z), -Vector3.Dot(n,p));
        }
    }
}
