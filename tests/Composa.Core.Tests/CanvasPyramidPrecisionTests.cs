using System.Runtime.InteropServices;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public class CanvasPyramidPrecisionTests
{
    [Theory]
    [InlineData(1, 9)]
    [InlineData(9, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 7)]
    [InlineData(381, 237)]
    [InlineData(1025, 513)]
    public void Float_reduction_matches_original_scalar_order_and_clamp_byte_for_byte(int width, int height)
    {
        var info = Pixels.ColorInfo(width, height, ColorDepth.Sixteen, Composa.ColorManagement.RgbProfile.DisplayP3.Space);
        using var source = new SKBitmap(info, info.RowBytes + 64);
        var random = new Random(177);
        var values = MemoryMarshal.Cast<byte, float>(source.GetPixelSpan());
        for (var i = 0; i < values.Length; i++) values[i] = (float)(random.NextDouble() * 4 - 1);
        var special = new[] { 0f, -0f, float.PositiveInfinity, float.NegativeInfinity, float.NaN,
            BitConverter.Int32BitsToSingle(unchecked((int)0x7fc01234)), float.Epsilon, 1f, .5f, -1f };
        for (var i = 0; i < values.Length; i += 31) values[i] = special[i % special.Length];
        using var actual = Pixels.Halve(source);
        using var expected = Pixels.NewLike(source, Math.Max(1, width / 2), Math.Max(1, height / 2));
        var input = new PixelBuffer(source); var output = new PixelBuffer(expected);
        for (var y = 0; y < expected.Height; y++)
        for (var x = 0; x < expected.Width; x++)
        {
            int x0 = Math.Min(x * 2, width - 1), x1 = Math.Min(x * 2 + 1, width - 1);
            int y0 = Math.Min(y * 2, height - 1), y1 = Math.Min(y * 2 + 1, height - 1);
            output.Write(x, y, (input.Read(x0, y0) + input.Read(x1, y0) + input.Read(x0, y1) + input.Read(x1, y1)) * .25f);
        }
        Assert.Equal(expected.Bytes, actual.Bytes);
    }
}
