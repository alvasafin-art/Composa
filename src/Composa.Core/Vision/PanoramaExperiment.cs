using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Vision;

public sealed record PanoramaRuntime(string? Python, string? ComfyRoot)
{
    public bool IsAvailable => File.Exists(Python) && Directory.Exists(ComfyRoot) &&
        File.Exists(Path.Combine(ComfyRoot!, "comfy_api", "latest", "__init__.py"));

    public static PanoramaRuntime FromEnvironment() => new(
        Environment.GetEnvironmentVariable("COMPOSA_EXPERIMENT_PYTHON"),
        Environment.GetEnvironmentVariable("COMPOSA_EXPERIMENT_COMFY_ROOT"));
}

public static class PanoramaExperiment
{
    public const string ModelSha256 = "52ad9a13037a28fd65003cae7df056c8f903f5aed2c3a5c802be0f5c74a6a7b8";
    public const string Prompt = "Change the camera angle from <image2> to <image1>.";
    private static string? Setting(string name) => Environment.GetEnvironmentVariable("COMPOSA_" + name);
    private static string? WeightOverride => Setting("MOGE3_WEIGHTS");
    private static string Bridge => Setting("EXPERIMENT_BRIDGE") ??
        Path.Combine(AppContext.BaseDirectory, "scripts", "panorama", "panorama-bridge.py");
    private static string Upstream => Setting("PANORAMA_ROOT") ?? Path.Combine(AppContext.BaseDirectory, "scripts", "panorama", "vendor");
    private static readonly object weightLock = new();
    private static (string Path, long Length, DateTime Modified)? verifiedWeights;

    public static bool DepthEnabled => !string.IsNullOrWhiteSpace(WeightOverride);

    public static SKBitmap Shoot(SKBitmap original, MoGeMap depth, SceneCameraSettings settings, CancellationToken cancellation, PanoramaRuntime? runtime = null)
    {
        if (!settings.Subject.IsIdentity || !settings.Background.IsIdentity)
            throw new InvalidOperationException("Panorama Studio requires one camera for the whole scene.");
        var useMoGe3 = depth.ModelSha256 == ModelSha256 && (DepthEnabled || MoGeDepth.MoGe3LocalModel.IsInstalled);
        var weights = useMoGe3 ? VerifyWeights(cancellation) : null;
        if (!Directory.Exists(Upstream)) throw new DirectoryNotFoundException("Set the Panorama Stickers checkout path.");
        var projection = new SceneCameraProjection(depth, original.Width, original.Height, settings.Scene);
        var (position, rotation) = projection.PhysicalCamera();
        using var job = new Job();
        var source = job.PathFor("original.png");
        var destination = job.PathFor("frame.png");
        var pose = job.PathFor("pose.json");
        using (var encoded = original.Encode(SKEncodedImageFormat.Png, 100))
        using (var stream = File.Create(source))
            encoded.SaveTo(stream);
        File.WriteAllText(pose, JsonSerializer.Serialize(new
        {
            position = new[] { position.X, position.Y, position.Z },
            rotation = new[] { rotation.X, rotation.Y, rotation.Z, rotation.W },
            fov = projection.Angle
        }));
        var arguments = new List<string> { "camera", source, destination, weights ?? "", Upstream, pose };
        if (weights == null)
        {
            var map = job.PathFor("geometry.bin");
            using (var stream = File.Create(map))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(depth.Width);
                writer.Write(depth.Height);
                writer.Write(depth.Focal);
                foreach (var number in depth.Depth) writer.Write(number);
            }
            arguments.AddRange(["--map", map]);
        }
        Run(arguments, runtime ?? PanoramaRuntime.FromEnvironment(), cancellation);
        return SKBitmap.Decode(destination) ?? throw new InvalidDataException("Panorama Studio returned an invalid frame.");
    }

    internal static MoGeMap Analyze(int width, int height, byte[] input, string weights, PanoramaRuntime runtime, CancellationToken cancellation)
    {
        using var job = new Job();
        var source = job.PathFor("source.rgb");
        var destination = job.PathFor("depth.bin");
        File.WriteAllBytes(source, input);
        Run(["depth", source, destination, weights], runtime, cancellation);
        return ReadDepth(destination, width, height);
    }

    internal static string VerifyWeights(CancellationToken cancellation)
    {
        var path = WeightOverride ?? MoGeDepth.MoGe3LocalModel.Path;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("Download MoGe-3 in Settings → Models → Built-in models.", path);
        var file = new FileInfo(path);
        var identity = (file.FullName, file.Length, file.LastWriteTimeUtc);
        lock (weightLock)
        {
            cancellation.ThrowIfCancellationRequested();
            if (verifiedWeights == identity) return file.FullName;
            using var stream = file.OpenRead();
            var hash = SHA256.HashDataAsync(stream, cancellation).AsTask().GetAwaiter().GetResult();
            if (Convert.ToHexStringLower(hash) != ModelSha256)
                throw new InvalidDataException("Expected the verified moge_3_vitl_fp16.safetensors checkpoint.");
            verifiedWeights = identity;
        }
        return file.FullName;
    }

    private static MoGeMap ReadDepth(string path, int width, int height)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        var area = checked(width * height);
        if (file.Length != sizeof(float) * (1L + 5L * area))
            throw new InvalidDataException("MoGe-3 returned an invalid map size.");
        var focal = reader.ReadSingle();
        var depth = Read(area);
        var normal = Read(area * 3);
        var validity = Read(area);
        if (!float.IsFinite(focal) || focal <= 0 || !depth.Any(z => z > 0))
            throw new InvalidDataException("MoGe-3 did not return calibrated geometry.");
        return new MoGeMap(width, height, focal, depth, normal) { Validity = validity };

        float[] Read(int count)
        {
            var values = new float[count];
            for (var i = 0; i < count; i++) values[i] = reader.ReadSingle();
            return values;
        }
    }

    private static void Run(IEnumerable<string> arguments, PanoramaRuntime runtime, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!runtime.IsAvailable || !File.Exists(Bridge))
            throw new InvalidOperationException("Set the ComfyUI folder and its Python executable in Settings → Models → Built-in models.");
        var launch = new ProcessStartInfo(runtime.Python!)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        launch.ArgumentList.Add(Bridge);
        launch.ArgumentList.Add(runtime.ComfyRoot!);
        foreach (var argument in arguments) launch.ArgumentList.Add(argument);
        launch.Environment["PYTHONUTF8"] = "1";
        launch.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        using var process = Process.Start(launch) ?? throw new InvalidOperationException("Cannot start the experimental bridge.");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        using var registration = cancellation.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        process.WaitForExit();
        cancellation.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(error.GetAwaiter().GetResult().Trim());
        output.GetAwaiter().GetResult();
    }

    private sealed class Job : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("composa-panorama-");
        public string PathFor(string name) => Path.Combine(directory.FullName, name);
        public void Dispose()
        {
            foreach (var path in directory.EnumerateFiles()) path.Delete();
            directory.Delete();
        }
    }
}
