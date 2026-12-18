using System.Diagnostics;
using System.Text.Json;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Vision;

/// <summary>Serial, cancellable calls to the on-device model runtime.</summary>
public static class LocalSelectionRuntime
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Dictionary<string, (long Length, DateTime Updated)> verified = new();
    private static Process? worker;
    private static (string Python, string Script, bool Gpu)? workerSettings;
    private static string? device;
    public static string? MattingDevice => Volatile.Read(ref device);
    private static bool IsAvailable => Python != null && File.Exists(Script);
    public static bool CanSelect => IsAvailable && LocalSelectionModels.MagicTouch.IsInstalled;
    public static bool CanMatte => IsAvailable && LocalSelectionModels.Matting.IsInstalled;

    public static string InstallDirectory => Path.Combine(Path.GetDirectoryName(OnnxModels.Directory) ?? OnnxModels.Directory, "selection-runtime");
    private static string Script => Path.Combine(AppContext.BaseDirectory, "scripts", "selection", "worker.py");
    private static string? Python
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("COMPOSA_SELECTION_PYTHON");
            if (!string.IsNullOrEmpty(configured)) return File.Exists(configured) ? configured : null;
            var executable = OperatingSystem.IsWindows() ? Path.Combine("Scripts", "python.exe") : Path.Combine("bin", "python");
            var installed = Path.Combine(InstallDirectory, executable);
            return File.Exists(installed) && File.Exists(Path.Combine(InstallDirectory, ".composa-selection-ready")) ? installed : null;
        }
    }

    public static async Task InstallAsync(CancellationToken cancellation)
    {
        var script = Path.Combine(Path.GetDirectoryName(Script)!, "setup.py");
        if (!File.Exists(script)) throw new InvalidOperationException("The local selection setup is missing from this build.");
        var existing = Environment.GetEnvironmentVariable("COMPOSA_SELECTION_PYTHON");
        var start = new ProcessStartInfo(!string.IsNullOrEmpty(existing) ? existing : OperatingSystem.IsWindows() ? "py" : "python3.12")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true
        };
        if (string.IsNullOrEmpty(existing) && OperatingSystem.IsWindows()) start.ArgumentList.Add("-3.12");
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(InstallDirectory);
        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InvalidOperationException("Install Python 3.12 with its launcher, then retry the selection runtime setup.", error);
        }
        using var stop = cancellation.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        var errors = process.StandardError.ReadToEndAsync(cancellation);
        var output = process.StandardOutput.ReadToEndAsync(cancellation);
        await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
        var detail = await errors.ConfigureAwait(false);
        Trace.WriteLine(await output.ConfigureAwait(false));
        if (process.ExitCode != 0)
        {
            Trace.WriteLine(detail);
            throw new InvalidOperationException(OperatingSystem.IsLinux()
                ? "Local selection setup failed. Check Python 3.12, the system EGL and OpenGL libraries, and the package downloads."
                : "The local selection runtime setup failed. Check Python 3.12 and the package downloads, then retry.");
        }
    }

    internal static SKBitmap Segment(SKBitmap source, SKPointI? point, SKRectI? box, CancellationToken cancellation)
    {
        var scale = Math.Min(1.0, 1200.0 / Math.Max(source.Width, source.Height));
        var width = Math.Max(1, (int)Math.Round(source.Width * scale));
        var height = Math.Max(1, (int)Math.Round(source.Height * scale));
        using var input = width == source.Width && height == source.Height ? null : Pixels.NewColor(width, height);
        if (input != null)
        {
            using var canvas = new SKCanvas(input);
            using var display = Pixels.IsSrgb8(source) ? null : Pixels.DisplayCopy(source);
            canvas.DrawImage(Pixels.ImageOf(display ?? source), SKRect.Create(width, height), new SKSamplingOptions(SKFilterMode.Linear));
        }
        float[] prompt = point is { } p ? [(float)p.X / source.Width, (float)p.Y / source.Height] :
            box is { } b ? [(float)b.Left / source.Width, (float)b.Top / source.Height,
                (float)b.Right / source.Width, (float)b.Bottom / source.Height] : [.5f, .5f];
        using var reduced = Run(input ?? source, LocalSelectionModels.MagicTouch, "select", prompt, cancellation);
        if (input == null) return Pixels.Clone(reduced);
        var result = Pixels.NewMask(source.Width, source.Height);
        using (var canvas = new SKCanvas(result))
            canvas.DrawImage(Pixels.ImageOf(reduced), SKRect.Create(result.Width, result.Height), new SKSamplingOptions(SKFilterMode.Nearest));
        return result;
    }

    internal static SKBitmap Matte(SKBitmap image, CancellationToken cancellation) =>
        Run(image, LocalSelectionModels.Matting, "matte", null, cancellation);

    private static SKBitmap Run(SKBitmap image, OnnxModel model, string operation, float[]? prompt, CancellationToken cancellation)
    {
        Gate.Wait(cancellation);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var python = Python ?? throw new InvalidOperationException("Install the local selection runtime in AI Settings.");
            if (!File.Exists(Script)) throw new InvalidOperationException("The local selection worker is missing from this build.");
            Verify(model);
            var settings = (python, Script, ModelRunner.PreferGpu);
            if (worker == null || worker.HasExited || workerSettings != settings)
            {
                Stop();
                var start = new ProcessStartInfo(python)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                start.ArgumentList.Add("-u");
                start.ArgumentList.Add(Script);
                start.ArgumentList.Add(settings.Item3 ? "gpu" : "cpu");
                start.Environment["HF_HUB_OFFLINE"] = "1";
                start.Environment["TRANSFORMERS_OFFLINE"] = "1";
                start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
                worker = Process.Start(start) ?? throw new InvalidOperationException("Could not start the local selection runtime.");
                worker.ErrorDataReceived += (_, entry) => { if (entry.Data != null) Trace.WriteLine(entry.Data); };
                worker.BeginErrorReadLine();
                workerSettings = settings;
            }
            using var display = Pixels.IsSrgb8(image) ? null : Pixels.DisplayCopy(image);
            using var encoded = Pixels.ImageOf(display ?? image).Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new InvalidOperationException("Could not prepare the image for selection.");
            var request = JsonSerializer.Serialize(new { operation, prompt, model = model.Path, rgb = Convert.ToBase64String(encoded.AsSpan()) });
            worker.StandardInput.WriteLineAsync(request.AsMemory(), cancellation).GetAwaiter().GetResult();
            worker.StandardInput.FlushAsync(cancellation).GetAwaiter().GetResult();
            var line = worker.StandardOutput.ReadLineAsync(cancellation).AsTask().GetAwaiter().GetResult()
                ?? throw new InvalidOperationException("The selection runtime closed before completing the request.");
            using var response = JsonDocument.Parse(line);
            var payload = response.RootElement;
            if (payload.TryGetProperty("error", out var error))
                throw new InvalidOperationException(error.GetString());
            var alpha = payload.GetProperty("alpha").GetBytesFromBase64();
            if (alpha.Length != checked(image.Width * image.Height))
                throw new InvalidDataException("The local model returned an unexpected alpha grid.");
            if (operation == "matte") Volatile.Write(ref device, payload.GetProperty("device").GetString());
            var result = Pixels.NewMask(image.Width, image.Height);
            var pixels = result.GetPixelSpan();
            for (var y = 0; y < result.Height; y++)
                alpha.AsSpan(y * result.Width, result.Width).CopyTo(pixels.Slice(y * result.RowBytes, result.Width));
            Pixels.Invalidate(result);
            return result;
        }
        catch
        {
            Stop();
            throw;
        }
        finally { Gate.Release(); }
    }

    private static void Verify(OnnxModel model)
    {
        var file = new FileInfo(model.Path);
        if (!file.Exists || file.Length != model.Bytes)
            throw new InvalidOperationException($"Install {model.Name} in AI Settings → Models.");
        var stamp = (file.Length, file.LastWriteTimeUtc);
        if (verified.TryGetValue(file.FullName, out var last) && last == stamp) return;
        if (!model.Verify()) throw new InvalidDataException($"{model.Name} failed its checksum. Reinstall the model in AI Settings.");
        verified[file.FullName] = stamp;
    }

    private static void Stop()
    {
        var process = worker;
        worker = null;
        workerSettings = null;
        Volatile.Write(ref device, null);
        if (process == null) return;
        using (process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.StandardInput.Close();
                    if (!process.WaitForExit(200)) process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException) { }
            catch (IOException) { }
        }
    }

    public static void Shutdown()
    {
        Gate.Wait();
        try { Stop(); }
        finally { Gate.Release(); }
    }
}
