using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

[Collection("GPU raster filters")]
public sealed class GpuBackdropViewportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdBackdropUploadsOnlyThePreparedSurfaceAndTopLayer(bool transformed)
        => await VerifyBackdrop(transformed, cover: false);

    [Fact]
    public async Task MovingAnOpaqueCoverRevealsTheOriginalGpuBackdrop()
        => await VerifyBackdrop(transformed: false, cover: true);

    private static async Task VerifyBackdrop(bool transformed, bool cover)
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_TEST_RASTER_GPU") != "1") return;
        GpuAcceleration.Configure(filters: true, editor: true);
        try
        {
            var device = Assert.IsType<OpenClDevice>(await GpuAcceleration.Initialization!);
            device.ClearCompositeInputs();
            DocumentRenderer.ReleaseGpuBackdrops();
            using var pixels = Pattern(1000, 700, ColorDepth.Eight, RgbProfile.Srgb);
            using var reference = Pixels.NewLike(pixels);
            using var actual = Pixels.NewLike(pixels);
            var document = new Document(actual.Width, actual.Height);
            for (var i = 0; i < 18; i++) document.Layers.Add(Layer.Raster($"Layer {i}", pixels, i % 4, i % 8));
            using var opaque = cover ? Pixels.NewLike(pixels) : null;
            if (opaque != null)
            {
                opaque.Erase(SKColors.Teal);
                Pixels.Invalidate(opaque);
                document.Layers.Add(Layer.Raster("Opaque cover", opaque));
            }
            var top = document.Layers[^1];
            document.SetActive(top.Id);
            document.Layers[2].Opacity = .49;
            if (transformed)
            {
                document.Layers[5].Blend = BlendMode.Multiply;
                document.Layers[9].Transform = document.Layers[9].Transform with { Rotation = 24 };
            }
            var session = new EditorSession(document);
            var area = actual.Info.Rect;
            var before = device.CompositeCacheState();
            session.RenderViewportFrame(actual, area, RenderView.Identity);
            Assert.Equal(before.Dispatches, device.CompositeCacheState().Dispatches);
            Assert.InRange(device.CompositeCacheState().UploadedBytes - before.UploadedBytes, 0, 2L * pixels.ByteCount);
            AssertMatches(RenderView.Identity);

            for (var i = 1; i <= 5; i++)
            {
                top.Transform = top.Transform with { X = 4 * i };
                var previous = device.CompositeCacheState();
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    session.RenderViewportFrame(actual, area, RenderView.Identity);
                    AssertMatches(RenderView.Identity);
                    return device.CompositeCacheState().Dispatches > previous.Dispatches;
                }, TimeSpan.FromSeconds(8)));
                var state = device.CompositeCacheState();
                Assert.True(state.UploadedBytes - previous.UploadedBytes <= 2L * pixels.ByteCount);
                AssertMatches(RenderView.Identity);
            }
            var opened = device.CompositeCacheState();
            document.Layers[3].Opacity = .8;
            session.RenderViewportFrame(actual, area, RenderView.Identity);
            AssertMatches(RenderView.Identity);
            Assert.Equal(opened.Dispatches, device.CompositeCacheState().Dispatches);
            document.Layers[3].Opacity = 1;
            Assert.True(SpinWait.SpinUntil(() =>
            {
                session.RenderViewportFrame(actual, area, RenderView.Identity);
                AssertMatches(RenderView.Identity);
                var returned = device.CompositeCacheState();
                return returned.Dispatches > opened.Dispatches || returned.FrameHits > opened.FrameHits;
            }, TimeSpan.FromSeconds(8)));

            void AssertMatches(RenderView view)
            {
                GpuAcceleration.Configure(filters: true, editor: false);
                try { DocumentRenderer.Render(document, reference, area, view, new() { BypassCompositionCache = true }); }
                finally { GpuAcceleration.Configure(filters: true, editor: true); }
                Assert.True(actual.GetPixelSpan().SequenceEqual(reference.GetPixelSpan()));
            }
        }
        finally { GpuAcceleration.ReleaseCanvasCache(); GpuAcceleration.Configure(filters: false, editor: false); }
    }

    [Theory]
    [InlineData(.33f, false)]
    [InlineData(.62f, false)]
    [InlineData(.87f, true)]
    [InlineData(1f, false)]
    [InlineData(1.33f, true)]
    public async Task ScaledAndFractionalRgb16UsesSkiaSamplesAndExactDeviceComposition(float scale, bool displayConversion)
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_TEST_RASTER_GPU") != "1") return;
        GpuAcceleration.Configure(filters: true, editor: true);
        try
        {
            var device = Assert.IsType<OpenClDevice>(await GpuAcceleration.Initialization!);
            using var pixels = Pattern(1100, 810, ColorDepth.Sixteen, RgbProfile.DisplayP3);
            var size = scale < .5f ? new SKSizeI(304, 218) : new SKSizeI(560, 420);
            using var actual = displayConversion ? Pixels.NewColor(size.Width, size.Height)
                : Pixels.NewWorkingColor(size.Width, size.Height, ColorDepth.Sixteen, RgbProfile.DisplayP3);
            using var expected = Pixels.NewLike(actual);
            var doc = new Document(1100, 810) { Depth = ColorDepth.Sixteen, Profile = RgbProfile.DisplayP3 };
            for (var i = 0; i < 4; i++) doc.Layers.Add(Layer.Raster($"Float layer {i}", pixels, i * .3125f, i * .5625f));
            var active = doc.Layers[^1];
            doc.SetActive(active.Id);
            var session = new EditorSession(doc);
            var view = new RenderView(scale, new(41.75f, 35.375f));
            if (displayConversion) view = view with { OutputOffset = new(-view.Origin.X * scale, -view.Origin.Y * scale) };
            var area = actual.Info.Rect;
            var cold = device.CompositeCacheState();
            session.RenderViewportFrame(actual, area, view);
            AssertMatches();
            Assert.Equal(cold.Dispatches, device.CompositeCacheState().Dispatches);
            foreach (var x in new[] { 8.75, 13.125, 9.3125 })
            {
                active.Transform = active.Transform with { X = x };
                var previous = device.CompositeCacheState();
                session.RenderViewportFrame(actual, area, view);
                var drawn = device.CompositeCacheState();
                Assert.True(drawn.Dispatches > previous.Dispatches, $"OpenCL did not composite at scale {scale}");
                AssertMatches();
            }

            var firstView = view;
            var secondOrigin = view.Origin + new SKPoint(6.75f, 3.125f);
            var secondView = new RenderView(scale, secondOrigin);
            if (displayConversion) secondView = secondView with { OutputOffset = new(-secondOrigin.X * scale, -secondOrigin.Y * scale) };
            view = secondView;
            session.RenderViewportFrame(actual, area, view);
            AssertMatches();
            for (var i = 0; i < 6; i++)
            {
                view = i % 2 == 0 ? firstView : secondView;
                var previous = device.CompositeCacheState();
                session.RenderViewportFrame(actual, area, view);
                var drawn = device.CompositeCacheState();
                Assert.True(drawn.Dispatches > previous.Dispatches || drawn.FrameHits > previous.FrameHits,
                    $"OpenCL did not present a retained view at scale {scale}");
                AssertMatches();
            }

            active.Transform = active.Transform with { X = 97.125 };
            var edge = device.CompositeCacheState();
            session.RenderViewportFrame(actual, area, view);
            AssertMatches();
            Assert.Equal(edge.Dispatches, device.CompositeCacheState().Dispatches);

            void AssertMatches()
            {
                DocumentRenderer.Render(doc, expected, area, view, new() { BypassCompositionCache = true });
                var wanted = expected.GetPixelSpan();
                var drawn = actual.GetPixelSpan();
                var first = wanted.CommonPrefixLength(drawn);
                Assert.True(first == wanted.Length, $"First unequal byte at {first} on scale {scale}, display {displayConversion}.");
            }
        }
        finally { GpuAcceleration.ReleaseCanvasCache(); GpuAcceleration.Configure(filters: false, editor: false); }
    }

    private static SKBitmap Pattern(int width, int height, ColorDepth depth, RgbProfile profile)
    {
        var bitmap = Pixels.NewWorkingColor(width, height, depth, profile);
        var pixels = new PixelBuffer(bitmap);
        var random = new Random(11409);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var alpha = random.NextSingle();
            pixels.Write(x, y, new(alpha * random.NextSingle(), alpha * random.NextSingle(), alpha * random.NextSingle(), alpha));
        }
        return bitmap;
    }
}
