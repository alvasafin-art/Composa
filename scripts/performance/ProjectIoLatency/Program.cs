using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

if (args.Length < 3) throw new ArgumentException("probe|run|encode|read|inspect input-folder output-folder");
var fixtures = Path.GetFullPath(args[1]); var output = Path.GetFullPath(args[2]); Directory.CreateDirectory(output);
var rows = new List<object>();
if (args[0] == "probe")
{
    var document = ProjectFile.Load(Path.Combine(fixtures, "photo.cmps"));
    var source = document.AllLayers().First(l => l.Pixels != null).Pixels!;
    string? reference = null;
    foreach (var level in new[] { -1, 1, 3, 6 })
    for (var repeat = 0; repeat < 2; repeat++)
    {
        using var pixmap = source.PeekPixels();
        var start = Stopwatch.GetTimestamp();
        using var data = (level == -1 ? source.Encode(SKEncodedImageFormat.Png, 90) : pixmap.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.AllFilters, level))) ?? throw new IOException("PNG encode failed");
        var encodeMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        using var stream = data.AsStream(); start = Stopwatch.GetTimestamp();
        using var loaded = ImageFiles.Load(stream, "probe.png", preserveProfile: true);
        var decodeMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var hash = Hash(loaded); reference ??= hash; Require(hash == reference, "Decoded PNG samples changed");
        rows.Add(new { level, repeat, encodeMs, decodeMs, bytes = data.Size, bitDepth = data.AsSpan()[24], hash, type = loaded.ColorType.ToString() });
        File.WriteAllText(Path.Combine(output, "probe.json"), JsonSerializer.Serialize(rows, Json()));
    }
}
else if (args[0] == "encode")
{
    var document = ProjectFile.Load(Path.Combine(fixtures, "photo.cmps"));
    using var process = Process.GetCurrentProcess();
    for (var i = 0; i < 4; i++)
    {
        process.Refresh(); var cpu = process.TotalProcessorTime;
        var start = Stopwatch.GetTimestamp();
        using var sink = new DiscardStream(); ProjectFile.Write(document.Clone(), sink);
        var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        process.Refresh(); var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        rows.Add(new { iteration = i, ms, cpuMs, bytes = sink.Bytes, workingSet = process.WorkingSet64 });
        File.WriteAllText(Path.Combine(output, "encode.json"), JsonSerializer.Serialize(rows, Json()));
    }
}
else if (args[0] == "read")
{
    using var process = Process.GetCurrentProcess(); process.Refresh(); var cpu = process.TotalProcessorTime;
#if CANVAS_PERFORMANCE
    CanvasPerformanceTrace.Reset();
#endif
    var start = Stopwatch.GetTimestamp(); var document = ProjectFile.Load(Path.Combine(fixtures, "photo.cmps"));
    var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    process.Refresh(); var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
    rows.Add(new { ms, cpuMs, state = State(document), workingSet = process.WorkingSet64,
#if CANVAS_PERFORMANCE
        trace = CanvasPerformanceTrace.Snapshot(),
#endif
        source = fixtures });
    File.WriteAllText(Path.Combine(output, "read.json"), JsonSerializer.Serialize(rows, Json()));
}else if (args[0] == "inspect")
{
    foreach (var name in new[] { "rgb8", "mask", "photo" })
    {
        var document = ProjectFile.Load(Path.Combine(fixtures, name + ".cmps"));
        rows.Add(new { name, state = State(document) });
        new EditorSession(document).ReleaseClosedResources([]);
    }
    File.WriteAllText(Path.Combine(output, "inspect.json"), JsonSerializer.Serialize(rows, Json()));
}
else
{
    foreach (var name in (Environment.GetEnvironmentVariable("COMPOSA_IO_CASE") is { } only ? new[] { only } : new[] { "rgb8", "mask", "photo" }))
    {
        var start = Stopwatch.GetTimestamp();
        var document = name == "photo" ? ProjectFile.Load(Path.Combine(fixtures, "photo.cmps")) : Scene(name == "mask");
        var initialLoadMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var source = State(document);
        var session = new EditorSession(document);
        var path = Path.Combine(output, name + ".cmps");
        for (var i = 0; i < 4; i++)
        {
            if (i == 3)
            {
                var layer = document.AllLayers().First(l => l.Pixels != null && l.FilterSource == null && l.SmartObject == null && l.Shape == null && l.Text == null);
                var changed = Pixels.Clone(layer.Pixels!); var pixels = new PixelBuffer(changed);
                for (var y = 20; y < 28; y++) for (var x = 20; x < 28; x++) pixels.Write(x, y, new(.1f, .3f, .6f, .75f));
                Pixels.Invalidate(changed); session.Apply("Local edit", () => layer.Pixels = changed);
            }
            var expected = State(document);
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.Reset();
#endif
            var allocation = GC.GetTotalAllocatedBytes(true); start = Stopwatch.GetTimestamp();
            ProjectFile.Save(document.Clone(), path);
            var saveMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var allocated = GC.GetTotalAllocatedBytes(false) - allocation;
#if CANVAS_PERFORMANCE
            var saveTrace = CanvasPerformanceTrace.Snapshot(); CanvasPerformanceTrace.Reset();
#endif
            start = Stopwatch.GetTimestamp(); var loaded = ProjectFile.Load(path);
            var loadMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
#if CANVAS_PERFORMANCE
            var loadTrace = CanvasPerformanceTrace.Snapshot();
#endif
            var actual = State(loaded);
            using var zip = ZipFile.OpenRead(path);
            using var manifest = zip.GetEntry("manifest.json")!.Open();
            var manifestHash = Convert.ToHexString(SHA256.HashData(manifest));
            rows.Add(new { name, iteration = i, phase = i == 0 ? "first" : i == 3 ? "edited" : "repeat", initialLoadMs, saveMs, loadMs,
                allocated, fileBytes = new FileInfo(path).Length, source, expected, actual, manifestHash,
#if CANVAS_PERFORMANCE
                saveTrace, loadTrace,
#endif
                workingSet = Process.GetCurrentProcess().WorkingSet64 });
            File.WriteAllText(Path.Combine(output, "results.json"), JsonSerializer.Serialize(rows, Json()));
            new EditorSession(loaded).ReleaseClosedResources([]);
        }
        session.Undo(); Require(JsonSerializer.Serialize(State(session.Document)) == JsonSerializer.Serialize(source), "Undo changed immutable original");
        session.Redo();
        session.ReleaseClosedResources([]);
    }
}

static Document Scene(bool mask)
{
    var depth = mask ? ColorDepth.Sixteen : ColorDepth.Eight;
    var profile = mask ? RgbProfile.DisplayP3 : RgbProfile.Srgb;
    var document = new Document(2048, 1536) { Depth = depth, Profile = profile };
    var pixels = Pixels.NewWorkingColor(2048, 1536, depth, profile);
    using (var canvas = new SKCanvas(pixels))
    using (var shader = SKShader.CreateLinearGradient(new(0, 0), new(2048, 1536), [new SKColor(20, 70, 190, 91), new SKColor(220, 110, 30, 233)], null, SKShaderTileMode.Clamp))
    using (var paint = new SKPaint { Shader = shader }) canvas.DrawRect(9, 13, 2020, 1500, paint);
    var layer = new Layer { Kind = LayerKind.Raster, Name = "Pixels", Pixels = pixels, Transform = LayerTransform.Identity(2048, 1536), Id = Guid.Parse(mask ? "22222222-2222-2222-2222-222222222222" : "11111111-1111-1111-1111-111111111111") };
    if (mask)
    {
        layer.Mask = Pixels.NewMask(2048, 1536);
        var bytes = layer.Mask.GetPixelSpan(); for (var y = 0; y < 1536; y++) for (var x = 0; x < 2048; x++) bytes[y * layer.Mask.RowBytes + x] = (byte)((x / 9 + y / 7) & 255);
    }
    document.InsertAboveActive(layer); return document;
}
static object State(Document document) => new { document.Width, document.Height, depth = document.Depth.ToString(), profile = Convert.ToHexString(SHA256.HashData(document.Profile.IccBytes())),
    planes = document.AllLayers().Select(l => new { l.Id, l.Name, pixels = l.Pixels == null ? null : Hash(l.Pixels), mask = l.Mask == null ? null : Hash(l.Mask),
        type = l.Pixels?.ColorType.ToString(), profile = l.Pixels == null ? null : Convert.ToHexString(SHA256.HashData(Pixels.ProfileOf(l.Pixels).IccBytes())) }).ToArray() };
static string Hash(SKBitmap bitmap) => Convert.ToHexString(SHA256.HashData(bitmap.GetPixelSpan()));
static JsonSerializerOptions Json() => new() { WriteIndented = true };
static void Require(bool valid, string message) { if (!valid) throw new InvalidOperationException(message); }

sealed class DiscardStream : Stream
{
    public long Bytes { get; private set; }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => Bytes;
    public override long Position { get => Bytes; set => throw new NotSupportedException(); }
    public override void Write(byte[] buffer, int offset, int count) => Bytes += count;
    public override void Write(ReadOnlySpan<byte> buffer) => Bytes += buffer.Length;
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
