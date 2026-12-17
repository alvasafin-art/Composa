using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Composa.Rendering;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace Composa.Vision;

public enum MoGeVersion { MoGe2, MoGe3, MoGe3Int8Wide }
public enum MoGeAvailability { Ready, WeightsMissing, RuntimeMissing, RuntimeIncompatible, OnnxUnavailable }

/// <summary>Local MoGe analysis and a content-addressed cache of calibrated maps.</summary>

public sealed class MoGeDepth(string cacheDirectory, Func<MoGeVersion>? selection = null, Func<PanoramaRuntime>? runtime = null, Func<bool>? preferOnnxGpu = null)
{
    public const string ModelSha256 = "24eacb5dc7a2c54c7bc98f7de085ffbed79ad006ea5b664c2c2cdc02ff3a52f0";
    internal const string LegacyModelSha256 = "7e52bc32741b33b8136342f776d7a71936f80464cb4b24c620411410fb35a086";
    internal const string WideModelSha256 = "3eeb74722598d9df1600631bce049010399dba96842de87a86fa77dd1d8fe37e";

    private const string WeightLicence = "CC BY-NC-SA 4.0 + Waymo terms";

    private sealed record DepthFile() : OnnxModel("moge2-vits-normal", "MoGe-2 ViT-S Normal", "moge2_vits_normal_official.onnx",
        ModelSha256, 140852051, WeightLicence, "Microsoft and the MoGe authors",
        "https://github.com/microsoft/MoGe/blob/main/docs/onnx.md",
        "https://huggingface.co/Ruicheng/moge-2-vits-normal-onnx/resolve/e50ffda41565591092adea54c6ac83d6212e1e23/model.onnx");

    private sealed record Depth3File() : OnnxModel("moge3-vitl-fp16", "MoGe-3 ViT-L FP16", "moge_3_vitl_fp16.safetensors",
        PanoramaExperiment.ModelSha256, 740652334, WeightLicence, "Microsoft and the MoGe authors; FP16 conversion by Comfy Org",
        "https://huggingface.co/Comfy-Org/MoGe/blob/b5b699ce71f3a4a69ac6ecf7795320ecda8494b2/geometry_estimation/moge_3_vitl_fp16.safetensors",
        "https://huggingface.co/Comfy-Org/MoGe/resolve/b5b699ce71f3a4a69ac6ecf7795320ecda8494b2/geometry_estimation/moge_3_vitl_fp16.safetensors");

    private sealed record Depth3WideFile() : OnnxModel("moge3-vitl-int8-wide", "MoGe-3 INT8 Wide", "moge3-wide-int8.safetensors",
        WideModelSha256, 373_221_394, WeightLicence, "Microsoft and the MoGe authors; INT8 export by Composa",
        "https://github.com/alvasafin-art/Composa/releases/tag/models-moge3-int8-wide-v1",
        "https://github.com/alvasafin-art/Composa/releases/download/models-moge3-int8-wide-v1/moge3-wide-int8.safetensors");

    private sealed record LegacyDepthFile() : OnnxModel("moge2-vits-normal-legacy", "MoGe-2 ViT-S Normal", "moge2_vits_normal.onnx",
        LegacyModelSha256, 140830436, WeightLicence, "Microsoft and the MoGe authors",
        "https://github.com/microsoft/MoGe/tree/74fbce054ebed49800de42d0ad0e83495065719a", "");

    public const int AnalysisEdge = 640;
    private const int Tokens = 1200;
    internal const int DetailedAnalysisEdge = 1024;
    private const int DetailedTokens = 2500;
    private const int Header = 0x3147444d;
    private const int DetailedHeader = 0x3247444d;
    private static readonly SemaphoreSlim serial = new(1);
    private static readonly string[] officialOutputs = ["points", "normal", "mask", "scale"];
    private static readonly string[] legacyOutputs = ["points", "normal", "mask", "metric_scale"];
    private int runs;
    private (string Key, MoGeMap Map)? last;

    public static OnnxModel LocalModel { get; } = new DepthFile();
    public static OnnxModel LegacyLocalModel { get; } = new LegacyDepthFile();
    public static OnnxModel MoGe3LocalModel { get; } = new Depth3File();
    public static OnnxModel MoGe3WideLocalModel { get; } = new Depth3WideFile();

    public static bool RequiresGeometryRuntime(MoGeVersion version) =>
        version is MoGeVersion.MoGe3 or MoGeVersion.MoGe3Int8Wide;

    internal static bool IsMoGe3Map(string hash) => hash is PanoramaExperiment.ModelSha256 or WideModelSha256;

    internal static OnnxModel MoGe3Model(MoGeVersion version) =>
        version == MoGeVersion.MoGe3Int8Wide ? MoGe3WideLocalModel : MoGe3LocalModel;
    public MoGeVersion SelectedVersion => selection?.Invoke() ??
        (PanoramaExperiment.DepthEnabled ? MoGeVersion.MoGe3 : MoGeVersion.MoGe2);

    public MoGeAvailability Availability
    {
        get
        {
            var version = SelectedVersion;
            if (!RequiresGeometryRuntime(version))
                return !LocalModel.IsInstalled && !LegacyLocalModel.IsInstalled ? MoGeAvailability.WeightsMissing :
                    ModelRunner.IsAvailable ? MoGeAvailability.Ready : MoGeAvailability.OnnxUnavailable;

            var local = ResolveRuntime();
            if (PanoramaExperiment.FindWeights(local, version) == null) return MoGeAvailability.WeightsMissing;
            if (version == MoGeVersion.MoGe3Int8Wide && !local.IsStandalone)
                return LocalGeometryRuntime.IsSupported ? MoGeAvailability.RuntimeMissing : MoGeAvailability.RuntimeIncompatible;
            if (!local.IsAvailable) return LocalGeometryRuntime.IsSupported ? MoGeAvailability.RuntimeMissing : MoGeAvailability.RuntimeIncompatible;
            return local.SupportsMoGe3 ? MoGeAvailability.Ready : MoGeAvailability.RuntimeIncompatible;
        }
    }

    public bool IsAvailable => Availability == MoGeAvailability.Ready;

    public bool UsesSelectedModel(MoGeMap map) => SelectedVersion switch
    {
        MoGeVersion.MoGe3 => map.ModelSha256 == PanoramaExperiment.ModelSha256,
        MoGeVersion.MoGe3Int8Wide => map.ModelSha256 == WideModelSha256,
        _ => map.ModelSha256 is ModelSha256 or LegacyModelSha256
    };

    private PanoramaRuntime ResolveRuntime() => runtime?.Invoke() ?? PanoramaRuntime.FromEnvironment();

    public int InferenceCount => Volatile.Read(ref runs);

    public Task<MoGeMap> Analyze(SKBitmap photo, CancellationToken cancellation) => Analyze(photo, cancellation, detailed: false);

    internal Task<MoGeMap> Analyze(SKBitmap photo, CancellationToken cancellation, bool detailed) =>
        Task.Run(() => Run(photo, detailed, cancellation), cancellation);

    internal static (int Width, int Height, byte[] Pixels) PrepareInput(SKBitmap photo, int edge = AnalysisEdge)
    {
        var scale = Math.Min(1, (double)edge / Math.Max(photo.Width, photo.Height));
        var w = Math.Clamp((int)Math.Round(photo.Width * scale), 32, edge);
        var h = Math.Clamp((int)Math.Round(photo.Height * scale), 32, edge);
        return PrepareInput(photo, w, h);
    }

    internal static (int Width, int Height, byte[] Pixels) PrepareInput(SKBitmap photo, int w, int h)
    {
        var area = checked(w * h);
        var color = new SKColor[area];
        using (var small = Pixels.NewColor(w, h))
        {
            using var canvas = new SKCanvas(small);
            canvas.Clear(SKColors.White);
            canvas.DrawImage(Pixels.ImageOf(photo), SKRect.Create(w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            canvas.Flush();
            var inputPixels = small.Pixels;
            Array.Copy(inputPixels, color, area);
        }
        var pixels = new byte[8 + area * 3];
        BinaryPrimitives.WriteInt32LittleEndian(pixels, w);
        BinaryPrimitives.WriteInt32LittleEndian(pixels.AsSpan(4), h);
        for (var i = 0; i < area; i++)
        {
            pixels[8 + i] = color[i].Red;
            pixels[8 + area + i] = color[i].Green;
            pixels[8 + area * 2 + i] = color[i].Blue;
        }
        return (w, h, pixels);
    }

    internal const int SourceSampleSide = 64;
    internal const int SourceSampleBytes = SourceSampleSide * SourceSampleSide * 3;

    internal static MoGeSourceStamp Stamp(SKBitmap photo)
    {
        var (width, height, pixels) = PrepareInput(photo);
        return Stamp(width, height, pixels);
    }

    private static MoGeSourceStamp Stamp(int width, int height, byte[] pixels)
    {
        var witness = new byte[SourceSampleBytes];
        for (var channel = 0; channel < 3; channel++)
        for (var y = 0; y < SourceSampleSide; y++)
        for (var x = 0; x < SourceSampleSide; x++)
        {
            var px = (2 * x + 1) * width / (2 * SourceSampleSide);
            var py = (2 * y + 1) * height / (2 * SourceSampleSide);
            witness[(channel * SourceSampleSide + y) * SourceSampleSide + x] = pixels[8 + channel * width * height + py * width + px];
        }
        return new(Convert.ToHexStringLower(SHA256.HashData(pixels)), witness);
    }

    private MoGeMap Run(SKBitmap photo, bool detailed, CancellationToken cancellation)
    {
        var (w, h, pixels) = PrepareInput(photo, detailed ? DetailedAnalysisEdge : AnalysisEdge);
        var input = Stamp(w, h, pixels);
        var stamp = detailed && Math.Max(w, h) > AnalysisEdge ? Stamp(photo) : input;
        var tokenBudget = detailed ? DetailedTokens : Tokens;
        var version = SelectedVersion;
        var useMoGe3 = RequiresGeometryRuntime(version);
        var model = useMoGe3 ? MoGe3Model(version) :
            LocalModel.IsInstalled || !LegacyLocalModel.IsInstalled ? LocalModel : LegacyLocalModel;
        var localRuntime = useMoGe3 ? ResolveRuntime() : null;
        var weights = localRuntime != null ? PanoramaExperiment.VerifyWeights(localRuntime, cancellation, version) : null;
        var modelSha = model.Sha256;
        var cacheValidity = detailed || useMoGe3;
        var key = modelSha[..16] + "-" + (version == MoGeVersion.MoGe3Int8Wide ? "2500-fused-v1-" : useMoGe3 ? (localRuntime!.ComputeDevice == "vulkan" ? "r9-fov-auto-r3-vulkan-" : localRuntime.IsStandalone ? "r9-fov-auto-r3-local-" : "r9-fov-auto-r3-") : detailed ? $"{tokenBudget}-" : "") + input.Sha256;
        var path = Path.Combine(cacheDirectory, key + ".moge");
        serial.Wait(cancellation);
        try
        {
            if (last is { } cached && cached.Key == key) return cached.Map;
            var map = Load(path, w, h, cacheValidity);
            if (map == null)
            {
                Interlocked.Increment(ref runs);
                map = useMoGe3 ? PanoramaExperiment.Analyze(w, h, pixels, weights!, localRuntime!, cancellation, version)
                    : RunOnnx(model, w, h, pixels, tokenBudget, cancellation, preferOnnxGpu?.Invoke());
                Save(path, map, cacheValidity, cancellation);
            }
            cancellation.ThrowIfCancellationRequested();
            map.ModelSha256 = modelSha;
            map.SourceSha256 = stamp.Sha256;
            map.SourceWitness = stamp.Witness;
            last = (key, map);
            return map;
        }
        finally { serial.Release(); }
    }

    private static MoGeMap RunOnnx(OnnxModel model, int w, int h, byte[] pixels, int tokenBudget,
        CancellationToken cancellation, bool? preferGpu)
    {
        var tensor = new DenseTensor<float>(pixels.AsSpan(8).ToArray().Select(value => value / 255f).ToArray(), [1, 3, h, w]);
        var tokens = new DenseTensor<long>(new long[] { tokenBudget }, []);
        NamedOnnxValue[] inputs = [NamedOnnxValue.CreateFromTensor("image", tensor),
            NamedOnnxValue.CreateFromTensor("num_tokens", tokens)];
        var raw = ModelRunner.RunTensors(model, inputs, model is DepthFile ? officialOutputs : legacyOutputs, cancellation, preferGpu);
        cancellation.ThrowIfCancellationRequested();
        return MoGeMap.Calibrate(w, h, raw[0].Data, raw[1].Data, raw[2].Data, raw[3].Data[0], cancellation);
    }

    private static MoGeMap? Load(string path, int width, int height, bool detailed)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var file = File.OpenRead(path);
            using var stream = new BrotliStream(file, CompressionMode.Decompress);
            using var reader = new BinaryReader(stream);
            if (reader.ReadInt32() != (detailed ? DetailedHeader : Header) || reader.ReadInt32() != width || reader.ReadInt32() != height) return null;
            var focal = reader.ReadSingle();
            if (!float.IsFinite(focal) || focal <= 0) return null;
            var depth = new float[width * height];
            var normal = new float[depth.Length * 3];
            for (var i = 0; i < depth.Length; i++) depth[i] = reader.ReadSingle();
            for (var i = 0; i < normal.Length; i++) normal[i] = reader.ReadSingle();
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            float[]? validity = detailed ? new float[depth.Length] : null;
            if (validity != null)
                for (var i = 0; i < validity.Length; i++) validity[i] = reader.ReadSingle();
            return new MoGeMap(width, height, focal, depth, normal) { Validity = validity };
        }
        catch (IOException) { return null; }
        catch (InvalidDataException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static void Save(string path, MoGeMap map, bool detailed, CancellationToken cancellation)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var directory = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = File.Create(temporary))
            using (var stream = new BrotliStream(file, CompressionLevel.Fastest))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(detailed ? DetailedHeader : Header);
                writer.Write(map.Width);
                writer.Write(map.Height);
                writer.Write(map.Focal);
                foreach (var value in map.Depth) writer.Write(value);
                foreach (var value in map.Normal) writer.Write(value);
                if (detailed)
                    foreach (var value in map.Validity!) writer.Write(value);
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
            long total = 0;
            foreach (var file in directory.EnumerateFiles("*.moge").OrderByDescending(file => file.LastWriteTimeUtc))
            {
                total += file.Length;
                if (total > 128 * 1024 * 1024) file.Delete();
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
