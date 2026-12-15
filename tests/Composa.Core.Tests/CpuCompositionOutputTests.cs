using System.Runtime.InteropServices;
using Composa.ColorManagement;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class CpuCompositionOutputTests
{
    [Fact]
    public void Uniform_group_mix_matches_the_three_Skia_operations_for_every_byte_weight()
    {
        using var before = Pixels.NewColor(257, 16);
        using var after = Pixels.NewLike(before);
        using var expected = Pixels.NewLike(before);
        using var actual = Pixels.NewLike(before);
        using var replacement = Pixels.NewLike(before);
        using var coverage = Pixels.NewMask(before.Width, before.Height);
        Fill(before, 13);
        Fill(after, 7);
        var full = before.Info.Rect;
        var clip = new SKRectI(1, 2, 254, 15);
        using var keep = new SKPaint { BlendMode = SKBlendMode.DstIn };
        using var remove = new SKPaint { BlendMode = SKBlendMode.DstOut };
        using var plus = new SKPaint { BlendMode = SKBlendMode.Plus };
        for (var weight = 0; weight <= 255; weight++)
        {
            before.GetPixelSpan().CopyTo(expected.GetPixelSpan());
            before.GetPixelSpan().CopyTo(actual.GetPixelSpan());
            after.GetPixelSpan().CopyTo(replacement.GetPixelSpan());
            coverage.Erase(SKColors.Black.WithAlpha((byte)weight));
            using (var canvas = new SKCanvas(replacement)) canvas.DrawBitmap(coverage, 0, 0, keep);
            using (var canvas = new SKCanvas(expected))
            {
                canvas.ClipRect(clip);
                canvas.DrawBitmap(coverage, 0, 0, remove);
                canvas.DrawBitmap(replacement, 0, 0, plus);
            }
            DocumentRenderer.MixUniformBytes(actual, after, clip, (byte)weight);
            Assert.True(actual.GetPixelSpan().SequenceEqual(expected.GetPixelSpan()), $"Opacity {weight} on {full}");
        }

        static void Fill(SKBitmap bitmap, int seed)
        {
            var span = bitmap.GetPixelSpan();
            for (var y = 0; y < bitmap.Height; y++)
            for (var x = 0; x < bitmap.Width; x++)
            {
                var at = y * bitmap.RowBytes + x * 4;
                var alpha = (x * 5 + y * 11 * seed) % 256;
                for (var channel = 0; channel < 3; channel++)
                    span[at + channel] = (byte)((x * seed + y * 37 + channel * 71) % (alpha + 1));
                span[at + 3] = (byte)alpha;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Color_conversion_from_float_matches_the_premultiplied_reference(bool transparent)
    {
        using var working = Pixels.NewWorkingColor(600, 40, ColorDepth.Sixteen, RgbProfile.DisplayP3);
        using var actual = Pixels.NewColor(572, 24);
        using var expected = Pixels.NewLike(actual);
        var data = MemoryMarshal.Cast<byte, float>(working.GetPixelSpan());
        for (var i = 0; i < data.Length; i += 4)
        {
            data[i] = (i % 313) / 311f;
            data[i + 1] = (i % 269) / 271f;
            data[i + 2] = (i % 107) / 109f;
            data[i + 3] = 1;
        }
        if (transparent) data[4 * (working.Width * 8 + 103) + 3] = .78f;
        var region = new SKRectI(2, 2, 563, 22);
        var origin = new SKPointI(28, 6);
        DocumentRenderer.CopyRows(working, origin, expected, region);
        DocumentRenderer.CopyRows(working, origin, actual, region, inspectOpacity: true);
        Assert.True(expected.GetPixelSpan().SequenceEqual(actual.GetPixelSpan()));
    }
}
