using System.Security.Cryptography;
using Composa.Editing;
using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

[Collection("Viewport pyramid diagnostics")]
public class PyramidPatchTests
{
    private static string Hash(SKBitmap b) => Convert.ToHexString(SHA256.HashData(b.GetPixelSpan()));
    private static SKBitmap Read(SKImage image)
    {
        var result = new SKBitmap(image.Info);
        Assert.True(image.ReadPixels(result.Info, result.GetPixels(), result.RowBytes, 0, 0));
        return result;
    }

    [Theory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public async Task Large_repeated_strokes_preserve_levels_readers_seams_and_history(ColorDepth depth)
    {
        var session = EditorSession.NewCanvas(6000, 4000, new SKColor(119, 83, 170, 183), depth);
        session.Tool = Tool.Move; // No idle brush preparation while inspecting closed stroke states.
        session.ViewZoom = .125;
        session.Foreground = new SKColor(197, 41, 112, 151);
        session.Brush = new BrushSettings { Size = 251, Hardness = .35 };
        var states = new List<(string Pixels, string Level)>();
        void Remember()
        {
            var level = 2;
            using var reduced = Read(Pixels.Level(session.ActiveLayer!.Pixels!, ref level));
            states.Add((Hash(session.ActiveLayer.Pixels!), Hash(reduced)));
        }
        Remember();
        try
        {
            foreach (var point in new[] { new SKPoint(255.4f, 257.6f), new(5990, 3990), new(510, 510) })
            {
                var original = session.ActiveLayer!.Pixels!;
                var level = 1;
                var oldImage = Pixels.Level(original, ref level);
                using var before = Read(oldImage);
                var beforeHash = Hash(before);
                using var started = new ManualResetEventSlim();
                var reader = Task.Run(() =>
                {
                    using var read = new SKBitmap(oldImage.Info);
                    for (var i = 0; i < 8; i++)
                    {
                        started.Set();
                        Assert.True(oldImage.ReadPixels(read.Info, read.GetPixels(), read.RowBytes, 0, 0));
                        Assert.Equal(beforeHash, Hash(read));
                    }
                    GC.KeepAlive(original);
                });
                started.Wait();
                Assert.True(session.BeginStroke(point, out var problem), problem);
                session.ContinueStroke(point + new SKPoint(13, 7));
                session.EndStroke();
                Remember(); // Patches levels while the old committed level is being read.
                await reader;
                using var after = Read(oldImage);
                Assert.Equal(beforeHash, Hash(after));
            }
            var previous = session.ActiveLayer!.Pixels!;
            var owned = false;
            try
            {
                for (var l = 1; l <= 3; l++)
                {
                    var half = Pixels.Halve(previous);
                    if (owned) previous.Dispose();
                    previous = half; owned = true;
                    var level = l;
                    using var actual = Read(Pixels.Level(session.ActiveLayer.Pixels!, ref level));
                    Assert.True(half.GetPixelSpan().SequenceEqual(actual.GetPixelSpan()), $"Level {l} differs, including seam/edge pixels");
                }
            }
            finally { if (owned) previous.Dispose(); }
            for (var i = states.Count - 2; i >= 0; i--)
            {
                session.Undo(); var level = 2;
                using var reduced = Read(Pixels.Level(session.ActiveLayer!.Pixels!, ref level));
                Assert.Equal(states[i].Pixels, Hash(session.ActiveLayer.Pixels!));
                Assert.Equal(states[i].Level, Hash(reduced));
            }
            for (var i = 1; i < states.Count; i++)
            {
                session.Redo(); var level = 2;
                using var reduced = Read(Pixels.Level(session.ActiveLayer!.Pixels!, ref level));
                Assert.Equal(states[i].Pixels, Hash(session.ActiveLayer.Pixels!));
                Assert.Equal(states[i].Level, Hash(reduced));
            }
        }
        finally { session.ReleaseClosedResources([]); }
    }

    [Fact]
    public void Pyramid_mapping_budget_is_hard_and_released_including_fallback_copies()
    {
        if (!OperatingSystem.IsWindows()) return;
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var initial = LayerPixelStorage.PyramidMappedBytes;
        var held = new List<SKBitmap>();
        try
        {
            var info = Pixels.ColorInfo(3000, 3000);
            var root = LayerPixelStorage.AllocatePyramid(info); held.Add(root);
            root.Erase(SKColors.Blue);
            var previous = root;
            var fallback = false;
            var limit = (int)(LayerPixelStorage.PyramidMappingBudget / ((long)info.RowBytes * info.Height)) + 4;
            for (var i = 0; i < limit; i++)
            {
                var before = LayerPixelStorage.PyramidMappedBytes;
                var next = LayerPixelStorage.CopyForPyramid(previous); held.Add(next);
                fallback |= before == LayerPixelStorage.PyramidMappedBytes;
                Assert.InRange(LayerPixelStorage.PyramidMappedBytes, 0, LayerPixelStorage.PyramidMappingBudget);
                Assert.Equal(SKColors.Blue, next.GetPixel(1500, 1500));
                next.SetPixel(13 + i, 17, SKColors.Red);
                LayerPixelStorage.Changed(next, new(13 + i, 17, 14 + i, 18));
                Assert.Equal(SKColors.Blue, root.GetPixel(13 + i, 17));
                if (i > 0) Assert.Equal(SKColors.Red, next.GetPixel(12 + i, 17));
                previous = next;
            }
            Assert.True(fallback, "Held history must eventually fall back instead of exceeding the mapping budget");
        }
        finally { foreach (var bitmap in held) bitmap.Dispose(); }
        Assert.Equal(initial, LayerPixelStorage.PyramidMappedBytes);
    }

    [Fact]
    public void A_fork_keeps_its_backing_section_budgeted_after_the_base_view_is_released()
    {
        if (!OperatingSystem.IsWindows()) return;
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var before = LayerPixelStorage.PyramidMappedBytes;
        var info = Pixels.ColorInfo(3000, 3000);
        var bytes = (long)info.RowBytes * info.Height;
        using (var root = LayerPixelStorage.AllocatePyramid(info))
        {
            root.Erase(SKColors.Blue);
            using var fork = LayerPixelStorage.CopyForPyramid(root);
            Assert.Equal(before + bytes * 2, LayerPixelStorage.PyramidMappedBytes);
            root.Dispose();
            Assert.Equal(before + bytes * 2, LayerPixelStorage.PyramidMappedBytes);
            Assert.Equal(SKColors.Blue, fork.GetPixel(128, 128));
        }
        Assert.Equal(before, LayerPixelStorage.PyramidMappedBytes);
    }

    [Fact]
    public void Dense_pyramid_edits_rebase_without_losing_inherited_pixels()
    {
        using var root = LayerPixelStorage.AllocatePyramid(Pixels.ColorInfo(3000, 3000));
        root.Erase(SKColors.Blue);
        using var dense = LayerPixelStorage.CopyForPyramid(root);
        dense.Erase(SKColors.Red);
        LayerPixelStorage.Changed(dense, dense.Info.Rect);
        using var rebased = LayerPixelStorage.CopyForPyramid(dense);
        using var branch = LayerPixelStorage.CopyForPyramid(rebased);
        Assert.True(dense.GetPixelSpan().SequenceEqual(rebased.GetPixelSpan()));
        Assert.True(dense.GetPixelSpan().SequenceEqual(branch.GetPixelSpan()));
        branch.SetPixel(128, 128, SKColors.Lime);
        Assert.Equal(SKColors.Red, rebased.GetPixel(128, 128));
        Assert.Equal(SKColors.Blue, root.GetPixel(128, 128));
    }

    [Fact]
    public void Small_levels_keep_the_original_allocator_and_independent_copy()
    {
        var before = LayerPixelStorage.PyramidMappedBytes;
        var info = Pixels.ColorInfo(3000, 2000); // RGB8 first reduction of 6000x4000: 24 MB.
        Assert.False(LayerPixelStorage.CanUsePyramidStorage(info));
        using var source = LayerPixelStorage.AllocatePyramid(info);
        source.Erase(SKColors.Blue);
        using var copy = LayerPixelStorage.CopyForPyramid(source);
        Assert.Equal(before, LayerPixelStorage.PyramidMappedBytes);
        Assert.True(source.GetPixelSpan().SequenceEqual(copy.GetPixelSpan()));
        copy.SetPixel(128, 128, SKColors.Red);
        Assert.Equal(SKColors.Blue, source.GetPixel(128, 128));
    }

    [Fact]
    public void Ready_levels_and_native_zoom_do_not_repeat_visibility_checks()
    {
        using var bitmap = Pixels.NewColor(513, 511);
        var layers = new[] { Layer.Raster("Ready", bitmap) };
        var checks = 0;
        bool Skip(Layer _) { checks++; return false; }
        Pixels.PrepareLevels(layers, .25f, Skip);
        Assert.Equal(1, checks);
        Pixels.PrepareLevels(layers, .25f, Skip);
        Pixels.PrepareLevels(layers, .5f, Skip);
        Pixels.PrepareLevels(layers, 1, Skip);
        Assert.Equal(1, checks);
        Pixels.InvalidateCaches(bitmap);
    }
}
