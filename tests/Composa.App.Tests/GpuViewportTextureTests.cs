using System.Runtime.InteropServices;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;
using Xunit;

namespace Composa.App.Tests;

[CollectionDefinition("GPU viewport textures", DisableParallelization = true)]
public sealed class GpuViewportTextureCollection;

[Collection("GPU viewport textures")]
public sealed class GpuViewportTextureTests
{
    [Fact]
    public void RetainsHardwareFrameAndRecomposesChangedTopOverTextureBackdrop()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("COMPOSA_TEST_RASTER_GPU") != "1") return;
        using var window = new HiddenGlContext();
        Assert.DoesNotContain("GDI Generic", window.Renderer, StringComparison.OrdinalIgnoreCase);
        var expectedDevice = Environment.GetEnvironmentVariable("COMPOSA_TEST_GPU_DEVICE");
        if (!string.IsNullOrEmpty(expectedDevice)) Assert.Contains(expectedDevice, window.Renderer, StringComparison.OrdinalIgnoreCase);
        using var graphics = Assert.IsType<GRContext>(GRContext.CreateGl());

        GpuAcceleration.Configure(filters: false, editor: true);
        var cache = new CanvasView.ViewportSurface();
        var fresh = new CanvasView.ViewportSurface();
        try
        {
            using var basePixels = Pixels.NewColor(512, 420);
            using var overlay = Pixels.NewColor(136, 166);
            using var mask = Pixels.NewMask(overlay.Width, overlay.Height, 127);
            basePixels.Erase(SKColors.MidnightBlue);
            overlay.Erase(new SKColor(227, 87, 85, 201));
            var document = new Document(512, 420);
            var session = new EditorSession(document);
            document.Layers.Add(Layer.Raster("Base", basePixels));
            for (var i = 0; i < 6; i++)
            {
                var layer = Layer.Raster($"Overlay {i}", overlay, i * 24 + 15, i * 11 + 24);
                layer.Blend = i % 2 == 0 ? BlendMode.Multiply : BlendMode.Screen;
                layer.Opacity = .59;
                layer.Transform = layer.Transform with { Rotation = i * 9 };
                layer.Mask = mask;
                if (i == 3) layer.Effects = new() { Stroke = new() { Size = 3 } };
                document.Layers.Add(layer);
            }
            var moving = Layer.Raster("Moving", overlay, 279, 69);
            document.Layers.Add(moving);
            using var srgb = SKColorSpace.CreateSrgb();
            var info = new SKImageInfo(465, 357, SKColorType.Rgba8888, SKAlphaType.Premul, srgb);
            using var warmEffects = Pixels.NewColor(info.Width, info.Height);
            session.RenderViewportFrame(warmEffects, warmEffects.Info.Rect, new RenderView(.88f, SKPoint.Empty));
            var frame = Assert.IsType<SKImage>(cache.DrawTexture(info, graphics, Capture()));
            Assert.True(frame.IsTextureBacked);
            Assert.Same(frame, cache.DrawTexture(info, graphics, Capture()));
            foreach (var x in new[] { 301, 220, 344 })
            {
                moving.Transform = moving.Transform with { X = x, Rotation = x % 35 };
                var scene = Capture();
                frame = Assert.IsType<SKImage>(cache.DrawTexture(info, graphics, scene));
                fresh.Reset();
                var reference = Assert.IsType<SKImage>(fresh.DrawTexture(info, graphics, scene));
                using var actual = Pixels.NewColor(info.Width, info.Height);
                using var expected = Pixels.NewLike(actual);
                Assert.True(frame.ReadPixels(info, actual.GetPixels(), actual.RowBytes));
                Assert.True(reference.ReadPixels(info, expected.GetPixels(), expected.RowBytes));
                Assert.True(actual.GetPixelSpan().SequenceEqual(expected.GetPixelSpan()), $"Texture pixels at X={x}");
            }
            var changedSize = new SKImageInfo(info.Width + 7, info.Height + 9, info.ColorType, info.AlphaType, info.ColorSpace);
            var shifted = Assert.IsType<DocumentRenderer.ViewportScene>(session.CaptureGpuViewport(
                new(changedSize.Width, changedSize.Height), new RenderView(.73f, new(8.75f, 12.625f)), movingLayer: false));
            var otherFrame = Assert.IsType<SKImage>(cache.DrawTexture(changedSize, graphics, shifted));
            Assert.Same(frame, cache.DrawTexture(info, graphics, Capture()));
            Assert.Same(otherFrame, cache.DrawTexture(changedSize, graphics, shifted));
            Assert.Null(cache.DrawTexture(new SKImageInfo(8192, 8192), graphics, Capture()));
            graphics.AbandonContext(releaseResources: true);
            cache.CheckOwner(graphics);
            Assert.Null(cache.DrawTexture(info, graphics, Capture()));

            DocumentRenderer.ViewportScene Capture() => Assert.IsType<DocumentRenderer.ViewportScene>(
                session.CaptureGpuViewport(new(info.Width, info.Height), new RenderView(.88f, SKPoint.Empty), movingLayer: false));
        }
        finally
        {
            fresh.Reset();
            cache.Reset();
            GpuAcceleration.Configure(filters: false, editor: false);
        }
    }

    private sealed class HiddenGlContext : IDisposable
    {
        private nint window, dc, rc;

        internal HiddenGlContext()
        {
            try
            {
                // WS_POPUP without WS_VISIBLE provides a drawable with no on-screen window.
                window = CreateWindowExW(0, "STATIC", "", 0x80000000, 0, 0, 16, 16, 0, 0, 0, 0);
                Assert.NotEqual(0, window);
                dc = GetDC(window);
                Assert.NotEqual(0, dc);
                var descriptor = new PixelFormat { Size = (ushort)Marshal.SizeOf<PixelFormat>(), Version = 1, Flags = 0x24,
                    ColorBits = 32, AlphaBits = 8, DepthBits = 24, StencilBits = 8 };
                var format = ChoosePixelFormat(dc, in descriptor);
                Assert.NotEqual(0, format);
                Assert.True(SetPixelFormat(dc, format, in descriptor));
                rc = wglCreateContext(dc);
                Assert.NotEqual(0, rc);
                Assert.True(wglMakeCurrent(dc, rc));
            }
            catch { Dispose(); throw; }
        }

        internal string Renderer => Marshal.PtrToStringAnsi(glGetString(0x1F01)) ?? "";

        public void Dispose()
        {
            if (rc != 0) { wglMakeCurrent(0, 0); wglDeleteContext(rc); rc = 0; }
            if (dc != 0) { ReleaseDC(window, dc); dc = 0; }
            if (window != 0) { DestroyWindow(window); window = 0; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PixelFormat
        {
            public ushort Size, Version;
            public uint Flags;
            public byte PixelType, ColorBits, RedBits, RedShift, GreenBits, GreenShift, BlueBits, BlueShift, AlphaBits, AlphaShift,
                AccumBits, AccumRedBits, AccumGreenBits, AccumBlueBits, AccumAlphaBits, DepthBits, StencilBits, AuxBuffers, LayerType, Reserved;
            public uint LayerMask, VisibleMask, DamageMask;
        }

        [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style,
            int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
        [DllImport("user32")] private static extern nint GetDC(nint window);
        [DllImport("user32")] private static extern int ReleaseDC(nint window, nint dc);
        [DllImport("user32")] private static extern bool DestroyWindow(nint window);
        [DllImport("gdi32")] private static extern int ChoosePixelFormat(nint dc, in PixelFormat descriptor);
        [DllImport("gdi32")] private static extern bool SetPixelFormat(nint dc, int format, in PixelFormat descriptor);
        [DllImport("opengl32")] private static extern nint wglCreateContext(nint dc);
        [DllImport("opengl32")] private static extern bool wglDeleteContext(nint rc);
        [DllImport("opengl32")] private static extern bool wglMakeCurrent(nint dc, nint rc);
        [DllImport("opengl32")] private static extern nint glGetString(uint name);
    }
}
