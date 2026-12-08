using System.Runtime.CompilerServices;
using Composa.Model;
using SkiaSharp;

namespace Composa.Vision;

internal static class MockupIntrinsics
{
    private const int Edge = 448;
    private static readonly ConditionalWeakTable<SKBitmap, Maps> cache = new();

    internal sealed record Maps(int Width, int Height, float[] Color, MockupLightMap Light);

    public static Maps? Cached(SKBitmap photo) => cache.TryGetValue(photo, out var maps) ? maps : null;

    public static Maps? Analyze(SKBitmap photo, CancellationToken cancellation)
    {
        if (Cached(photo) is { } ready) return ready;
        if (!ModelRunner.CanRun(Model)) return null;
        var scale = (double)Edge / Math.Max(photo.Width, photo.Height);
        var width = Math.Clamp((int)Math.Round(photo.Width * scale), 1, Edge);
        var height = Math.Clamp((int)Math.Round(photo.Height * scale), 1, Edge);
        var source = MoGeDepth.PrepareInput(photo, width, height).Pixels;
        var input = new float[3 * Edge * Edge];
        var left = (Edge - width) / 2;
        var top = (Edge - height) / 2;
        for (var y = 0; y < Edge; y++)
        for (var x = 0; x < Edge; x++)
        {
            var offset = (Reflect(y - top, height) * width + Reflect(x - left, width)) * 3;
            for (var channel = 0; channel < 3; channel++)
                input[(channel * Edge + y) * Edge + x] = source[offset + channel] / 255f;
        }
        var result = ModelRunner.RunImage(Model, input, Edge, Edge, cancellation);
        if (result.Width != Edge || result.Height != Edge || result.Planes.Length != 6 * Edge * Edge)
            throw new InvalidDataException("Invalid CRefNet-E output size.");
        var color = new float[width * height * 3];
        var light = new float[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var pixel = y * width + x;
            for (var channel = 0; channel < 3; channel++)
                color[pixel * 3 + channel] = Read(channel, x, y);
            light[pixel] = .2126f * Read(3, x, y) + .7152f * Read(4, x, y) + .0722f * Read(5, x, y);
        }
        cancellation.ThrowIfCancellationRequested();
        return cache.GetValue(photo, _ => new(width, height, color, MockupLightMap.Create(width, height, light)));

        float Read(int channel, int x, int y)
        {
            var value = result.Planes[((channel * Edge + top + y) * Edge + left + x)];
            return float.IsFinite(value) ? value : .5f;
        }
    }

    private static int Reflect(int position, int length)
    {
        if (length == 1) return 0;
        var period = 2 * (length - 1);
        position = ((position % period) + period) % period;
        return position < length ? position : period - position;
    }

    private sealed record ModelFile() : OnnxModel("crefnet-e", "CRefNet-E", "crefnet-e.onnx",
        "34669f0d65e8b9f8bd75a2e9e87703c5cd33ff2163280d08bde4bb972a4e278f", 37_809_800,
        "Apache-2.0", "Jundan Luo, Nanxuan Zhao, Wenbin Li and Christian Richardt",
        "https://github.com/JundanLuo/CRefNet", "");

    internal static OnnxModel Model { get; } = new ModelFile();
}
