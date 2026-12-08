using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Vision;

public static class SiaxUpscaler
{
    private sealed record Weight() : OnnxModel("nmkd-siax-4x", "4x NMKD Siax 200k", "4x_NMKD-Siax_200k.onnx",
        "ef23e2889916c6d15896a2eb836c6a3f93232eabe777db5cd0b880595a8f85c1", 67_167_471, "WTFPL", "NMKD",
        "https://openmodeldb.info/models/4x-NMKD-Siax-CX",
        "https://huggingface.co/notaneimu/onnx-image-models/resolve/e4cafda1199bcec66a76b10025aafb655cd0ff30/4x_NMKD-Siax_200k.onnx");
    public static OnnxModel Model { get; } = new Weight();

    public static bool UsesSharedIntelGpu => ModelRunner.PreferGpu && WindowsGpuAdapters.Available.FirstOrDefault()
        is { Vendor: 0x8086, DedicatedMemory: < 536870912 };

    public static SKBitmap Run(SKBitmap source, int scale, CancellationToken token, IProgress<double>? progress = null,
        Func<float[], int, int, CancellationToken, float[]>? runTile = null)
    {
        if (scale is not (2 or 4)) throw new ArgumentOutOfRangeException(nameof(scale));
        int width = checked(source.Width * scale), height = checked(source.Height * scale);
        var depth = Pixels.DepthOf(source);
        if (!DocumentLimits.FitsSurface(width, height, source.BytesPerPixel))
            throw new InvalidOperationException("The enlarged image exceeds the document size limit.");
        using var rgb = Pixels.ConvertWorking(source, depth, RgbProfile.Srgb);
        // Keep the smoothly resampled source alpha. The network predicts straight RGB only.
        using var result = EditorSession.Resample(rgb, width, height);
        var input = new PixelBuffer(rgb);
        var output = new PixelBuffer(result);
        const int halo = 24;
        int tile = UsesSharedIntelGpu ? 64 : 128;
        // Keep one input shape on every tile, including edges. DirectML compiles a graph per shape.
        int w = Math.Min(tile + 2 * halo, source.Width), h = Math.Min(tile + 2 * halo, source.Height);
        var tensor = new float[3 * w * h];
        int total = ((source.Width + tile - 1) / tile) * ((source.Height + tile - 1) / tile);
        int done = 0;
        for (int y = 0; y < source.Height; y += tile)
        for (int x = 0; x < source.Width; x += tile)
        {
            token.ThrowIfCancellationRequested();
            int x0 = Math.Clamp(x - halo, 0, source.Width - w);
            int y0 = Math.Clamp(y - halo, 0, source.Height - h);
            for (int j = 0; j < h; j++)
            for (int i = 0; i < w; i++)
            {
                var color = input.Read(x0 + i, y0 + j).Straight;
                for (int c = 0; c < 3; c++) tensor[c * w * h + j * w + i] = color[c];
            }
            var (planes, ow, oh) = runTile == null ? ModelRunner.RunImage(Model, tensor, w, h, token) :
                (runTile(tensor, w, h, token), w * 4, h * 4);
            if (ow != w * 4 || oh != h * 4 || planes.Length != 3 * ow * oh)
                throw new InvalidDataException("Unexpected Siax output dimensions.");
            int factor = 4 / scale;
            for (int j = 0; j < Math.Min(tile, source.Height - y) * scale; j++)
            for (int i = 0; i < Math.Min(tile, source.Width - x) * scale; i++)
            {
                int px = x * scale + i, py = y * scale + j;
                int index = ((y - y0) * 4 + j * factor) * ow + (x - x0) * 4 + i * factor;
                float Channel(int c)
                {
                    int k = index + c * ow * oh;
                    float value = factor == 1 ? planes[k] : (planes[k] + planes[k + 1] + planes[k + ow] + planes[k + ow + 1]) * .25f;
                    if (!float.IsFinite(value)) throw new InvalidDataException("Siax returned invalid colors.");
                    return Math.Clamp(value, 0, 1);
                }
                output.Write(px, py, new PixelValue(Channel(0), Channel(1), Channel(2), output.Read(px, py).A).Premultiplied);
            }
            progress?.Report(++done / (double)total);
        }
        Pixels.Invalidate(result);
        return Pixels.ConvertWorking(result, depth, Pixels.ProfileOf(source));
    }
}
