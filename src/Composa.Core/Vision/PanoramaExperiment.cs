using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Vision;

public sealed record PanoramaRuntime(string? Python, string? ComfyRoot, string? ModelBase = null, string? LocalPython = null, bool Gpu = false)
{
    public IReadOnlyList<string> LegacyModelDirectories { get; init; } = [];
    public string ComputeDevice { get; init; } = "cpu";
    public string? VulkanRunner { get; init; }
    public string? VulkanCache { get; init; }
    public bool IsStandalone => File.Exists(LocalPython) && File.Exists(LocalGeometryRuntime.Bridge);
    public bool IsAvailable => IsStandalone || File.Exists(Python) && Directory.Exists(ComfyRoot) &&
        File.Exists(Path.Combine(ComfyRoot!, "comfy_api", "latest", "__init__.py"));

    public bool SupportsMoGe3 => IsStandalone || IsAvailable &&
        File.Exists(Path.Combine(ComfyRoot!, "comfy", "ldm", "moge", "model.py")) &&
        File.Exists(Path.Combine(ComfyRoot!, "comfy_extras", "nodes_moge.py"));

    public IEnumerable<string> GeometryModelDirectories()
    {
        foreach (var directory in LegacyModelDirectories) yield return directory;
        var parent = ComfyRoot == null ? null : Path.GetDirectoryName(ComfyRoot);
        if (ComfyRoot != null) yield return Path.Combine(ComfyRoot, "models", "geometry_estimation");
        if (parent != null) yield return Path.Combine(parent, "models", "geometry_estimation");
        if (ModelBase != null)
        {
            yield return Path.Combine(ModelBase, "models", "geometry_estimation");
            yield return Path.Combine(ModelBase, "ComfyUI-Shared", "models", "geometry_estimation");
        }
    }

    public static PanoramaRuntime FromEnvironment() => new(
        Environment.GetEnvironmentVariable("COMPOSA_EXPERIMENT_PYTHON"),
        Environment.GetEnvironmentVariable("COMPOSA_EXPERIMENT_COMFY_ROOT"));
}

public sealed class PanoramaRuntimeException(string userMessage, string details) : InvalidOperationException(userMessage)
{
    public string Details { get; } = details;
    public override string ToString() => base.ToString() + Environment.NewLine + Details;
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
    private static readonly Dictionary<string, (string Path, long Length, DateTime Modified)> verifiedWeights = [];

    public static bool DepthEnabled => !string.IsNullOrWhiteSpace(WeightOverride);

    public static string? FindWeights(PanoramaRuntime runtime, MoGeVersion version = MoGeVersion.MoGe3)
    {
        var model = MoGeDepth.MoGe3Model(version);
        if (version == MoGeVersion.MoGe3Int8Wide) return model.IsInstalled ? model.Path : null;
        if (DepthEnabled) return model.HasExpectedSize(WeightOverride!) ? WeightOverride : null;
        if (model.IsInstalled) return model.Path;
        return runtime.GeometryModelDirectories().Select(directory => Path.Combine(directory, model.File))
            .FirstOrDefault(model.HasExpectedSize);
    }

    public static bool HasVerifiedWeights(PanoramaRuntime runtime)
    {
        try { VerifyWeights(runtime, CancellationToken.None); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PanoramaRuntimeException)
        {
            return false;
        }
    }

    public static SKBitmap Shoot(SKBitmap original, MoGeMap depth, SceneCameraSettings settings, CancellationToken cancellation, PanoramaRuntime? runtime = null)
    {
        if (!settings.Subject.IsIdentity || !settings.Background.IsIdentity)
            throw new InvalidOperationException("Panorama Studio requires one camera for the whole scene.");
        var local = runtime ?? PanoramaRuntime.FromEnvironment();
        var useMoGe3 = !local.IsStandalone && depth.ModelSha256 == ModelSha256 && FindWeights(local) != null;
        var weights = useMoGe3 ? VerifyWeights(local, cancellation) : null;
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
        Run(arguments, local.ComputeDevice == "vulkan" ? local with { ComputeDevice = "cpu" } : local, cancellation);
        return SKBitmap.Decode(destination) ?? throw new InvalidDataException("Panorama Studio returned an invalid frame.");
    }

    internal static MoGeMap Analyze(int width, int height, byte[] input, string weights, PanoramaRuntime runtime,
        CancellationToken cancellation, MoGeVersion version = MoGeVersion.MoGe3)
    {
        var wide = version == MoGeVersion.MoGe3Int8Wide;
        if (wide && !runtime.IsStandalone)
            throw new PanoramaRuntimeException("Install the local geometry runtime in Settings → Operations → Built-in Composa operations.",
                "MoGe-3 INT8 Wide requires the Composa geometry bridge.");
        using var job = new Job();
        var source = job.PathFor("source.rgb");
        var destination = job.PathFor("depth.bin");
        File.WriteAllBytes(source, input);
        var arguments = new List<string> { "depth", source, destination, weights };
        if (wide) arguments.Add("--wide-int8");
        if (runtime.ComputeDevice == "vulkan")
        {
            if (wide || !File.Exists(runtime.VulkanRunner) || runtime.VulkanCache == null)
                throw new PanoramaRuntimeException("Choose a compatible Vulkan runner in Settings → Performance.",
                    "Vulkan runner unavailable for the requested MoGe-3 model.");
            arguments.AddRange(["--vulkan-runner", runtime.VulkanRunner!, "--vulkan-cache", runtime.VulkanCache]);
        }
        if (runtime.IsStandalone && runtime.ComputeDevice == "directml")
        {
            // This backend can stall in a driver call without raising a Python exception.
            // The bridge is isolated so we can cancel it, join it, then retry on CPU.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            try { Run(arguments, runtime, deadline.Token); }
            catch (Exception error) when (!cancellation.IsCancellationRequested &&
                (error is OperationCanceledException || error is PanoramaRuntimeException))
            {
                Trace.TraceWarning("MoGe-3 DirectML inference failed or timed out. Retrying on CPU: {0}", error.Message);
                Run(arguments, runtime with { Gpu = false, ComputeDevice = "cpu" }, cancellation);
            }
        }
        else Run(arguments, runtime, cancellation);
        return ReadDepth(destination, width, height);
    }

    internal static string VerifyWeights(PanoramaRuntime runtime, CancellationToken cancellation,
        MoGeVersion version = MoGeVersion.MoGe3)
    {
        var model = MoGeDepth.MoGe3Model(version);
        var path = FindWeights(runtime, version);
        if (path == null)
            throw new FileNotFoundException(version == MoGeVersion.MoGe3Int8Wide
                ? "Download MoGe-3 INT8 Wide in Settings → Operations → Built-in Composa operations."
                : "Download MoGe-3 in Settings → Operations → Built-in Composa operations.", path);
        var file = new FileInfo(path);
        var identity = (file.FullName, file.Length, file.LastWriteTimeUtc);
        lock (weightLock)
        {
            cancellation.ThrowIfCancellationRequested();
            if (verifiedWeights.TryGetValue(model.Sha256, out var verified) && verified == identity) return file.FullName;
            using var stream = file.OpenRead();
            var hash = SHA256.HashDataAsync(stream, cancellation).AsTask().GetAwaiter().GetResult();
            if (Convert.ToHexStringLower(hash) != model.Sha256)
                throw new PanoramaRuntimeException("The MoGe-3 weights failed verification. Reinstall them in Settings → Operations → Built-in Composa operations.", file.FullName);
            verifiedWeights[model.Sha256] = identity;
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
        var standalone = runtime.IsStandalone;
        if (!runtime.IsAvailable || !standalone && !File.Exists(Bridge))
            throw new PanoramaRuntimeException("Install the local geometry runtime in Settings → Operations → Built-in Composa operations.", "No local geometry runtime was found.");
        var launch = standalone
            ? LocalGeometryRuntime.Launch(runtime.LocalPython!,
                new[] { LocalGeometryRuntime.Bridge, "--device", runtime.ComputeDevice }.Concat(arguments))
            : LocalGeometryRuntime.Launch(runtime.Python!, new[] { Bridge, runtime.ComfyRoot! }.Concat(arguments));
        using var process = StartBridge();

        Process StartBridge()
        {
            try { return Process.Start(launch) ?? throw new InvalidOperationException("No Python process was started."); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                throw new PanoramaRuntimeException("Composa could not start the local geometry runtime.", error.Message);
            }
        }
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
        var diagnostics = error.GetAwaiter().GetResult().Trim();
        var standardOutput = output.GetAwaiter().GetResult().Trim();
        if (standalone && standardOutput.Length > 0) Trace.WriteLine(standardOutput);
        if (standalone && process.ExitCode == 0 && diagnostics.Length > 0) Trace.TraceWarning(diagnostics);
        if (process.ExitCode != 0)
            throw new PanoramaRuntimeException(process.ExitCode switch
            {
                20 => "The configured Python is missing ComfyUI dependencies. Use the Python executable that starts ComfyUI.",
                21 => "This ComfyUI installation cannot load MoGe-3. Update ComfyUI or select a newer installation.",
                22 => "The model ran out of memory. Close other jobs or switch to CPU in Settings → Performance.",
                23 => "The selected GPU is unavailable. Check the graphics driver or switch to CPU in Settings → Performance.",
                _ when standalone => "The local depth or camera process failed.",
                _ => "The local depth or camera process failed. Check the ComfyUI runtime in Settings."
            }, diagnostics.Length == 0 ? standardOutput : diagnostics);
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
