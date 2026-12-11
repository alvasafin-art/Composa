#if CANVAS_PERFORMANCE
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Composa.ColorManagement;
using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class WarpRasterPerformance
{
    [AvaloniaFact]
    public void Replay()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_WARP_RASTER_PERF") is not { } output) return;
        GpuAcceleration.Configure(filters: false, editor: false);
        var rows = new List<object>();
        var longRun = Environment.GetEnvironmentVariable("COMPOSA_WARP_RASTER_LONG") == "1";
        foreach (var depth in new[] { ColorDepth.Eight, ColorDepth.Sixteen })
        {
            using var source = Pixels.NewWorkingColor(4608, 3072, depth, RgbProfile.DisplayP3);
            using (var canvas = new SKCanvas(source))
            {
                using var paint = new SKPaint { Shader = SKShader.CreateLinearGradient(new(0, 0), new(4608, 3072), [new SKColor(34, 110, 216, 179), new SKColor(222, 70, 50, 231)], null, SKShaderTileMode.Clamp) };
                canvas.DrawRect(7, 11, 4590, 3050, paint);
            }
            var original = Hash(source);
            using var mask = Pixels.NewMask(source.Width, source.Height);
            using (var canvas = new SKCanvas(mask))
            using (var paint = new SKPaint { Shader = SKShader.CreateLinearGradient(new(0, 0), new(4608, 3072), [SKColors.Transparent, SKColors.White], null, SKShaderTileMode.Clamp) }) canvas.DrawPaint(paint);
            foreach (var folded in longRun ? new[] { false } : new[] { false, true })
            foreach (var masked in longRun ? new[] { false } : new[] { false, true })
            foreach (var scale in new[] { .25, 1.0 })
            {
                var mesh = WarpMesh.Create(4, 4).WithPoint(12, folded ? new(.92, .1) : new(.53, .52));
                for (var i = 0; i < (longRun ? 31 : 8); i++)
                {
                    CanvasPerformanceTrace.Reset(); var start = Stopwatch.GetTimestamp();
                    using var result = WarpRenderer.Render(source, mesh, masked ? mask : null, scale);
                    var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    rows.Add(new { depth = depth.ToString(), folded, masked, scale, iteration = i, ms, hash = Hash(result.Bitmap), bounds = result.Bounds.ToString(), trace = CanvasPerformanceTrace.Snapshot() });
                }
            }
            // Unchanged control: sparse full-resolution remap, including freeze marks and reconstruction.
            var field = new LiquifyField(source.Width, source.Height);
            for (var i = 0; i < 8; i++)
            {
                field = field.Stroke(new(2200 + i * 8, 1500), new(2210 + i * 8, 1507), LiquifyTool.Push, 590);
                var start = Stopwatch.GetTimestamp(); using var result = field.Render(source);
                rows.Add(new { depth = depth.ToString(), phase = "Liquify native control", iteration = i, ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds, hash = Hash(result) });
            }
            Assert.Equal(original, Hash(source));
        }
        File.WriteAllText(output, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
    }
    private static string Hash(SKBitmap image) => Convert.ToHexString(SHA256.HashData(image.GetPixelSpan()));
}
#endif
