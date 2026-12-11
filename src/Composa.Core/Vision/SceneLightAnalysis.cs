using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Composa.Rendering;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace Composa.Vision;

public static class SceneLightAnalysis
{
    public const int AnalysisEdge = 960;
    private static readonly SemaphoreSlim Serial = new(1);

    public static bool UsesModel(MoGeMap map, SceneLightNormalModel model) => map.ModelSha256 == Fingerprint(model);

    internal static string Fingerprint(SceneLightNormalModel model) => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes("scene-light-v1:" + RelativeLightDepth.Hash + ":" + SceneLightModels.Normal(model).Sha256)));

    public static string? Problem(SceneLightNormalModel model, string cache, bool preferGpu, GeometryBackend? backend = null, string? externalPython = null)
    {
        if (!ModelRunner.IsAvailable) return "Scene Light needs an available ONNX Runtime.";
        if (SceneLightModels.Files(model).Any(file => !file.IsInstalled))
            return "Download the selected Scene Light model in Settings → Operations → Built-in Composa operations.";
        return model != SceneLightNormalModel.Metric3D && !MarigoldNormals.IsInstalled(cache, preferGpu, backend, externalPython)
            ? "Install the Marigold runtime in Settings → Operations → Built-in Composa operations." : null;
    }

    internal static async Task<MoGeMap> Analyze(SKBitmap photo, MoGeSourceStamp stamp, SceneLightNormalModel model,
        string cache, bool preferGpu, CancellationToken cancellation, GeometryBackend? backend = null,
        bool? preferOnnxGpu = null, string? externalPython = null)
    {
        await Serial.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            using var input = PrepareInput(photo);
            var depth = await Task.Run(() => RelativeLightDepth.Analyze(input, cancellation, preferOnnxGpu), cancellation).ConfigureAwait(false);
            var normal = model == SceneLightNormalModel.Metric3D
                ? await Task.Run(() => MetricNormals(input, cancellation, preferOnnxGpu), cancellation).ConfigureAwait(false)
                : await MarigoldNormals.Analyze(input, model, cache, preferGpu, cancellation, backend, externalPython).ConfigureAwait(false);
            Normalize(normal);
            return new MoGeMap(input.Width, input.Height, Math.Max(input.Width, input.Height) / (2 * MathF.Tan(MathF.PI / 6)), depth, normal)
            {
                ModelSha256 = Fingerprint(model), SourceSha256 = stamp.Sha256, SourceWitness = stamp.Witness
            };
        }
        finally { Serial.Release(); }
    }

    private static SKBitmap PrepareInput(SKBitmap original)
    {
        var scale = Math.Min(1d, AnalysisEdge / (double)Math.Max(original.Width, original.Height));
        var width = Math.Max(1, (int)Math.Round(original.Width * scale));
        var height = Math.Max(1, (int)Math.Round(original.Height * scale));
        var photo = Pixels.NewColor(width, height);
        using var canvas = new SKCanvas(photo);
        canvas.Clear(SKColors.White);
        using var srgb = Pixels.IsSrgb8(original) ? null : Pixels.DisplayCopy(original);
        canvas.DrawImage(Pixels.ImageOf(srgb ?? original), SKRect.Create(width, height), new SKSamplingOptions(SKCubicResampler.Mitchell));
        canvas.Flush();
        return photo;
    }

    private static float[] MetricNormals(SKBitmap image, CancellationToken cancellation, bool? preferGpu)
    {
        const int width = 1064, height = 616, plane = width * height;
        var scale = Math.Min(width / (double)image.Width, height / (double)image.Height);
        var w = Math.Max(1, (int)(image.Width * scale));
        var h = Math.Max(1, (int)(image.Height * scale));
        var left = (width - w) / 2;
        var top = (height - h) / 2;
        using var input = Pixels.NewColor(width, height);
        using (var canvas = new SKCanvas(input))
        {
            canvas.Clear(new SKColor(124, 116, 104));
            canvas.DrawImage(Pixels.ImageOf(image), SKRect.Create(left, top, w, h), new SKSamplingOptions(SKFilterMode.Linear));
            canvas.Flush();
        }
        var rgb = new PixelBuffer(input);
        var chw = new float[3 * plane];
        for (var y = 0; y < height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                var pixel = rgb.Read(x, y);
                var i = y * width + x;
                chw[i] = pixel.R * 255;
                chw[i + plane] = pixel.G * 255;
                chw[i + 2 * plane] = pixel.B * 255;
            }
        }
        var output = ModelRunner.RunTensors(SceneLightModels.Metric,
            [NamedOnnxValue.CreateFromTensor("pixel_values", new DenseTensor<float>(chw, [1, 3, height, width]))],
            ["predicted_normal"], cancellation, preferGpu)[0];
        if (!output.Dimensions.SequenceEqual([1, 3, height, width]) || output.Data.Length != chw.Length)
            throw new InvalidDataException("Metric3Dv2 returned a normal map with the wrong dimensions.");
        var normal = new float[image.Width * image.Height * 3];
        for (var y = 0; y < image.Height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            var sy = Math.Clamp((y + .5f) * h / image.Height - .5f, 0, h - 1);
            for (var x = 0; x < image.Width; x++)
            {
                var sx = Math.Clamp((x + .5f) * w / image.Width - .5f, 0, w - 1);
                var x0 = (int)sx + left;
                var y0 = (int)sy + top;
                var dx = sx - (int)sx;
                var dy = sy - (int)sy;
                var nextX = Math.Min(x0 + 1, left + w - 1);
                var nextY = Math.Min(y0 + 1, top + h - 1);
                for (var channel = 0; channel < 3; channel++)
                {
                    var field = channel * plane;
                    var a = Lerp(output.Data[field + y0 * width + x0], output.Data[field + y0 * width + nextX], dx);
                    var b = Lerp(output.Data[field + nextY * width + x0], output.Data[field + nextY * width + nextX], dx);
                    normal[(y * image.Width + x) * 3 + channel] = Lerp(a, b, dy);
                }
            }
        }
        return normal;
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static void Normalize(float[] normals)
    {
        for (var i = 0; i < normals.Length; i += 3)
        {
            var n = new Vector3(normals[i], normals[i + 1], normals[i + 2]);
            var length = n.Length();
            if (!float.IsFinite(length)) throw new InvalidDataException("The model returned non-finite normals.");
            if (length > 1e-5f) n /= length;
            // Match the comparison viewer's normal texture representation.
            normals[i] = Encode(n.X);
            normals[i + 1] = Encode(n.Y);
            normals[i + 2] = Encode(n.Z);
        }
        static float Encode(float value) => MathF.Round(Math.Clamp(value * .5f + .5f, 0, 1) * 255) / 127.5f - 1;
    }
}
