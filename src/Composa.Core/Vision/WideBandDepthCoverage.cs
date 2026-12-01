using System.Diagnostics;
using System.Runtime.InteropServices;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Vision;

/// <summary>Runs the bundled experimental RGB continuation after the native depth analysis.</summary>
internal static class WideBandDepthCoverage
{
    private const int WorkingEdge = 2560;
    private static readonly string Bundle = Path.Combine(AppContext.BaseDirectory, "depth-processing");
    private static readonly string Worker = Path.Combine(Bundle, "desktop_depth.py");
    public static bool Enabled => File.Exists(Worker);

    internal static double Scale(int width, int height) => Math.Min(1, (double)WorkingEdge / Math.Max(width, height));

    internal static SceneDepthCoverage Build(SKBitmap source, MoGeMap map, float near, float far,
        SKRectI? subjectBounds, CancellationToken cancellation)
    {
        if (!Enabled) return SceneDepthCoverage.Build(source, map, near, far, cancellation);
        var scale = Scale(source.Width, source.Height);
        var width = Math.Max(1, (int)Math.Round(source.Width * scale));
        var height = Math.Max(1, (int)Math.Round(source.Height * scale));
        using var display = Pixels.DisplayCopy(source);
        using var working = Pixels.NewColor(width, height);
        using (var canvas = new SKCanvas(working))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawImage(Pixels.ImageOf(display), SKRect.Create(width, height), new SKSamplingOptions(SKFilterMode.Linear));
            canvas.Flush();
        }
        var baseline = SceneDepthCoverage.Build(working, map, near, far, cancellation);
        using var proposal = Propose(working, subjectBounds, scale, cancellation);
        using var marks = DesktopDepthTrimap.Build(working, proposal, cancellation);
        using var alpha = TrimapMatting.Refine(working, proposal, radius: 0, marks: marks, cancellation: cancellation);

        var job = Directory.CreateTempSubdirectory("ComposaDepth-").FullName;
        try
        {
            WriteInputs(job, working, alpha, baseline, map, near, far, cancellation);
            RunWorker(job, cancellation).GetAwaiter().GetResult();
            using var result = File.OpenRead(Path.Combine(job, "refined.dcov"));
            var coverage = SceneDepthCoverage.Read(result, result.Length);
            if (!coverage.IsCurrent || coverage.Width != width || coverage.Height != height)
                throw new InvalidDataException("Wide-band processing returned the wrong coverage grid.");
            return coverage;
        }
        finally
        {
            try { Directory.Delete(job, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Trace.TraceWarning("Could not clear the experimental depth working directory: {0}", error.Message); }
        }
    }

    private static SKBitmap Propose(SKBitmap image, SKRectI? bounds, double scale, CancellationToken cancellation)
    {
        if (bounds is { } b)
        {
            var box = new SKRectI((int)Math.Floor(b.Left * scale), (int)Math.Floor(b.Top * scale),
                (int)Math.Ceiling(b.Right * scale), (int)Math.Ceiling(b.Bottom * scale));
            box = SKRectI.Intersect(box, image.Info.Rect);
            if (box.Width >= 2 && box.Height >= 2)
            {
                var model = PromptModels.EfficientSamTi;
                var embedding = PromptSegmentation.Encode(image, model, cancellation);
                return PromptSegmentation.Decode(embedding, model, image.Width, image.Height, null, box, cancellation);
            }
        }
        return SubjectMatting.Matte(image, SubjectModels.U2NetP, cancellation);
    }

    private static void WriteInputs(string job, SKBitmap rgb, SKBitmap alpha, SceneDepthCoverage coverage,
        MoGeMap map, float near, float far, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using (var image = SKImage.FromBitmap(rgb))
        using (var png = image.Encode(SKEncodedImageFormat.Png, 100))
        using (var output = File.Create(Path.Combine(job, "original.png"))) png.SaveTo(output);
        using (var output = File.Create(Path.Combine(job, "depth16.dcov"))) coverage.Write(output);
        using (var output = File.Create(Path.Combine(job, "alpha.raw")))
        {
            var row = new byte[alpha.Width];
            for (var y = 0; y < alpha.Height; y++)
            {
                cancellation.ThrowIfCancellationRequested();
                Marshal.Copy(alpha.GetPixels() + y * alpha.RowBytes, row, 0, row.Length);
                output.Write(row);
            }
        }
        using var depth = new BinaryWriter(File.Create(Path.Combine(job, "shared.map")));
        depth.Write(map.Width);
        depth.Write(map.Height);
        depth.Write(map.Focal);
        depth.Write(near);
        depth.Write(far);
        depth.Write(MemoryMarshal.AsBytes(map.Depth.AsSpan()));
    }

    private static async Task RunWorker(string job, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Path.Combine(Bundle, "python.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            WorkingDirectory = job,
        };
        foreach (var argument in new[] { "-I", "-B", Worker, job }) start.ArgumentList.Add(argument);
        start.Environment["COMPOSA_LAB_SIGNED_SKY"] = "1";
        using var worker = Process.Start(start) ?? throw new IOException("Could not start the wide-band worker.");
        var diagnostic = worker.StandardError.ReadToEndAsync();
        try { await worker.WaitForExitAsync(cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!worker.HasExited)
            {
                try { worker.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (worker.HasExited) { }
                await worker.WaitForExitAsync().ConfigureAwait(false);
            }
            throw;
        }
        var error = await diagnostic.ConfigureAwait(false);
        if (worker.ExitCode != 0) throw new IOException($"Wide-band worker exited with code {worker.ExitCode}: {error.Trim()}");
    }
}
