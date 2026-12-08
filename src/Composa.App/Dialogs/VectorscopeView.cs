using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Composa.Filters;
using SkiaSharp;

namespace Composa.App.Dialogs;

internal sealed class VectorscopeView : Control
{
    private const int Side = 80;
    private int[] bins = new int[Side * Side];

    public void SetBins(int[] value)
    {
        bins = value;
        InvalidateVisual();
    }

    private static (double X, double Y) Chroma(double r, double g, double b)
    {
        var luma = .2126 * r + .7152 * g + .0722 * b;
        return ((b - luma) / 1.8556, (r - luma) / 1.5748);
    }

    internal static int[] Measure(SKBitmap pixels)
    {
        var bins = new int[Side * Side];
        int stride = Math.Max(1, Math.Max(pixels.Width, pixels.Height) / 150);
        for (var y = 0; y < pixels.Height; y += stride)
        for (var x = 0; x < pixels.Width; x += stride)
        {
            if (CameraRawPixels.StraightColor(pixels, x, y) is not { } color) continue;
            var (cb, cr) = Chroma(color.Red, color.Green, color.Blue);
            int column = Math.Clamp((int)((cb + .5) * Side), 0, Side - 1);
            int row = Math.Clamp((int)((.5 - cr) * Side), 0, Side - 1);
            bins[row * Side + column]++;
        }
        return bins;
    }

    public override void Render(DrawingContext context)
    {
        double side = Math.Max(0, Math.Min(Bounds.Width, Bounds.Height) - 12);
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var grid = new Pen(Palette.Divider);
        context.DrawEllipse(Palette.Field, grid, center, side / 2, side / 2);
        context.DrawEllipse(null, grid, center, side / 4, side / 4);
        var cell = side / Side;
        var maximum = Math.Log(1 + bins.Max());
        if (maximum > 0)
        {
            IBrush[] levels = Enumerable.Range(0, 9).Select(i =>
                (IBrush)new SolidColorBrush(Color.FromArgb((byte)(30 + i * 25), 201, 226, 213))).ToArray();
            for (int y = 0; y < Side; y++)
            for (int x = 0; x < Side; x++)
            {
                int count = bins[y * Side + x];
                if (count == 0) continue;
                var intensity = (int)(8 * Math.Log(1 + count) / maximum);
                context.DrawRectangle(levels[intensity], null, new Rect(center.X - side / 2 + x * cell,
                    center.Y - side / 2 + y * cell, cell, cell));
            }
        }
        foreach (var color in new[] { Colors.Red, Colors.Yellow, Colors.Lime, Colors.Cyan, Colors.Blue, Colors.Magenta })
        {
            var (cb, cr) = Chroma(color.R / 255d, color.G / 255d, color.B / 255d);
            context.DrawEllipse(new SolidColorBrush(color), null, center + new Vector(cb * side * .8, -cr * side * .8), 2, 2);
        }
    }
}
