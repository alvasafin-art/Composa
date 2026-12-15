using System.Runtime.Intrinsics;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Filters;

public static partial class ImageFilters
{
    private readonly record struct ShearCell(int Row, float Split);

    // Long oblique blurs use a rolling integral along parallel rays on a quarter-pixel intercept grid.
    // The ray keeps the requested angle, and its perpendicular displacement is at most 1/8 pixel.
    // Integrating each intersected cell, including the two partial ends, avoids sparse trails.
    private static void MotionShear(SKBitmap source, SKBitmap result, int padX, int padY, int length, double dx, double dy, bool clamp)
    {
        const int phases = 4;
        var horizontal = Math.Abs(dx) >= Math.Abs(dy);
        var slope = horizontal ? dy / dx : dx / dy;
        var rowStep = Math.Sign(slope);
        var half = length * Math.Max(Math.Abs(dx), Math.Abs(dy)) / 2;
        var radius = (int)Math.Floor(half - .5);
        var edge = (float)(half - radius - .5);
        var divisor = 1 / (2 * half);
        var majorPad = horizontal ? padX : padY;
        var minorPad = horizontal ? padY : padX;
        var major = horizontal ? source.Width : source.Height;
        var minor = horizontal ? source.Height : source.Width;
        var lengthOut = major + 2 * majorPad;
        var margin = majorPad + radius + 1;
        var offsets = new int[lengthOut];
        for (var i = 0; i < lengthOut; i++) offsets[i] = (int)Math.Round(-slope * (i - majorPad) * phases);
        var minIntercept = -minorPad + (Math.Min(offsets[0], offsets[^1]) >> 2);
        var maxIntercept = minor + minorPad - 1 + (Math.Max(offsets[0], offsets[^1]) >> 2);
        var grid = new ShearCell[phases][];
        for (var phase = 0; phase < phases; phase++)
        {
            var cells = grid[phase] = new ShearCell[major + 2 * margin];
            for (var i = 0; i < cells.Length; i++)
            {
                var top = (i - margin - .5) * slope + phase / (double)phases;
                var row = (int)Math.Floor(top + .5);
                var split = (row + .5 * rowStep - top) / slope;
                cells[i] = new(row, (float)Math.Clamp(split, 0, 1));
            }
        }
        var input = new PixelBuffer(source);
        var output = new PixelBuffer(result);
        FilterExecution.For(0, (maxIntercept - minIntercept + 1) * phases, index =>
        {
            var phase = index & 3;
            var intercept = minIntercept + (index >> 2);
            var a = (-minorPad - 1 - intercept) / slope;
            var b = (minor + minorPad - intercept) / slope;
            var start = (int)Math.Max(-majorPad, Math.Floor(Math.Min(a, b)));
            var end = (int)Math.Min(major + majorPad, Math.Ceiling(Math.Max(a, b)));
            if (start >= end) return;
            var cells = grid[phase];
            var sum = Vector256<double>.Zero;
            for (var x = start - radius; x <= start + radius; x++) sum += Integrate(x, 0, 1);
            for (var x = start; x < end; x++)
            {
                var offset = offsets[x + majorPad];
                var y = intercept - (offset >> 2);
                if ((offset & 3) == phase && y >= -minorPad && y < minor + minorPad)
                {
                    var ends = edge > 0 ? Integrate(x - radius - 1, 1 - edge, 1) + Integrate(x + radius + 1, 0, edge) : Vector256<double>.Zero;
                    var value = (sum + ends) * divisor;
                    var pixel = new PixelValue((float)value.GetElement(0), (float)value.GetElement(1), (float)value.GetElement(2), (float)value.GetElement(3));
                    if (horizontal) output.Write(x + majorPad, y + minorPad, pixel);
                    else output.Write(y + minorPad, x + majorPad, pixel);
                }
                if (x + 1 < end) sum += Integrate(x + radius + 1, 0, 1) - Integrate(x - radius, 0, 1);
            }

            Vector256<double> Integrate(int x, float from, float to)
            {
                var cell = cells[x + margin];
                var row = intercept + cell.Row;
                if (clamp) x = Math.Clamp(x, 0, major - 1);
                else if ((uint)x >= (uint)major) return Vector256<double>.Zero;
                var first = Math.Clamp(cell.Split - from, 0, to - from);
                var second = to - from - first;
                var value = first > 0 ? Read(x, row) * first : Vector256<double>.Zero;
                return second > 0 ? value + Read(x, row + rowStep) * second : value;
            }

            Vector256<double> Read(int x, int y)
            {
                if (clamp) y = Math.Clamp(y, 0, minor - 1);
                else if ((uint)y >= (uint)minor) return Vector256<double>.Zero;
                var pixel = horizontal ? input.Read(x, y) : input.Read(y, x);
                return Vector256.Create((double)pixel.R, pixel.G, pixel.B, pixel.A);
            }
        });
    }
}
