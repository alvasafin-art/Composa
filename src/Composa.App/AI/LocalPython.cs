using System.Collections.Concurrent;
using Composa.Vision;

namespace Composa.App.AI;

internal static class LocalPython
{
    private static readonly ConcurrentDictionary<(string Path, DateTime Modified, GeometryBackend Backend, bool Marigold), Lazy<Task<bool>>> Probes = new();

    private static IEnumerable<string> Candidates(Settings settings)
    {
        LocalComfyInstallation? comfy = null;
        try { comfy = LocalComfyInstallation.For(settings, ComfyServerAddress.Parse(settings.ComfyServerUrl).ToString()); }
        catch (FormatException) { }
        return new[] { settings.PanoramaPythonPath, comfy?.Python }
            .OfType<string>().Where(Path.IsPathFullyQualified).Where(File.Exists).Distinct();
    }

    internal static string? Find(Settings settings, GeometryBackend backend, bool marigold = false)
    {
        foreach (var path in Candidates(settings))
        {
            var probe = Probe(path, backend, marigold);
            if (probe.IsCompletedSuccessfully && probe.Result) return path;
        }
        return null;
    }

    internal static async Task<string?> ResolveAsync(Settings settings, GeometryBackend backend, CancellationToken token,
        bool marigold = false)
    {
        foreach (var path in Candidates(settings))
            if (await Probe(path, backend, marigold).WaitAsync(token).ConfigureAwait(false)) return path;
        return marigold ? null : LocalGeometryRuntime.FindInstalled(AiStorage.Root, backend);
    }

    internal static string? FindOrManaged(Settings settings, GeometryBackend backend) =>
        Find(settings, backend) ?? LocalGeometryRuntime.FindInstalled(AiStorage.Root, backend);

    internal static async Task<bool> Check(string python, GeometryBackend backend, CancellationToken token, bool repeat = false)
    {
        var key = (python, File.GetLastWriteTimeUtc(python), backend, false);
        if (repeat) Probes.TryRemove(key, out _);
        return await Probe(python, backend, false).WaitAsync(token).ConfigureAwait(false);
    }

    private static Task<bool> Probe(string python, GeometryBackend backend, bool marigold) =>
        Probes.GetOrAdd((python, File.GetLastWriteTimeUtc(python), backend, marigold), _ => new Lazy<Task<bool>>(() => Task.Run(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            try
            {
                if (marigold) await MarigoldNormals.ProbePythonAsync(python, backend, timeout.Token).ConfigureAwait(false);
                else await LocalGeometryRuntime.ProbePythonAsync(python, backend, timeout.Token).ConfigureAwait(false);
                return true;
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or
                System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceInformation("Optional Python environment {0}: {1}", python, error.Message);
                return false;
            }
        }))).Value;
}
