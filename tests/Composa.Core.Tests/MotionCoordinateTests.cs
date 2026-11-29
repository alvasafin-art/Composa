using Composa.ColorManagement;
using Composa.Filters;
using Composa.Model;
using Composa.Rendering;

namespace Composa.Core.Tests;

public class MotionCoordinateTests
{
    [Theory]
    [InlineData(ColorDepth.Eight, 0, 9, true)]
    [InlineData(ColorDepth.Eight, 127, 101, false)]
    [InlineData(ColorDepth.Sixteen, 90, 12, true)]
    [InlineData(ColorDepth.Sixteen, -33.5, 29, false)]
    public void Reused_coordinates_keep_the_original_rounding_padding_and_sample_order(ColorDepth depth, double angle, int length, bool clamp)
    {
        using var source = Pixels.NewWorkingColor(39, 27, depth, RgbProfile.DisplayP3);
        var input = new PixelBuffer(source);
        for (var y = 0; y < source.Height; y++) for (var x = 0; x < source.Width; x++)
            input.Write(x, y, new((x % 9) / 9f, (y % 8) / 8f, ((x + y) % 13) / 13f, 1));
        var (actual, padX, padY) = ImageFilters.Run(source, new() { Kind = FilterKind.MotionBlur, Radius = length, Angle = angle, ClampEdges = clamp });
        using var owned = actual;
        using var expected = Pixels.NewLike(actual);
        var output = new PixelBuffer(expected);
        var radians = angle * Math.PI / 180;
        var dx = Math.Cos(radians); var dy = -Math.Sin(radians);
        Assert.Equal(clamp ? 0 : (int)Math.Ceiling(Math.Abs(dx) * length / 2) + 1, padX);
        Assert.Equal(clamp ? 0 : (int)Math.Ceiling(Math.Abs(dy) * length / 2) + 1, padY);
        var count = Math.Min(length, 96);
        for (var y = 0; y < actual.Height; y++) for (var x = 0; x < actual.Width; x++)
        {
            double r = 0, g = 0, b = 0, a = 0;
            for (var i = 0; i < count; i++)
            {
                var t = (i / (double)(count - 1) - .5) * length;
                var sx = (int)Math.Round(x - padX + dx * t);
                var sy = (int)Math.Round(y - padY + dy * t);
                if (clamp) { sx = Math.Clamp(sx, 0, source.Width - 1); sy = Math.Clamp(sy, 0, source.Height - 1); }
                else if (sx < 0 || sy < 0 || sx >= source.Width || sy >= source.Height) continue;
                if (depth == ColorDepth.Eight)
                {
                    var color = source.GetPixel(sx, sy);
                    r += color.Red; g += color.Green; b += color.Blue; a += color.Alpha;
                }
                else { var color = input.Read(sx, sy); r += color.R; g += color.G; b += color.B; a += color.A; }
            }
            if (depth == ColorDepth.Eight)
            {
                // PixelBuffer expects normalized premultiplied channels. Compute the exact byte rounding first.
                output.Write(x, y, new((byte)((float)r / count + .5f) / 255f, (byte)((float)g / count + .5f) / 255f,
                    (byte)((float)b / count + .5f) / 255f, (byte)((float)a / count + .5f) / 255f));
            }
            else output.Write(x, y, new((float)(r / count), (float)(g / count), (float)(b / count), (float)(a / count)));
        }
        Assert.Equal(expected.Bytes, actual.Bytes);
        Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(actual));
    }
}
