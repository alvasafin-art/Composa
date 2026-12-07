using Composa.Rendering;
using Composa.Model;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Editing;

/// <summary>Small preview images for preparation of a local photo and its geometry.</summary>
public static class MockupPreparation
{
    public sealed record Material(byte[] BaseColor, byte[] Lighting, MockupLightMap? LightMap);
    public sealed record Geometry(byte[] Depth, byte[] Normals);
    private const int PreviewEdge = 160;
    public static OnnxModel IntrinsicsModel => MockupIntrinsics.Model;

    public static Material PrepareMaterial(SKBitmap photo, CancellationToken cancellation)
    {
        MockupIntrinsics.Maps? intrinsic = null;
        try { intrinsic = MockupIntrinsics.Analyze(photo, cancellation); }
        catch (Exception error) when (error is IOException or InvalidDataException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
        {
            System.Diagnostics.Trace.TraceWarning("CRefNet-E failed: {0}", error);
        }
        cancellation.ThrowIfCancellationRequested();
        using var lighting = new MockupIllumination(photo, intrinsic?.Light).LightingPreview();
        var width = intrinsic?.Width ?? lighting.Width;
        var height = intrinsic?.Height ?? lighting.Height;
        var scale = Math.Min(1, (double)PreviewEdge / Math.Max(width, height));
        var previewWidth = Math.Max(1, (int)Math.Round(width * scale));
        var previewHeight = Math.Max(1, (int)Math.Round(height * scale));
        var input = MoGeDepth.PrepareInput(photo, previewWidth, previewHeight).Pixels;
        var light = new PixelBuffer(lighting);
        return new(Encode(previewWidth, previewHeight, (x, y) =>
        {
            if (intrinsic == null)
            {
                var offset = (y * previewWidth + x) * 3;
                var gain = .62f / Math.Max(.22f, light.Read(x * lighting.Width / previewWidth, y * lighting.Height / previewHeight).R);
                return new(input[offset] / 255f * gain, input[offset + 1] / 255f * gain, input[offset + 2] / 255f * gain, 1);
            }
            var i = (y * height / previewHeight * width + x * width / previewWidth) * 3;
            float Display(int channel) => MathF.Pow(Math.Clamp(intrinsic.Color[i + channel], 0, 1), 1 / 2.2f);
            return new(Display(0), Display(1), Display(2), 1);
        }), Encode(previewWidth, previewHeight, (x, y) => light.Read(x * lighting.Width / previewWidth, y * lighting.Height / previewHeight)),
            intrinsic?.Light);
    }

    public static Geometry PrepareGeometry(MoGeMap map)
    {
        var scale = Math.Min(1, (double)PreviewEdge / Math.Max(map.Width, map.Height));
        var width = Math.Max(1, (int)Math.Round(map.Width * scale));
        var height = Math.Max(1, (int)Math.Round(map.Height * scale));
        var range = Enumerable.Range(0, width * height).Select(i => map.Depth[Index(i % width, i / width)])
            .Where(value => float.IsFinite(value) && value > 0).Order().ToArray();
        var near = range.Length > 0 ? range[range.Length / 50] : 0;
        var far = range.Length > 0 ? range[range.Length * 48 / 50] : 1;
        return new(Encode(width, height, (x, y) =>
        {
            var value = map.Depth[Index(x, y)];
            var gray = value > 0 && float.IsFinite(value)
                ? 1 - Math.Clamp((value - near) / Math.Max(1e-6f, far - near), 0, 1) : 0;
            return new(gray, gray, gray, 1);
        }), Encode(width, height, (x, y) =>
        {
            var i = Index(x, y) * 3;
            return new(EncodeNormal(i), EncodeNormal(i + 1), EncodeNormal(i + 2), 1);
        }));
        int Index(int x, int y) => y * map.Height / height * map.Width + x * map.Width / width;
        float EncodeNormal(int i) => float.IsFinite(map.Normal[i]) ? .5f + map.Normal[i] * .5f : .5f;
    }

    private static byte[] Encode(int width, int height, Func<int, int, PixelValue> read)
    {
        using var bitmap = Pixels.NewColor(width, height);
        var buffer = new PixelBuffer(bitmap);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            buffer.Write(x, y, read(x, y));
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
