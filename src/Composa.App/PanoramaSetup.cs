using System.Text.Json;
using Composa.Vision;

namespace Composa.App;

internal static class PanoramaSetup
{
    private static readonly Lazy<PanoramaRuntime?> detected = new(DetectDesktop);

    internal static PanoramaRuntime Runtime(Settings settings)
    {
        var environment = PanoramaRuntime.FromEnvironment();
        return new(Pick(settings.PanoramaPythonPath, environment.Python, detected.Value?.Python),
            Pick(settings.PanoramaComfyRoot, environment.ComfyRoot, detected.Value?.ComfyRoot));
    }

    private static string? Pick(string? preference, string? environment, string? detectedPath) =>
        !string.IsNullOrWhiteSpace(preference) ? preference.Trim() : environment ?? detectedPath;

    private static PanoramaRuntime? DetectDesktop()
    {
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Comfy Desktop", "installations.json");
        try
        {
            if (!File.Exists(file)) return null;
            using var list = JsonDocument.Parse(File.ReadAllText(file));
            if (list.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var entry in list.RootElement.EnumerateArray())
            {
                var install = Text(entry, "installPath");
                if (install == null) continue;
                var root = File.Exists(Path.Combine(install, "main.py")) ? install : Path.Combine(install, "ComfyUI");
                var baseDir = Text(entry, "adoptedBaseDir") ?? install;
                var python = Text(entry, "adoptedPythonPath");
                if (!File.Exists(python))
                    python = Path.Combine(baseDir, ".venv", OperatingSystem.IsWindows() ? "Scripts" : "bin",
                        OperatingSystem.IsWindows() ? "python.exe" : "python");
                var runtime = new PanoramaRuntime(python, root);
                if (runtime.IsAvailable) return runtime;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // A portable or manually installed runtime can be entered in Settings.
        }
        return null;

        static string? Text(JsonElement item, string key) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
