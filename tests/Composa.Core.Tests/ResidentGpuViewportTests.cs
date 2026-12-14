using System.Diagnostics;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

[Collection("GPU raster filters")]
public sealed class ResidentGpuViewportTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task ReusesResidentBackdropAndFullFrameAfterLocalChanges()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_TEST_RASTER_GPU") != "1") return;
        GpuAcceleration.Configure(filters: true, editor: true);
        try
        {
            var device = Assert.IsType<OpenClDevice>(await GpuAcceleration.Initialization!);
            var expectedDevice = Environment.GetEnvironmentVariable("COMPOSA_TEST_GPU_DEVICE");
            if (!string.IsNullOrEmpty(expectedDevice)) Assert.Contains(expectedDevice, device.Device, StringComparison.OrdinalIgnoreCase);
            Assert.True(device.CompositeAvailable, device.Device);
            Assert.True(device.CompositeCoverageAvailable, "Aligned coverage did not match Skia.");
            Assert.True(device.CompositeBlendAvailable, "Separable blending did not match Skia.");
            Assert.True(device.CompositeColorAvailable, "Separable color adjustment did not match the CPU.");

            var document = new Document(642, 513);
            using var background = Raster(640, 512, 63);
            using var color = Raster(432, 330, 64);
            using var mask = Pixels.NewMask(color.Width, color.Height);
            new Random(65).NextBytes(mask.GetPixelSpan());
            document.Layers.Add(Layer.Raster("Background", background));
            for (var i = 0; i < 20; i++)
            {
                var layer = Layer.Raster($"Layer {i}", color, (i * 19) % 65, (i * 17) % 91);
                if (i == 3) { layer.Mask = mask; layer.Opacity = .73; }
                if (i == 5) layer.Blend = BlendMode.Screen;
                if (i == 7) layer.Blend = BlendMode.Multiply;
                if (i == 9) layer.Effects = new() { Shadow = new() { Blur = 12, Distance = 8 }, Stroke = new() { Size = 3 } };
                document.Layers.Add(layer);
            }
            document.Layers.Add(new Layer { Kind = LayerKind.Adjustment, Adjustment = new ExposureAdjustment { Exposure = .61 } });
            var moving = Layer.Raster("Moving", color, 92, 81);
            document.Layers.Add(moving);
            using var expected = Pixels.NewColor(660, 531);
            using var actual = Pixels.NewLike(expected);
            var area = new SKRectI(12, 11, 641, 511);
            var view = new RenderView(1, new(9, 3));
            RenderCompare();
            var first = device.CompositeCacheState();

            RenderCompare();
            var repeated = device.CompositeCacheState();
            Assert.Equal(first.Dispatches, repeated.Dispatches);
            Assert.Equal(first.UploadedBytes, repeated.UploadedBytes);
            Assert.Equal(first.FrameHits + 1, repeated.FrameHits);
            Assert.Equal((long)area.Width * area.Height * 4, repeated.ReadbackBytes - first.ReadbackBytes);

            moving.Transform = moving.Transform with { X = 59, Y = 123 };
            RenderCompare();
            var moved = device.CompositeCacheState();
            Assert.Equal(repeated.BackdropHits + 1, moved.BackdropHits);
            Assert.Equal(repeated.Dispatches + 1, moved.Dispatches);

            using var edited = Pixels.Clone(color);
            edited.SetPixel(190, 180, SKColors.White);
            Pixels.Invalidate(edited);
            moving.Pixels = edited;
            RenderCompare(new SKRectI(181, 153, 272, 237));
            var patched = device.CompositeCacheState();
            Assert.Equal(moved.BackdropHits + 1, patched.BackdropHits);
            Assert.Equal(moved.Dispatches + 1, patched.Dispatches);
            Assert.Equal(91L * 84 * 4, patched.ReadbackBytes - moved.ReadbackBytes);
            RenderCompare();
            Assert.Equal(patched.BackdropHits + 1, device.CompositeCacheState().BackdropHits);

            // Changing the input generation in place is permitted for uncommitted previews only.
            Pixels.SetLive(edited, true);
            edited.SetPixel(191, 179, SKColors.Tomato);
            Pixels.Invalidate(edited);
            RenderCompare();
            var firstLive = device.CompositeCacheState();
            edited.SetPixel(191, 179, SKColors.Turquoise);
            Pixels.Invalidate(edited);
            RenderCompare();
            var secondLive = device.CompositeCacheState();
            Assert.Equal(firstLive.FrameHits, secondLive.FrameHits);
            Assert.Equal(firstLive.BackdropHits + 1, secondLive.BackdropHits);
            Assert.True(secondLive.UploadedBytes > firstLive.UploadedBytes);
            Pixels.SetLive(edited, false);
            RenderCompare();

            var state = device.CompositeCacheState();
            Assert.True(state.RetainedInputBytes <= state.InputLimit);
            Assert.True(state.DeviceBytes <= state.DeviceLimit);
            device.ClearCompositeInputs();
            Assert.Equal(0UL, device.CompositeCacheState().DeviceBytes);

            device.Dispose();
            Assert.False(DocumentRenderer.TryRenderGpu(document, actual, area, view, null));
            new EditorSession(document).RenderViewportFrame(actual, area, view);
            Assert.True(expected.GetPixelSpan().SequenceEqual(actual.GetPixelSpan()));

            void RenderCompare(SKRectI? patch = null)
            {
                GpuAcceleration.Configure(filters: true, editor: false);
                var rect = patch ?? area;
                DocumentRenderer.Render(document, expected, rect, view);
                GpuAcceleration.Configure(filters: true, editor: true);
                Assert.True(SpinWait.SpinUntil(() => DocumentRenderer.TryRenderGpu(document, actual, rect, view, null),
                    TimeSpan.FromSeconds(8)), $"OpenCL composite did not run on {device.Device}.");
                Assert.True(expected.GetPixelSpan().SequenceEqual(actual.GetPixelSpan()), "The resident frame differs from CPU rendering.");
            }
        }
        finally { GpuAcceleration.Configure(filters: false, editor: false); }
    }

    [Fact]
    public async Task LiveBrushRendersOnlyTheChangedLayerAfterTheFirstFrame()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_TEST_RASTER_GPU") != "1") return;
        GpuAcceleration.Configure(filters: true, editor: true);
        var inputs = new List<SKBitmap>();
        try
        {
            var device = Assert.IsType<OpenClDevice>(await GpuAcceleration.Initialization!);
            var doc = new Document(1280, 768);
            for (var i = 0; i < 80; i++)
            {
                var pixels = Pixels.NewColor(doc.Width, doc.Height);
                inputs.Add(pixels);
                pixels.Erase(new SKColor((byte)(86 + i), (byte)(190 - i), 110, 180));
                doc.Layers.Add(Layer.Raster($"Layer {i}", pixels));
            }
            doc.SetActive(doc.Layers[^1].Id);
            var session = new EditorSession(doc)
            {
                Tool = Tool.Brush,
                Brush = new BrushSettings { Size = 64, Hardness = .5, Opacity = .85, Flow = .7 }
            };
            using var cpu = Pixels.NewColor(doc.Width, doc.Height);
            using var gpu = Pixels.NewLike(cpu);
            var full = gpu.Info.Rect;
            var area = new SKRectI(512, 256, 704, 448);
            Assert.True(session.BeginStroke(new(560, 350), out var problem), problem);
            Assert.True(SpinWait.SpinUntil(() =>
            {
                var before = device.CompositeCacheState().Dispatches;
                session.RenderViewportFrame(gpu, area, RenderView.Identity, bandExtent: full);
                return device.CompositeCacheState().Dispatches > before;
            }, TimeSpan.FromSeconds(8)), "The dense scene never used OpenCL.");
            var baseline = new double[11];
            var resident = new double[11];
            for (var i = 0; i < 13; i++)
            {
                session.ContinueStroke(new(568 + i * 8, 350));
                GpuAcceleration.Configure(filters: true, editor: false);
                var cpuStart = Stopwatch.GetTimestamp();
                session.RenderViewportFrame(cpu, area, RenderView.Identity, bandExtent: full);
                var cpuTime = Stopwatch.GetElapsedTime(cpuStart).TotalMilliseconds;
                GpuAcceleration.Configure(filters: true, editor: true);
                var previous = device.CompositeCacheState();
                var gpuStart = Stopwatch.GetTimestamp();
                session.RenderViewportFrame(gpu, area, RenderView.Identity, bandExtent: full);
                var gpuTime = Stopwatch.GetElapsedTime(gpuStart).TotalMilliseconds;
                var updated = device.CompositeCacheState();
                Assert.Equal(previous.BackdropHits + 1, updated.BackdropHits);
                Assert.Equal(previous.Dispatches + 1, updated.Dispatches);
                Assert.Equal(192L * 192 * 4, updated.UploadedBytes - previous.UploadedBytes);
                Assert.Equal(192L * 192 * 4, updated.ReadbackBytes - previous.ReadbackBytes);
                Assert.True(cpu.GetPixelSpan().SequenceEqual(gpu.GetPixelSpan()), $"Dab {i}");
                if (i >= 2) { baseline[i - 2] = cpuTime; resident[i - 2] = gpuTime; }
            }
            session.CancelStroke();

            Array.Sort(baseline);
            Array.Sort(resident);
            output.WriteLine(FormattableString.Invariant($"{device.Device}: 80 layers, 192x192 damage, median CPU {baseline[5]:F3} ms, OpenCL {resident[5]:F3} ms."));
        }
        finally
        {
            GpuAcceleration.Configure(filters: false, editor: false);
            foreach (var input in inputs) input.Dispose();
        }
    }

    [Fact]
    public async Task OverBudgetInputSetFallsBackBeforeUploadingAndColdInputsStayBounded()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_TEST_RASTER_GPU") != "1") return;
        GpuAcceleration.Configure(filters: true, editor: true);
        var inputs = new List<SKBitmap>();
        try
        {
            var device = Assert.IsType<OpenClDevice>(await GpuAcceleration.Initialization!);
            device.ClearCompositeInputs();
            using var bitmap = Raster(1024, 1024, 899);
            using var target = Pixels.NewLike(bitmap);
            var area = target.Info.Rect;
            var inputLimit = device.CompositeCacheState().InputLimit;
            var count = Math.Max(3, (int)(inputLimit / (ulong)bitmap.ByteCount) + 1);
            for (var i = 0; i < count; i++) inputs.Add(Pixels.Subset(bitmap, bitmap.Info.Rect));
            var layers = inputs.Select(static source => new GpuCompositeLayer(source, source.Info.Rect, default)).ToArray();
            var before = device.CompositeCacheState();
            Assert.False(device.TryComposite(target, area, layers, retainInputs: true));
            Assert.Equal(before.UploadedBytes, device.CompositeCacheState().UploadedBytes);
            Assert.Equal(0UL, device.CompositeCacheState().DeviceBytes);

            var fitting = layers[..3];
            if (inputLimit < (ulong)bitmap.ByteCount * 3) return;
            Assert.True(SpinWait.SpinUntil(() => device.TryComposite(target, area, fitting, retainInputs: true), TimeSpan.FromSeconds(8)));
            var warm = device.CompositeCacheState();
            Assert.Equal((ulong)bitmap.ByteCount * 3, warm.RetainedInputBytes);
            Assert.True(warm.RetainedInputBytes <= warm.InputLimit);
            Assert.True(warm.DeviceBytes <= warm.DeviceLimit);
            device.ClearCompositeInputs();
            Assert.Equal(0UL, device.CompositeCacheState().DeviceBytes);
        }
        finally
        {
            GpuAcceleration.Configure(filters: false, editor: false);
            foreach (var input in inputs) input.Dispose();
        }
    }

    [Fact]
    public void DirectViewportKeysIncludeTransformsMaskGenerationAndExplicitOrigin()
    {
        var document = new Document(420, 360);
        using var image = Raster(220, 160, 78);
        using var mask = Pixels.NewMask(image.Width, image.Height, 125);
        var layer = Layer.Raster("Transformed", image, 67, 62);
        layer.Transform = layer.Transform with { Rotation = 17 };
        layer.Mask = mask;
        layer.Blend = BlendMode.Multiply;
        layer.Opacity = .72;
        document.Layers.Add(layer);
        var view = new RenderView(1.25f, new(900, 600)) { OutputOffset = new(4, 6) };
        var size = new SKSizeI(350, 280);
        var scene = Capture();
        var key = scene.CaptureKey(scene.LayerCount);
        Assert.True(Capture().Matches(key));
        Assert.False(Assert.IsType<DocumentRenderer.ViewportScene>(
            DocumentRenderer.CaptureViewport(document, size, view with { OutputOffset = new(5, 6) })).Matches(key));
        using var baseline = Pixels.NewColor(size.Width, size.Height);
        using var replay = Pixels.NewLike(baseline);
        DocumentRenderer.Render(document, baseline, baseline.Info.Rect, view with { Origin = new(-3.2f, -4.8f) });
        using (var canvas = new SKCanvas(replay)) scene.Draw(canvas);
        Assert.True(baseline.GetPixelSpan().SequenceEqual(replay.GetPixelSpan()));

        layer.Transform = layer.Transform with { X = 68 };
        Assert.False(Capture().Matches(key));
        layer.Transform = layer.Transform with { X = 67 };
        Assert.True(Capture().Matches(key));
        Pixels.Invalidate(mask);
        Assert.False(Capture().Matches(key));

        DocumentRenderer.ViewportScene Capture() => Assert.IsType<DocumentRenderer.ViewportScene>(
            DocumentRenderer.CaptureViewport(document, size, view));
    }

    private static SKBitmap Raster(int width, int height, int seed)
    {
        var bitmap = Pixels.NewColor(width, height);
        var pixels = new PixelBuffer(bitmap);
        var random = new Random(seed);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var a = random.NextSingle();
            pixels.Write(x, y, new(a * random.NextSingle(), a * random.NextSingle(), a * random.NextSingle(), a));
        }
        return bitmap;
    }
}
