using System.Diagnostics;
using System.Text.Json;
using Composa.Vision;

namespace Composa.App.AI;

internal sealed record LocalComfyInstallation(string Root, string Models, string? Python)
{
    internal async Task<string> ModelFolderAsync(string category, CancellationToken token)
    {
        var fallback = Path.Combine(Models, category);
        if (Python == null || !AiStorage.Same(Models, Path.Combine(Root, "models")) ||
            !File.Exists(Path.Combine(Root, "extra_model_paths.yaml"))) return fallback;
        const string probe = """
            import json, os, sys
            sys.path.insert(0, sys.argv[1])
            import folder_paths
            from utils.extra_config import load_extra_path_config
            load_extra_path_config(os.path.join(sys.argv[1], 'extra_model_paths.yaml'))
            print(json.dumps(folder_paths.get_folder_paths(sys.argv[2])))
            """;
        var start = new ProcessStartInfo(Python)
        {
            WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        foreach (var arg in new[] { "-I", "-B", "-X", "utf8", "-c", probe, Root, category }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Could not read the ComfyUI model folders.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        if (process.ExitCode != 0) throw new IOException("Could not read the ComfyUI model folders. " + await errors.ConfigureAwait(false));
        var lines = (await output.ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return fallback;
        var paths = JsonSerializer.Deserialize<string[]>(lines[^1]);
        return paths?.FirstOrDefault(Path.IsPathFullyQualified) ?? fallback;
    }

    internal static LocalComfyInstallation? For(Settings settings, string endpoint)
    {
        if (!settings.ComfyLocalInstallations.TryGetValue(endpoint, out var path)) return null;
        return Resolve(path == "." ? ManagedComfy.Folder : path, settings.ComfyLocalLibraries.GetValueOrDefault(endpoint));
    }

    internal static LocalComfyInstallation? Resolve(string? path, string? library)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        var root = PanoramaSetup.ComfyRoot(Path.TrimEndingDirectorySeparator(path));
        if (!File.Exists(Path.Combine(root, "main.py")) || !File.Exists(Path.Combine(root, "folder_paths.py"))) return null;
        if (!string.IsNullOrWhiteSpace(library) && !Path.IsPathFullyQualified(library)) return null;
        var desktopPython = PanoramaSetup.DetectedDesktop;
        if (desktopPython != null && desktopPython.ComfyRoot != null && AiStorage.Same(desktopPython.ComfyRoot, root) &&
            string.IsNullOrEmpty(library) && desktopPython.ModelBase != null)
            library = Path.Combine(desktopPython.ModelBase, "models");
        return new(root, string.IsNullOrWhiteSpace(library) ? Path.Combine(root, "models") : library,
            desktopPython?.ComfyRoot is { } known && AiStorage.Same(known, root) ? desktopPython.Python :
                PanoramaSetup.FindPython(root, null));
    }
}
