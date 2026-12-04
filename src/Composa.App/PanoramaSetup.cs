using System.Text.Json;
using Composa.Vision;

namespace Composa.App;

internal static class PanoramaSetup
{
    private static readonly Lazy<PanoramaRuntime?> detected = new(() => DetectDesktop(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Comfy Desktop", "installations.json")));

    internal static PanoramaRuntime Runtime(Settings settings)
    {
        var environment = PanoramaRuntime.FromEnvironment();
        var configuredRoot = PathSetting(settings.PanoramaComfyRoot) ?? environment.ComfyRoot;
        var desktop = detected.Value;
        var root = configuredRoot == null ? desktop?.ComfyRoot : ComfyRoot(configuredRoot);
        var sameInstallation = configuredRoot == null || root == desktop?.ComfyRoot;
        var modelBase = sameInstallation ? desktop?.ModelBase : null;
        var python = PathSetting(settings.PanoramaPythonPath) ?? environment.Python ??
            (sameInstallation ? desktop?.Python : null) ?? FindPython(root, modelBase);
        return new(python, root, modelBase);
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

    private static string? PathSetting(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().Trim('"');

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
        MoGeAvailability.WeightsMissing => model == MoGeVersion.MoGe3
            ? "Download MoGe-3 in Settings → Models → Built-in models."
            : "Download MoGe-2 in Settings → Models → Built-in models.",
        MoGeAvailability.RuntimeMissing => "Set the ComfyUI folder and its Python executable in Settings → Models → Built-in models.",
        MoGeAvailability.RuntimeIncompatible => "This ComfyUI installation cannot load MoGe-3. Update ComfyUI or select a newer installation.",
        _ => "MoGe-2 needs an available ONNX Runtime."
    };
}
