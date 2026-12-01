using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Composa.ColorManagement;
using Composa.Filters;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

var root = Path.GetFullPath(args[1]);
var scenarios = JsonSerializer.Deserialize<Scenario[]>(File.ReadAllText(Path.Combine(root, "cases.json")))!;
var mode = args[0];
ModelRunner.PreferGpu = false;
var json = new JsonSerializerOptions { WriteIndented = true };
var analyzer = mode == "depth" ? new MoGeDepth(Environment.GetEnvironmentVariable("RGB_LAB_MAP_CACHE") ?? Path.Combine(root, "map-cache")) : null;
foreach (var c in scenarios)
{
    if (args.Length == 3 && c.Id != args[2]) continue;
    var sourceFile = Path.Combine(root, "inputs", c.File);
    using var source = ImageFiles.Load(sourceFile);
    var directory = Directory.CreateDirectory(Path.Combine(root, "results", c.Id)).FullName;
    using var display = Pixels.DisplayCopy(source);
    if (mode == "mask-box" && c.Box is { Length: 4 } box)
    {
        using var selected = RgbMask("box", () =>
        {
            var model = PromptModels.EfficientSamTi;
            var embedding = PromptSegmentation.Encode(display, model);
            return PromptSegmentation.Decode(embedding, model, display.Width, display.Height, null,
                new SKRectI(box[0], box[1], box[2], box[3]));
        });
        continue;
    }
    if (mode == "mask-box") continue;
    if (mode == "mask")
    {
        ImageFiles.Save(display, Path.Combine(directory, "original.png"), ExportFormat.Png);
        using var coarse = RgbMask("auto", () => SubjectMatting.Matte(display, SubjectModels.U2NetP));
        using var click = RgbMask("click", () =>
        {
            var model = PromptModels.EfficientSamTi;
            var embedding = PromptSegmentation.Encode(display, model);
            return PromptSegmentation.Decode(embedding, model, display.Width, display.Height,
                new SKPoint(c.Point[0], c.Point[1]), null);
        });
        continue;
    }

    if (mode == "depth")
    {
        var clock = Stopwatch.StartNew();
        var runs = analyzer!.InferenceCount;
        var map = c.Synthetic ? ReadTruthGeometry(c.Id, source.Width, source.Height)
            : await analyzer.Analyze(source, CancellationToken.None);
        var inferenceMs = clock.Elapsed.TotalMilliseconds;
        var (near, far) = SceneDepthEffect.DepthBounds(map);
        WriteMap(Path.Combine(directory, "shared.map"), map, near, far);
        var mapHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, "shared.map"))));
        clock.Restart();
        var basis = SceneDepthCoverage.Build(source, map, near, far, CancellationToken.None);
        var buildMs = clock.Elapsed.TotalMilliseconds;
        WriteCoverage(Path.Combine(directory, "depth16.dcov"), basis);
        var ms = Render(directory, "depth16", source, map, basis);
        File.WriteAllText(Path.Combine(directory, "depth.json"), JsonSerializer.Serialize(new
        {
            c.Id, source.Width, source.Height, mapWidth = map.Width, mapHeight = map.Height, map.Focal, near, far,
            mapHash, inferenceMs, coverageMs = buildMs, renderMs = ms, inferences = analyzer.InferenceCount - runs,
            backend = c.Synthetic ? "known geometry, area-reduced" : "ONNX Runtime CPU (Composa)",
            bits = source.BytesPerPixel * 8, valid = map.Depth.Count(v => v > 0), workingSet = Process.GetCurrentProcess().PeakWorkingSet64
        }, json));
        continue;
    }

    if (mode != "candidate" && mode != "moderate") throw new InvalidOperationException("Unknown mode");
    if (mode == "moderate" && c.Synthetic) continue;
    var exactMap = ReadMap(Path.Combine(directory, "shared.map"));
    var timings = new Dictionary<string, double[]>();
    var coverageFiles = Directory.GetFiles(directory, "rgb-*.dcov").Order();
    var renderFiles = mode == "moderate" ? coverageFiles.Prepend(Path.Combine(directory, "depth16.dcov")) : coverageFiles;
    foreach (var file in renderFiles)
    {
        using var stream = File.OpenRead(file);
        var candidate = SceneDepthCoverage.Read(stream, stream.Length);
        timings[Path.GetFileNameWithoutExtension(file)] = Render(directory, Path.GetFileNameWithoutExtension(file),
            source, exactMap, candidate, mode == "moderate");
    }
    File.WriteAllText(Path.Combine(directory, mode == "moderate" ? "core-moderate.json" : "core-candidate.json"), JsonSerializer.Serialize(timings,json));

    SKBitmap RgbMask(string name, Func<SKBitmap> propose)
    {
        var timer = Stopwatch.StartNew();
        using var initial = propose();
        var initialMs = timer.Elapsed.TotalMilliseconds;
        using var binary = Pixels.NewMask(initial.Width, initial.Height);
        var original = ReadMask(initial);
        var bin = new byte[original.Length];
        for (var i = 0; i < bin.Length; i++) bin[i] = original[i] >= 128 ? (byte)255 : (byte)0;
        for (var y = 0; y < binary.Height; y++)
            Marshal.Copy(bin, y * binary.Width, binary.GetPixels() + y * binary.RowBytes, binary.Width);
        Pixels.Invalidate(binary);
        var radius = Math.Clamp((int)Math.Round(Math.Max(source.Width, source.Height) * .009), 6, 26);
        timer.Restart();
        var refined = TrimapMatting.Refine(display, binary, radius);
        var refineMs = timer.Elapsed.TotalMilliseconds;
        WriteMask(directory, name + "-proposal", initial);
        WriteMask(directory, name + "-alpha", refined);
        File.WriteAllText(Path.Combine(directory, name + "-timing.json"), JsonSerializer.Serialize(new
        {
            c.Id, mask = name, initialMs, refineMs, radius, c.Point, c.Box, WorkingSetMiB = Process.GetCurrentProcess().PeakWorkingSet64 / (1024.0*1024)
        }, json));
        Console.WriteLine($"{c.Id} {name} {initialMs:F0} + {refineMs:F0} ms");
        return refined;
    }
}

MoGeMap ReadTruthGeometry(string id, int w, int h)
{
    // Calibrated analytic control, deliberately coarse and with a modest
    // transition strip. The alpha is evaluation data and is not a model input.
    var packed = File.ReadAllBytes(Path.Combine(root, "inputs", id + ".truth-depth"));
    using var stream = new MemoryStream(packed);
    using var reader = new BinaryReader(stream);
    var mw = reader.ReadInt32(); var mh = reader.ReadInt32();
    var values = new float[mw * mh];
    stream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
    return new(mw, mh, .9f * mw, values, new float[values.Length * 3]);
}

static void WriteCoverage(string path, SceneDepthCoverage coverage)
{
    using var stream = File.Create(path);
    coverage.Write(stream);
}
static void WriteMap(string path, MoGeMap map, float near, float far)
{
    using var stream = File.Create(path);
    using var output = new BinaryWriter(stream);
    output.Write(map.Width); output.Write(map.Height); output.Write(map.Focal); output.Write(near); output.Write(far);
    output.BaseStream.Write(MemoryMarshal.AsBytes(map.Depth.AsSpan()));
    output.BaseStream.Write(MemoryMarshal.AsBytes(map.Normal.AsSpan()));
}
static MoGeMap ReadMap(string file)
{
    using var stream = File.OpenRead(file);
    using var input = new BinaryReader(stream);
    var w = input.ReadInt32(); var h = input.ReadInt32(); var focal = input.ReadSingle();
    input.ReadSingle(); input.ReadSingle();
    var depth = new float[w*h]; var normals = new float[depth.Length*3];
    stream.ReadExactly(MemoryMarshal.AsBytes(depth.AsSpan()));
    stream.ReadExactly(MemoryMarshal.AsBytes(normals.AsSpan()));
    return new(w,h,focal,depth,normals);
}
static byte[] ReadMask(SKBitmap mask)
{
    var bytes = new byte[mask.Width * mask.Height];
    for (var y = 0; y < mask.Height; y++)
        Marshal.Copy(mask.GetPixels() + y * mask.RowBytes, bytes, y * mask.Width, mask.Width);
    return bytes;
}
static void WriteMask(string folder, string name, SKBitmap mask)
{
    var pixels = ReadMask(mask);
    File.WriteAllBytes(Path.Combine(folder, name + ".raw"), pixels);
    using var display = Pixels.NewColor(mask.Width, mask.Height);
    display.Pixels = pixels.Select(a => new SKColor(a,a,a)).ToArray();
    ImageFiles.Save(display, Path.Combine(folder, name + ".png"), ExportFormat.Png);
}
static double[] Render(string folder, string variant, SKBitmap source, MoGeMap map, SceneDepthCoverage coverage, bool moderate = false)
{
    var elapsed = new List<double>();
    foreach (var mode in moderate ? [SceneDepthKind.Fog] : new[] { SceneDepthKind.Fog, SceneDepthKind.RangeMask })
    {
        var doc = new Document(source.Width, source.Height) { Profile = Pixels.ProfileOf(source) };
        var controls = mode == SceneDepthKind.Fog
            ? moderate ? new SceneDepthControls { FogStart = .12, Density = 1.05, FogColor = 0xffc6d5e7 }
                : new SceneDepthControls { FogStart = .08, Density = 4.9, FogColor = 0xffb5c9df }
            : new SceneDepthControls { Near = .105, Far = .80, Feather = .032 };
        var layer = new Layer
        {
            Name = mode.ToString(), Kind = LayerKind.Adjustment,
            Adjustment = mode == SceneDepthKind.RangeMask ? new ExposureAdjustment { Exposure = 1.3 } : null,
            SceneDepth = SceneDepthEffect.Capture(mode, controls, map, null, source.Width, source.Height, source.Width,
                source.Height, 0, SKMatrix.Identity) with { Coverage = coverage }
        };
        doc.Layers.Add(Layer.Raster("Input",source));
        doc.Layers.Add(layer);
        var clock = Stopwatch.StartNew();
        using var full = DocumentRenderer.Flatten(doc);
        elapsed.Add(clock.Elapsed.TotalMilliseconds);
        using var output = Pixels.DisplayCopy(full);
        var tag = moderate ? "moderate" : mode == SceneDepthKind.Fog ? "fog" : "range";
        ImageFiles.Save(output, Path.Combine(folder,$"{variant}-{tag}.png"),ExportFormat.Png);
    }
    return elapsed.ToArray();
}

record Scenario(string Id, string File, int[] Point, bool Synthetic, int[]? Box = null);
