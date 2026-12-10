using Composa.App.Controls;
using Composa.ColorManagement;
using Composa.Rendering;
using SkiaSharp;
using System.Reflection;

namespace Composa.App.Tests;

public class CanvasFrameBufferTests
{
    [Fact]
    public void A_recorded_native_image_keeps_its_buffer_leased_after_managed_presentation_release()
    {
        using var pool = new CanvasFrameBuffers(() => { });
        var info = Pixels.WorkingInfo(120, 80, Composa.Model.ColorDepth.Eight, RgbProfile.Srgb);
        var first = pool.Rent(info, RgbProfile.Srgb)!;
        var second = pool.Rent(info, RgbProfile.Srgb)!;
        var third = pool.Rent(info, RgbProfile.Srgb)!;
        first.Pixels.Erase(SKColors.Coral);
        var type = typeof(CanvasView).GetNestedType("ViewportImage", BindingFlags.NonPublic)!;
        var presentation = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
            null, [first.Pixels, false, (Action)first.Release], null)!;
        var image = (SKImage)type.GetProperty("Image")!.GetValue(presentation)!;
        using var recorder = new SKPictureRecorder();
        recorder.BeginRecording(new SKRect(0, 0, 120, 80)).DrawImage(image, 0, 0);
        var picture = recorder.EndRecording();
        type.GetMethod("Release")!.Invoke(presentation, null);
        Assert.Null(pool.Rent(info, RgbProfile.Srgb));
        using (var target = Pixels.NewColor(120, 80))
        using (var canvas = new SKCanvas(target)) { canvas.DrawPicture(picture); canvas.Flush(); Assert.Equal(first.Pixels.Bytes, target.Bytes); }
        picture.Dispose();
        Assert.Same(first, pool.Rent(info, RgbProfile.Srgb));
        first.Release(); second.Release(); third.Release();
    }

    [Fact]
    public void Three_leases_bound_memory_and_disposal_waits_for_readers()
    {
        var returned = 0;
        using var pool = new CanvasFrameBuffers(() => returned++);
        var info = Pixels.WorkingInfo(120, 80, Composa.Model.ColorDepth.Eight, RgbProfile.Srgb);
        var first = pool.Rent(info, RgbProfile.Srgb)!;
        var second = pool.Rent(info, RgbProfile.Srgb)!;
        var third = pool.Rent(info, RgbProfile.Srgb)!;
        first.Pixels.Erase(SKColors.Coral); var pixels = first.Pixels; var bytes = pixels.Bytes;
        Assert.Null(pool.Rent(info, RgbProfile.Srgb)); Assert.Equal(3, pool.Count);
        second.Release(); Assert.Same(second, pool.Rent(info, RgbProfile.Srgb));
        Assert.Equal(bytes, pixels.Bytes);
        pool.Dispose(); Assert.NotEqual(IntPtr.Zero, pixels.Handle); Assert.Equal(bytes, pixels.Bytes);
        first.Release(); second.Release(); third.Release(); Assert.Equal(IntPtr.Zero, pixels.Handle);
        Assert.Equal(0, pool.Bytes); Assert.Equal(1, returned);
    }

    [Fact]
    public void Damage_union_and_subtraction_keep_every_pixel_with_bounded_fragmentation()
    {
        var input = Enumerable.Range(0, 80).Select(i => new SKRectI(i % 10 * 7, i / 10 * 5, i % 10 * 7 + 3, i / 10 * 5 + 2)).ToArray();
        var merged = CanvasFrameDamage.Merge(input); Assert.InRange(merged.Length, 1, 16);
        Assert.All(input, r => Assert.Contains(merged, m => m.Contains(r)));
        var cuts = new[] { new SKRectI(3, 4, 17, 13), new(9, 11, 27, 24), new(0, 0, 2, 30) };
        var rest = CanvasFrameDamage.Except([new(0, 0, 30, 30)], cuts);
        for (var y = 0; y < 30; y++)
        for (var x = 0; x < 30; x++) Assert.Equal(!cuts.Any(r => r.Contains(x, y)), rest.Any(r => r.Contains(x, y)));
        for (var i = 0; i < rest.Length; i++)
        for (var j = 0; j < i; j++) Assert.False(rest[i].IntersectsWith(rest[j]));
    }
}
