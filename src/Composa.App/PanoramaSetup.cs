using System.Text.Json;
using Composa.Vision;

namespace Composa.App;

internal static class PanoramaSetup
{
    private static readonly Lazy<PanoramaRuntime?> detected = new(() => DetectDesktop(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Comfy Desktop", "installations.json")));

    internal static PanoramaRuntime Runtime(Settings settings)
    {
        var local = LocalGeometryRuntime.Find(AppPaths.Cache, settings.UseSelectionGpu);
        var oldModels = detected.Value?.GeometryModelDirectories() ?? [];
        if (!string.IsNullOrWhiteSpace(settings.PanoramaComfyRoot))
        {
            var root = ComfyRoot(settings.PanoramaComfyRoot.Trim().Trim('"'));
            oldModels = oldModels.Concat(new PanoramaRuntime(null, root).GeometryModelDirectories());
        }
        return new(null, null, LocalPython: local.Python, Gpu: local.Gpu)
        {
            ComputeDevice = local.Device,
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

    private static string ComfyRoot(string path) => File.Exists(Path.Combine(path, "main.py")) ? path : Path.Combine(path, "ComfyUI");

    private static string? FindPython(string? root, string? modelBase)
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
