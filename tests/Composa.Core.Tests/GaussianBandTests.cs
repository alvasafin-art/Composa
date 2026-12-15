using Composa.Filters;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public class GaussianBandTests
{
    [Theory]
    [InlineData(.6, false)]
    [InlineData(1.875, true)]
    [InlineData(4.3, false)]
    [InlineData(11, true)]
    [InlineData(16.2, false)]
    [InlineData(23, false)]
    [InlineData(32, true)]
    public void Gaussian_matches_single_surface_at_every_pixel(double radius, bool clamp)
    {
        using var input = Pixels.NewColor(1103, 977);
        var bytes = input.GetPixelSpan();
        new Random(739).NextBytes(bytes);
        for (int i = 0; i < bytes.Length; i += 4)
        {
            if (clamp) bytes[i + 3] = 255;
            else for (int j = 0; j < 3; j++) bytes[i + j] = (byte)(bytes[i + j] * bytes[i + 3] / 255);
        }
        Pixels.Invalidate(input);
        var sigma = (float)radius;
        var pad = clamp ? 0 : (int)Math.Ceiling(sigma * 3);
        using var expected = Pixels.NewLike(input, input.Width + 2 * pad, input.Height + 2 * pad);
        using var filter = clamp ? SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp)
            : SKImageFilter.CreateBlur(sigma, sigma);
        using (var canvas = new SKCanvas(expected))
        using (var paint = new SKPaint { ImageFilter = filter, BlendMode = clamp ? SKBlendMode.Src : SKBlendMode.SrcOver })
            canvas.DrawBitmap(input, pad, pad, paint);
        var output = ImageFilters.Run(input, new() { Kind = FilterKind.GaussianBlur, Radius = radius, ClampEdges = clamp });
        using var actual = output.Result;
        Assert.Equal((pad, pad), (output.GrowX, output.GrowY));
        Assert.True(expected.GetPixelSpan().SequenceEqual(actual.GetPixelSpan()));
    }
}
