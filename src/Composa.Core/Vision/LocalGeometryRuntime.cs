using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Composa.Vision;

public static class LocalGeometryRuntime
{
    private sealed record Archive(string Platform, string PythonHash, string TorchTag, string CpuHash);
    private static readonly Archive? Platform = OperatingSystem.IsWindows()
        ? new("x86_64-pc-windows-msvc", "952f83b16f7e8023bac5e1c48dba9e4c1b9a14d63341eb5433c05869093acb97",
            "win_amd64", "1abeaa46fa7532ed35ed79146f4de5d7a9d4b30462c98052ea4ddfe781ea3eca")
        : OperatingSystem.IsLinux() ? RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => new("x86_64-unknown-linux-gnu", "9c494efad4224aa6f6ed2e0083ff26abd2a743c6698451fd99758974b453a617",
                "manylinux_2_28_x86_64", "f82e2ae20c1545bb03997d1cc3143d94e14b800038669ee1aca45808a9acc338"),
            Architecture.Arm64 => new("aarch64-unknown-linux-gnu", "75e8448caee1ad84d8ed3b923e7f48046da746b5f944acc9ff0834b5d27d4f67",
                "manylinux_2_28_aarch64", "70ecb2659af6373b7c5336e692e665605b0201ea21ff51aaea47e1d75ea6b5aa"),
            _ => null
        } : null;

    private const string CudaHash = "ef8beae16d781c3244ef28dc7bee6d8871c26bbde65d5bf66e902cb61972c4ab";
    private const string PythonBuild = "3.12.16%2B20261201";
    private const string Version = "20261201-torch2.11";
    private static readonly HttpClient Download = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly SemaphoreSlim InstallLock = new(1, 1);

    internal static string ScriptDirectory => Path.Combine(AppContext.BaseDirectory, "scripts", "panorama");
    internal static string Bridge => Path.Combine(ScriptDirectory, "standalone.py");
    public static bool IsSupported => Platform != null;
    private static bool SupportsCuda => OperatingSystem.IsWindows() &&
        File.Exists(Path.Combine(Environment.SystemDirectory, "nvcuda.dll")) && WindowsGpuAdapters.Available.Any(adapter => adapter.Vendor == 0x10de);
    public static bool SupportsGpu => OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64 &&
        (SupportsCuda || WindowsGpuAdapters.Available.Count > 0);

    public static bool IsInstalled(string cacheDirectory, bool gpu) => gpu
        ? Find(cacheDirectory, true).Gpu
        : Find(cacheDirectory, false).Python != null;

    public static (string? Python, bool Gpu, string Device) Find(string cacheDirectory, bool preferGpu)
    {
        var cpu = InstalledExecutable(Root(cacheDirectory, "cpu"));
        var cuda = InstalledExecutable(Root(cacheDirectory, "cuda"));
        var directMl = InstalledExecutable(Root(cacheDirectory, "directml"));
        if (preferGpu && SupportsGpu)
        {
            if (SupportsCuda && cuda != null) return (cuda, true, "cuda");
            if (directMl != null) return (directMl, true, "directml");
        }
        return (cpu ?? cuda ?? directMl, false, "cpu");
    }

    private static string Root(string cacheDirectory, string device) =>
        Path.Combine(cacheDirectory, "geometry-runtime", device == "directml" ? "20261201-torch2.4-directml" : Version + "-" + device);
    private static string Executable(string root) => OperatingSystem.IsWindows()
        ? Path.Combine(root, "python", "python.exe") : Path.Combine(root, "python", "bin", "python3");
    private static string? InstalledExecutable(string root) =>
        File.Exists(Path.Combine(root, "ready")) && File.Exists(Executable(root)) ? Executable(root) : null;

    public static async Task InstallAsync(string cacheDirectory, bool gpu, CancellationToken cancellation)
    {
        var platform = Platform ?? throw new IOException("The local geometry runtime is unavailable on this platform.");
        if (gpu && !SupportsGpu) throw new IOException("The Windows GPU runtime requires a compatible graphics driver.");
        var device = gpu ? SupportsCuda ? "cuda" : "directml" : "cpu";
        await InstallLock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var root = Root(cacheDirectory, device);
            if (InstalledExecutable(root) != null) return;
            var parent = Path.GetDirectoryName(root)!;
            Directory.CreateDirectory(parent);
            // Stage on the destination volume so the completed runtime can be installed atomically.
            var stage = Path.Combine(parent, ".install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                var archive = Path.Combine(stage, "python.tar.gz");
                var url = $"https://github.com/astral-sh/python-build-standalone/releases/download/20261201/cpython-{PythonBuild}-{platform.Platform}-install_only_stripped.tar.gz";
                using (var response = await Download.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    await using var file = File.Create(archive);
                    await response.Content.CopyToAsync(file, cancellation).ConfigureAwait(false);
                    file.Position = 0;
                    var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellation).ConfigureAwait(false));
                    if (hash != platform.PythonHash) throw new InvalidDataException("The local runtime archive failed verification.");
                    file.Position = 0;
                    await using var gzip = new GZipStream(file, CompressionMode.Decompress);
                    await TarFile.ExtractToDirectoryAsync(gzip, stage, overwriteFiles: false, cancellation).ConfigureAwait(false);
                }
                File.Delete(archive);
                var requirements = Path.Combine(ScriptDirectory, "requirements.lock");
                var torch = Path.Combine(stage, "torch.lock");
                var locks = new List<string>();
                if (device == "directml")
                {
                    locks.AddRange(["-r", requirements, "-r", Path.Combine(ScriptDirectory, "requirements-directml.lock")]);
                }
                else
                {
                    var flavor = device == "cuda" ? "cu130" : "cpu";
                    await File.WriteAllTextAsync(torch,
                        $"torch @ https://download-r2.pytorch.org/whl/{flavor}/torch-2.11.0%2B{flavor}-cp312-cp312-{platform.TorchTag}.whl --hash=sha256:{(device == "cuda" ? CudaHash : platform.CpuHash)}\n",
                        cancellation).ConfigureAwait(false);
                    locks.AddRange(["-r", requirements, "-r", torch]);
                }
                var launch = Launch(Executable(stage), new[] { "-m", "pip", "--isolated", "--disable-pip-version-check", "install",
                    "--index-url", "https://pypi.org/simple", "--no-input", "--no-cache-dir", "--only-binary=:all:",
                    "--require-hashes", "--no-deps" }.Concat(locks));
                launch.Environment["TMP"] = launch.Environment["TEMP"] = launch.Environment["TMPDIR"] = stage;
                await Check(launch, cancellation).ConfigureAwait(false);
                await Check(Launch(Executable(stage), [Bridge, "--device", device, "probe"]), cancellation).ConfigureAwait(false);
                File.Delete(torch);
                File.WriteAllText(Path.Combine(stage, "ready"), Version);
                cancellation.ThrowIfCancellationRequested();
                if (InstalledExecutable(root) != null) return;
                if (Directory.Exists(root))
                    throw new IOException("Remove the incomplete geometry runtime folder and try again: " + root);
                Directory.Move(stage, root);
            }
            finally
            {
                if (Directory.Exists(stage)) Directory.Delete(stage, true);
            }
        }
        finally { InstallLock.Release(); }
    }

    internal static ProcessStartInfo Launch(string executable, IEnumerable<string> arguments)
    {
        var launch = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        launch.ArgumentList.Add("-I");
        launch.ArgumentList.Add("-B");
        launch.ArgumentList.Add("-X");
        launch.ArgumentList.Add("utf8");
        foreach (var argument in arguments) launch.ArgumentList.Add(argument);
        return launch;
    }

    private static async Task Check(ProcessStartInfo launch, CancellationToken cancellation)
    {
        using var process = Process.Start(launch) ?? throw new IOException("The local geometry runtime could not start.");
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        try { await process.WaitForExitAsync(cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        var standardError = await errors.ConfigureAwait(false);
        var standardOutput = await output.ConfigureAwait(false);
        if (process.ExitCode == 23) throw new IOException("PyTorch could not initialize the selected GPU. Update the graphics driver or install the CPU runtime.");
        if (process.ExitCode != 0)
            throw new IOException("The local geometry runtime did not start. " + (standardError.Length > 0 ? standardError : standardOutput).Trim());
    }
}
