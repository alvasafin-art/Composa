using System.Diagnostics;
using System.Runtime.InteropServices;
using Composa.IO;
using SkiaSharp;

namespace Composa.Vision;

public static class MarigoldNormals
{
    private const string Version = "marigold-normals-1";
    private static readonly SemaphoreSlim Installer = new(1);
    private static string Bridge => Path.Combine(LocalGeometryRuntime.ScriptDirectory, "marigold", "normals.py");
    private static string Root(string cache) => Path.Combine(cache, "geometry-runtime", Version);
    public static bool IsInstalled(string cache, bool preferGpu, GeometryBackend? backend = null, string? externalPython = null) =>
        File.Exists(externalPython) || (LocalGeometryRuntime.FindMarigold(cache, preferGpu, backend).Python != null &&
            File.Exists(Path.Combine(Root(cache), "ready")));

    public static Task ProbePythonAsync(string python, GeometryBackend backend, CancellationToken cancellation) =>
        LocalGeometryRuntime.Check(LocalGeometryRuntime.Launch(python,
            [Bridge, "", "--device", LocalGeometryRuntime.DeviceKey(backend), "--probe"]), cancellation);

    public static async Task InstallAsync(string cache, bool preferGpu, CancellationToken cancellation,
        GeometryBackend? backend = null, IProgress<TransferProgress>? progress = null)
    {
        await Installer.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (IsInstalled(cache, preferGpu, backend)) return;
            var runtime = LocalGeometryRuntime.FindMarigold(cache, preferGpu, backend);
            if (runtime.Python == null)
            {
                if (backend is { } selected)
                    await LocalGeometryRuntime.InstallAsync(cache, selected, cancellation, progress).ConfigureAwait(false);
                else
                    await LocalGeometryRuntime.InstallAsync(cache, preferGpu && LocalGeometryRuntime.SupportsMarigoldGpu, cancellation, progress)
                        .ConfigureAwait(false);
                runtime = LocalGeometryRuntime.FindMarigold(cache, preferGpu, backend);
            }
            if (runtime.Python == null && preferGpu && backend == null)
            {
                await LocalGeometryRuntime.InstallAsync(cache, false, cancellation, progress).ConfigureAwait(false);
                runtime = LocalGeometryRuntime.FindMarigold(cache, false);
            }
            if (runtime.Python == null) throw new IOException("A compatible local PyTorch runtime is required for Marigold.");
            var root = Root(cache);
            var stage = root + "-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(stage);
            try
            {
                await LocalGeometryRuntime.InstallPackages(LocalGeometryRuntime.Launch(runtime.Python,
                    ["-m", "pip", "--isolated", "--disable-pip-version-check", "install", "--no-input", "--no-cache-dir",
                        "--only-binary=:all:", "--require-hashes", "--no-deps", "--index-url", "https://pypi.org/simple",
                        "--target", stage, "-r", Path.Combine(LocalGeometryRuntime.ScriptDirectory, "requirements-marigold.lock")]),
                    cancellation, progress).ConfigureAwait(false);
                progress?.Report(new("Checking the installed runtime…"));
                await LocalGeometryRuntime.Check(LocalGeometryRuntime.Launch(runtime.Python,
                    [Bridge, stage, "--probe"]), cancellation).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(stage, "ready"), Version, cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                if (!Directory.Exists(root)) Directory.Move(stage, root);
                else if (!IsInstalled(cache, preferGpu, backend)) throw new IOException("An incomplete Marigold runtime folder exists.");
            }
            finally { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
        }
        finally { Installer.Release(); }
    }

    internal static async Task<float[]> Analyze(SKBitmap image, SceneLightNormalModel model,
        string cache, bool preferGpu, CancellationToken cancellation, GeometryBackend? backend = null, string? externalPython = null)
    {
        var external = File.Exists(externalPython);
        var runtime = external ? (Python: externalPython, Device: LocalGeometryRuntime.DeviceKey(backend ?? GeometryBackend.Cpu)) :
            LocalGeometryRuntime.FindMarigold(cache, preferGpu, backend);
        if (!IsInstalled(cache, preferGpu, backend, externalPython) || runtime.Python == null)
            throw new IOException("Install the Marigold runtime in Settings → Operations → Built-in Composa operations.");
        var unet = SceneLightModels.Normal(model);
        foreach (var file in new[] { unet, SceneLightModels.Vae, SceneLightModels.Conditioning })
        {
            cancellation.ThrowIfCancellationRequested();
            if (!file.Verify()) throw new InvalidDataException($"{file.Name} is missing or damaged.");
        }
        var directory = Directory.CreateTempSubdirectory("composa-marigold-");
        try
        {
            var input = Path.Combine(directory.FullName, "source.png");
            var output = Path.Combine(directory.FullName, "normals.bin");
            using (var png = image.Encode(SKEncodedImageFormat.Png, 100))
            using (var stream = File.Create(input)) png.SaveTo(stream);
            var launch = LocalGeometryRuntime.Launch(runtime.Python,
                [Bridge, external ? "" : Root(cache), "--device", runtime.Device, "--bits", model == SceneLightNormalModel.MarigoldW4A16 ? "4" : "8",
                 "--weights", unet.Path, "--vae", SceneLightModels.Vae.Path, "--conditioning", SceneLightModels.Conditioning.Path,
                 "--input", input, "--output", output]);
            await LocalGeometryRuntime.Check(launch, cancellation).ConfigureAwait(false);
            var count = checked(image.Width * image.Height * 3);
            if (new FileInfo(output).Length != count * (long)sizeof(float))
                throw new InvalidDataException("Marigold returned a normal map with the wrong size.");
            var bytes = await File.ReadAllBytesAsync(output, cancellation).ConfigureAwait(false);
            return MemoryMarshal.Cast<byte, float>(bytes).ToArray();
        }
        finally { directory.Delete(recursive: true); }
    }
}
