using Composa.ColorManagement;
using Composa.Filters;
using Composa.Model;
using Composa.Rendering;

namespace Composa.Core.Tests;

public class MotionCoordinateTests
{
    [Theory]
    [InlineData(ColorDepth.Eight, 0, 9, true)]
    [InlineData(ColorDepth.Eight, 90, 20, false)]
    [InlineData(ColorDepth.Eight, 37, 1, true)]
    [InlineData(ColorDepth.Eight, 127, 101, false)]
    [InlineData(ColorDepth.Sixteen, 0, 61, false)]
    [InlineData(ColorDepth.Sixteen, 90, 12, true)]
    [InlineData(ColorDepth.Sixteen, 37, 61, true)]
    [InlineData(ColorDepth.Sixteen, -33.5, 29, false)]
    public void Continuous_line_blur_matches_cell_intersections_in_both_working_depths(ColorDepth depth, double angle, int length, bool clamp)
    {
        using var source = Pixels.NewWorkingColor(39, 27, depth, RgbProfile.DisplayP3);
        var input = new PixelBuffer(source);
        for (var y = 0; y < source.Height; y++) for (var x = 0; x < source.Width; x++)
        {
            var alpha = clamp ? 1f : ((x * 3 + y) % 13) / 12f;
            input.Write(x, y, new(alpha * (x % 9) / 9f, alpha * (y % 8) / 8f, alpha * ((x + y) % 13) / 13f, alpha));
        }
        var (actual, padX, padY) = ImageFilters.Run(source, new() { Kind = FilterKind.MotionBlur, Radius = length, Angle = angle, ClampEdges = clamp });
        using var owned = actual;
        using var expected = Pixels.NewLike(actual);
        var output = new PixelBuffer(expected);
        var radians = angle * Math.PI / 180;
        var dx = Math.Cos(radians); var dy = -Math.Sin(radians);
        Assert.Equal(clamp ? 0 : (int)Math.Ceiling(Math.Abs(dx) * length / 2) + 1, padX);
        Assert.Equal(clamp ? 0 : (int)Math.Ceiling(Math.Abs(dy) * length / 2) + 1, padY);
        var taps = CellIntersections(dx, dy, length).ToArray();
        for (var y = 0; y < actual.Height; y++) for (var x = 0; x < actual.Width; x++)
        {
            double r = 0, g = 0, b = 0, a = 0;
            foreach (var (ox, oy, weight) in taps)
            {
                var sx = x - padX + ox;
                var sy = y - padY + oy;
                if (clamp) { sx = Math.Clamp(sx, 0, source.Width - 1); sy = Math.Clamp(sy, 0, source.Height - 1); }
                else if (sx < 0 || sy < 0 || sx >= source.Width || sy >= source.Height) continue;
                var color = input.Read(sx, sy);
                r += color.R * weight; g += color.G * weight; b += color.B * weight; a += color.A * weight;
            }
            output.Write(x, y, new((float)r, (float)g, (float)b, (float)a));
        }
        var rendered = new PixelBuffer(actual);
        var tolerance = depth == ColorDepth.Eight ? 1.001 / 255 : .000002;
        double maxDifference = 0;
        for (var y = 0; y < actual.Height; y++) for (var x = 0; x < actual.Width; x++)
        for (var channel = 0; channel < 4; channel++)
            maxDifference = Math.Max(maxDifference, Math.Abs(rendered.Read(x, y)[channel] - output.Read(x, y)[channel]));
        Assert.InRange(maxDifference, 0, tolerance);
        Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(actual));
    }

    private static IEnumerable<(int X, int Y, double Weight)> CellIntersections(double dx, double dy, int length)
    {
        var half = length / 2d;
        for (int y = -(int)Math.Ceiling(half * Math.Abs(dy)); y <= Math.Ceiling(half * Math.Abs(dy)); y++)
        for (int x = -(int)Math.Ceiling(half * Math.Abs(dx)); x <= Math.Ceiling(half * Math.Abs(dx)); x++)
        {
            var (left, right) = Interval(x, dx);
            var (top, bottom) = Interval(y, dy);
            var duration = Math.Min(half, Math.Min(right, bottom)) - Math.Max(-half, Math.Max(left, top));
            if (duration > 1e-10) yield return (x, y, duration / length);
        }

        static (double, double) Interval(int cell, double direction)
        {
            if (Math.Abs(direction) < 1e-12) return cell == 0 ? (double.NegativeInfinity, double.PositiveInfinity) : (1, -1);
            var start = (cell - .5) / direction;
            var end = (cell + .5) / direction;
            return (Math.Min(start, end), Math.Max(start, end));
        }
    }

    [Theory]
    [InlineData(ColorDepth.Eight, 2)]
    [InlineData(ColorDepth.Sixteen, 2)]
    [InlineData(ColorDepth.Eight, 500)]
    [InlineData(ColorDepth.Sixteen, 500)]
    public void A_point_leaves_a_continuous_centered_trail(ColorDepth depth, int distance)
    {
        using var source = Pixels.NewWorkingColor(13, 9, depth, RgbProfile.DisplayP3);
        var input = new PixelBuffer(source);
        input.Write(6, 4, new(1, 1, 1, 1));
        var (actual, padX, padY) = ImageFilters.Run(source, new() { Kind = FilterKind.MotionBlur, Radius = distance });
        using var owned = actual;
        var result = new PixelBuffer(actual);
        for (var offset = 1 - distance / 2; offset < distance / 2; ++offset)
            Assert.True(result.Read(6 + padX + offset, 4 + padY).A > 0);
        Assert.InRange(result.Read(6 + padX, 4 + padY).A, .0019f, .51f);
        for (var offset = 0; offset <= distance / 2; ++offset)
            Assert.Equal(result.Read(6 + padX + offset, 4 + padY).A, result.Read(6 + padX - offset, 4 + padY).A);
    }

    [Theory]
    [InlineData(37)]
    [InlineData(119)]
    public void Long_oblique_render_preserves_a_continuous_trail_and_the_source_angle(double angle)
    {
        const int width = 568, height = 444, distance = 427;
        using var source = Pixels.NewWorkingColor(width, height, ColorDepth.Sixteen, RgbProfile.DisplayP3);
        var input = new PixelBuffer(source);
        input.Write(width / 2, height / 2, new(1, 1, 1, 1));
        var (actual, padX, padY) = ImageFilters.Run(source, new() { Kind = FilterKind.MotionBlur, Angle = angle, Radius = distance });
        using var owned = actual;
        var result = new PixelBuffer(actual);
        var dx = Math.Cos(angle * Math.PI / 180);
        var dy = -Math.Sin(angle * Math.PI / 180);
        var horizontal = Math.Abs(dx) >= Math.Abs(dy);
        var slope = horizontal ? dy / dx : dx / dy;
        var majorRadius = (int)(distance * Math.Max(Math.Abs(dx), Math.Abs(dy)) / 2) - 2;
        var centerX = width / 2 + padX;
        var centerY = height / 2 + padY;
        for (var along = -majorRadius; along <= majorRadius; along++)
        {
            var cross = (int)Math.Round(along * slope);
            var total = 0f;
            for (var neighbor = -1; neighbor <= 1; neighbor++)
                total += horizontal ? result.Read(centerX + along, centerY + cross + neighbor).A : result.Read(centerX + cross + neighbor, centerY + along).A;
            Assert.InRange(total, .001f, .004f);
        }
    }
}
