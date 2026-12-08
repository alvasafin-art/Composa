using Composa.Vision;
using Composa.Rendering;
using SkiaSharp;
using Xunit;

namespace Composa.Core.Tests;

public sealed class RgbGuidedDepthTests
{
    [Fact]
    public void A_background_colored_opening_smaller_than_an_analysis_cell_uses_background_depth()
    {
        const int side = 12, scale = 5, width = side * scale;
        var depth = Enumerable.Range(0, side * side).Select(i => i % side < 6 ? 2f : 10f).ToArray();
        var map = new MoGeMap(side, side, side, depth, new float[depth.Length * 3]);
        using var photo = Pixels.NewColor(width, width);
        using (var canvas = new SKCanvas(photo))
        using (var paint = new SKPaint { Color = SKColors.White })
        {
            canvas.Clear(SKColors.SteelBlue);
            canvas.DrawRect(0, 0, width / 2f, width, paint);
            paint.Color = SKColors.SteelBlue;
            canvas.DrawRect(22, 25, 2, 5, paint);
        }
        var guide = new RgbGuidedDepth(photo, map, CancellationToken.None);
        Assert.Equal(2, guide.At(map, 21.5f / width, 27.5f / width));
        Assert.Equal(10, guide.At(map, 22.5f / width, 27.5f / width));
        Assert.Equal(10, guide.At(map, 36.5f / width, 27.5f / width));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(float.PositiveInfinity)]
    public void Sky_and_foreground_can_each_be_selected_across_the_coarse_silhouette(float skyDepth)
    {
        const int side = 12, size = 60;
        var depth = Enumerable.Range(0, side * side).Select(i => i % side < 6 ? 2f : skyDepth).ToArray();
        var map = new MoGeMap(side, side, side, depth, new float[depth.Length * 3]);
        using var photo = Pixels.NewColor(size, size);
        using (var canvas = new SKCanvas(photo))
        using (var paint = new SKPaint { Color = SKColors.White })
        {
            canvas.Clear(SKColors.SteelBlue);
            canvas.DrawRect(0, 0, size / 2f, size, paint);
            canvas.DrawRect(32, 25, 2, 5, paint);
            paint.Color = SKColors.SteelBlue;
            canvas.DrawRect(22, 25, 2, 5, paint);
        }
        var guide = new RgbGuidedDepth(photo, map, CancellationToken.None);
        Assert.Equal(2, guide.At(map, 21.5f / size, 27.5f / size));
        Assert.Equal(0, guide.At(map, 22.5f / size, 27.5f / size));
        Assert.Equal(0, guide.At(map, 31.5f / size, 27.5f / size));
        Assert.Equal(2, guide.At(map, 32.5f / size, 27.5f / size));
    }
}
