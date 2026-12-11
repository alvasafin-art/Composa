using System.Text.Json;
using Composa.App.AI;
using Composa.Vision;

namespace Composa.App;

internal static class PanoramaSetup
{
    private static readonly Lazy<PanoramaRuntime?> detected = new(() => DetectDesktop(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Comfy Desktop", "installations.json")));

    internal static GeometryBackend[] OnnxBackends() => LocalGeometryRuntime.SupportsBackend(GeometryBackend.OnnxDirectMl)
        ? [GeometryBackend.Cpu, GeometryBackend.OnnxDirectMl]
        : !OperatingSystem.IsWindows() && ModelRunner.HasHardwareProvider
            ? [GeometryBackend.Cpu, GeometryBackend.OnnxGpu] : [GeometryBackend.Cpu];

    internal static GeometryBackend OnnxBackend(Settings settings) =>
        !settings.UseSelectionGpu ? GeometryBackend.Cpu :
        settings.OnnxGeometryBackend is { } backend && OnnxBackends().Contains(backend) ? backend :
        OperatingSystem.IsWindows() ? (LocalGeometryRuntime.PrefersDirectMl ? GeometryBackend.OnnxDirectMl : GeometryBackend.Cpu) :
        OnnxBackends().Last();

    internal static bool UseOnnxGpu(Settings settings) => OnnxBackend(settings) != GeometryBackend.Cpu;

    internal static GeometryBackend[] TorchBackends() =>
        [GeometryBackend.Cpu, .. LocalGeometryRuntime.NativeBackends.Where(LocalGeometryRuntime.SupportsBackend)];

    internal static bool HasVulkan(Settings settings) =>
        OperatingSystem.IsWindows() && VulkanRunner(settings) != null;

    private static string? VulkanRunner(Settings settings) => MoGeVulkanInstallation.FindInstalled(AiStorage.Root) ??
        (File.Exists(settings.MoGe3VulkanRunner) ? settings.MoGe3VulkanRunner : null);

    internal static GeometryBackend[] DepthBackends(Settings settings, MoGeVersion model) =>
        model == MoGeVersion.MoGe3 && HasVulkan(settings)
            ? [.. TorchBackends(), GeometryBackend.Vulkan] : TorchBackends();

    internal static GeometryBackend ChooseTorchBackend(GeometryBackend? saved, IReadOnlyList<GeometryBackend> choices,
        bool preferGpu, Func<GeometryBackend, bool> installed)
    {
        if (!preferGpu) return GeometryBackend.Cpu;
        if (saved is { } selected && choices.Contains(selected)) return selected;
        return choices.FirstOrDefault(backend =>
            backend is GeometryBackend.Cuda or GeometryBackend.Xpu or GeometryBackend.Rocm && installed(backend), GeometryBackend.Cpu);
    }

    internal static PanoramaRuntime? DetectedDesktop => detected.Value;

    private static bool HasTorch(Settings settings, GeometryBackend backend) => LocalPython.FindOrManaged(settings, backend) != null;

    internal static GeometryBackend DepthBackend(Settings settings, MoGeVersion model) =>
        ChooseTorchBackend(settings.MoGe3Backend, DepthBackends(settings, model), settings.UseSelectionGpu, backend => HasTorch(settings, backend));

    internal static GeometryBackend LightBackend(Settings settings) =>
        ChooseTorchBackend(settings.MarigoldBackend, TorchBackends(), settings.UseSelectionGpu,
            backend => LocalPython.Find(settings, backend, marigold: true) != null ||
                LocalGeometryRuntime.FindInstalled(AiStorage.Root, backend) != null);

    internal static string? LightPython(Settings settings) => LocalPython.Find(settings, LightBackend(settings), marigold: true);

    internal static PanoramaRuntime Runtime(Settings settings, MoGeVersion? model = null)
    {
        var selection = model ?? settings.DepthModel;
        var backend = DepthBackend(settings, MoGeDepth.RequiresGeometryRuntime(selection) ? selection : MoGeVersion.MoGe3);
        var vulkan = backend == GeometryBackend.Vulkan;
        var python = LocalPython.FindOrManaged(settings, vulkan ? GeometryBackend.Cpu : backend);
        var oldModels = detected.Value?.GeometryModelDirectories() ?? [];
        try
        {
            var address = ComfyServerAddress.Parse(settings.ComfyServerUrl).ToString();
            if (LocalComfyInstallation.For(settings, address) is { } selected)
                oldModels = oldModels.Prepend(Path.Combine(selected.Models, "geometry_estimation"));
        }
        catch (FormatException) { }
        if (!string.IsNullOrWhiteSpace(settings.PanoramaComfyRoot))
        {
            var root = ComfyRoot(settings.PanoramaComfyRoot.Trim().Trim('"'));
            oldModels = oldModels.Concat(new PanoramaRuntime(null, root).GeometryModelDirectories());
        }
        return new(null, null, LocalPython: python, Gpu: backend != GeometryBackend.Cpu)
        {
            ComputeDevice = LocalGeometryRuntime.DeviceKey(backend),
            VulkanRunner = vulkan ? VulkanRunner(settings) : null,
            VulkanCache = vulkan ? Path.Combine(AiStorage.Root, "geometry-runtime", "vulkan-weights") : null,
            LegacyModelDirectories = oldModels.Distinct().ToArray()
        };
    }

    internal static PanoramaRuntime? DetectDesktop(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            using var list = JsonDocument.Parse(File.ReadAllText(file));
            if (list.RootElement.ValueKind != JsonValueKind.Array) return null;
            PanoramaRuntime? compatible = null;
            foreach (var entry in list.RootElement.EnumerateArray())
            {
                var install = Text(entry, "installPath");
                if (install == null) continue;
                var root = ComfyRoot(install);
                var baseDir = Text(entry, "adoptedBaseDir") ?? install;
                var explicitPython = Text(entry, "adoptedPythonPath");
                var python = File.Exists(explicitPython) ? explicitPython : FindPython(root, baseDir);
                var runtime = new PanoramaRuntime(python, root, baseDir);
                if (runtime.SupportsMoGe3) return runtime;
                if (runtime.IsAvailable) compatible ??= runtime;
            }
            return compatible;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }

        static string? Text(JsonElement item, string key) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    internal static string ComfyRoot(string path) => File.Exists(Path.Combine(path, "main.py")) ? path : Path.Combine(path, "ComfyUI");

    internal static string? FindPython(string? root, string? modelBase)
    {
        var binary = OperatingSystem.IsWindows() ? Path.Combine("Scripts", "python.exe") : Path.Combine("bin", "python");
        var parent = root == null ? null : Path.GetDirectoryName(root);
        foreach (var directory in new[] { modelBase, root, parent }.OfType<string>().Distinct())
        {
            var virtualEnv = Path.Combine(directory, ".venv", binary);
            if (File.Exists(virtualEnv)) return virtualEnv;
            if (!OperatingSystem.IsWindows()) continue;
            foreach (var portable in new[] { "python_embeded", "python_embedded" })
            {
                var executable = Path.Combine(directory, portable, "python.exe");
                if (File.Exists(executable)) return executable;
            }
        }
        return null;
    }

    internal static string? DepthProblem(MoGeVersion model, MoGeAvailability availability) => availability switch
    {
        MoGeAvailability.Ready => null,
        MoGeAvailability.WeightsMissing => model switch
        {
            MoGeVersion.MoGe3Int8Wide => "Download MoGe-3 INT8 Wide in Settings → Operations → Built-in Composa operations.",
            MoGeVersion.MoGe3 => "Download MoGe-3 in Settings → Operations → Built-in Composa operations.",
            _ => "Download MoGe-2 in Settings → Operations → Built-in Composa operations."
        },
        MoGeAvailability.RuntimeMissing => "Install the local geometry runtime in Settings → Operations → Built-in Composa operations.",
        MoGeAvailability.RuntimeIncompatible => "MoGe-3 is unavailable on this platform.",
        _ => "MoGe-2 needs an available ONNX Runtime."
    };
}
