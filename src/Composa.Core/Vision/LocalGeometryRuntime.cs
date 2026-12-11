using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Composa.Vision;

public enum GeometryBackend { Cpu, OnnxDirectMl, Cuda, Xpu, Rocm, Vulkan, OnnxGpu }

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
    private static bool SupportsWindowsXpu(WindowsGpuAdapters.Adapter adapter) =>
        adapter.Vendor == 0x8086 && adapter.Name.Contains("Arc", StringComparison.OrdinalIgnoreCase);
    private static bool SupportsWindowsRocm(WindowsGpuAdapters.Adapter adapter) =>
        adapter.Vendor == 0x1002 && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
        new[] { "RX 9070", "RX 9060 XT", "RX 7900 XTX", "W7900", "AI PRO R9700", "RX 7700" }
            .Any(name => adapter.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
    private static string WindowsDevice
    {
        get
        {
            foreach (var adapter in WindowsGpuAdapters.Available)
            {
                if (adapter.Vendor == 0x10de && SupportsCuda) return "cuda";
                if (SupportsWindowsXpu(adapter)) return "xpu";
                if (SupportsWindowsRocm(adapter)) return "rocm";
            }
            return "directml";
        }
    }

    public static bool SupportsGpu => OperatingSystem.IsLinux() ? LinuxDevices.Value.Length > 0 :
        OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64 &&
        (SupportsCuda || WindowsGpuAdapters.Available.Count > 0);
    internal static bool SupportsMarigoldGpu => OperatingSystem.IsLinux()
        ? LinuxDevices.Value.Length > 0 : OperatingSystem.IsWindows() && WindowsDevice != "directml";

    private static readonly Lazy<string[]> LinuxDevices = new(DetectLinuxDevices);

    private static string[] DetectLinuxDevices()
    {
        if (!OperatingSystem.IsLinux() || Platform == null) return [];
        var vendors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const string drm = "/sys/class/drm";
        if (Directory.Exists(drm))
            foreach (var path in Directory.EnumerateDirectories(drm, "renderD*"))
            {
                try { vendors.Add(File.ReadAllText(Path.Combine(path, "device", "vendor")).Trim()); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }

        var devices = new List<string>();
        if (vendors.Contains("0x10de") || Path.Exists("/dev/nvidiactl")) devices.Add("cuda");
        if (RuntimeInformation.OSArchitecture == Architecture.X64)
        {
            if (vendors.Contains("0x1002")) devices.Add("rocm");
            if (vendors.Contains("0x8086")) devices.Add("xpu");
        }
        return devices.ToArray();
    }

    internal static (string Python, string Device)? FindLinuxGpu(string cacheDirectory)
    {
        foreach (var device in LinuxDevices.Value)
            if (InstalledExecutable(Root(cacheDirectory, device)) is { } python)
                return (python, device);
        return null;
    }

    public static string DeviceName(string device) => device switch
    {
        "cuda" => "NVIDIA CUDA",
        "rocm" => "AMD ROCm",
        "xpu" => "Intel XPU / OpenVINO",
        "directml" => "DirectML",
        "vulkan" => "Vulkan",
        _ => "CPU"
    };

    public static IReadOnlyList<GeometryBackend> NativeBackends { get; } =
        [GeometryBackend.Cuda, GeometryBackend.Xpu, GeometryBackend.Rocm];

    public static string BackendName(GeometryBackend backend) => backend switch
    {
        GeometryBackend.OnnxDirectMl => "ONNX Runtime + DirectML",
        GeometryBackend.OnnxGpu => "ONNX Runtime + GPU",
        GeometryBackend.Cuda => "PyTorch + CUDA",
        GeometryBackend.Xpu => "PyTorch + XPU",
        GeometryBackend.Rocm => "PyTorch + ROCm",
        GeometryBackend.Vulkan => "Vulkan",
        _ => "CPU"
    };

    public static string DeviceKey(GeometryBackend backend) => backend.ToString().ToLowerInvariant();

    public static bool SupportsBackend(GeometryBackend backend)
    {
        if (backend == GeometryBackend.Cpu) return IsSupported;
        if (backend == GeometryBackend.OnnxDirectMl)
            return OperatingSystem.IsWindows() && WindowsGpuAdapters.Available.Count > 0;
        if (!IsSupported || !NativeBackends.Contains(backend)) return false;
        if (OperatingSystem.IsLinux()) return LinuxDevices.Value.Contains(DeviceKey(backend));
        return OperatingSystem.IsWindows() && backend switch
        {
            GeometryBackend.Cuda => SupportsCuda,
            GeometryBackend.Xpu => WindowsGpuAdapters.Available.Any(SupportsWindowsXpu),
            GeometryBackend.Rocm => WindowsGpuAdapters.Available.Any(SupportsWindowsRocm),
            _ => false
        };
    }

    public static bool PrefersDirectMl => SupportsBackend(GeometryBackend.OnnxDirectMl) &&
        WindowsGpuAdapters.Available.Any(adapter => adapter.DedicatedMemory >= 1024u * 1024 * 1024);

    public static string? FindInstalled(string cacheDirectory, GeometryBackend backend) =>
        SupportsBackend(backend) && backend != GeometryBackend.OnnxDirectMl
            ? InstalledExecutable(Root(cacheDirectory, DeviceKey(backend))) : null;

    public static Task InstallAsync(string cacheDirectory, GeometryBackend backend, CancellationToken cancellation,
        IProgress<Composa.IO.TransferProgress>? progress = null)
    {
        if (!SupportsBackend(backend) || backend == GeometryBackend.OnnxDirectMl)
            throw new IOException("The selected geometry backend is unavailable on this device.");
        return InstallDevice(cacheDirectory, DeviceKey(backend), cancellation, progress);
    }

    public static bool IsInstalled(string cacheDirectory, bool gpu) => gpu
        ? Find(cacheDirectory, true).Gpu
        : Find(cacheDirectory, false).Python != null;

    public static (string? Python, bool Gpu, string Device) Find(string cacheDirectory, bool preferGpu)
    {
        var cpu = InstalledExecutable(Root(cacheDirectory, "cpu"));
        if (OperatingSystem.IsLinux())
        {
            var installed = FindLinuxGpu(cacheDirectory);
            return preferGpu && installed is { } gpu
                ? (gpu.Python, true, gpu.Device) : (cpu ?? installed?.Python, false, "cpu");
        }
        var cuda = InstalledExecutable(Root(cacheDirectory, "cuda"));
        var directMl = InstalledExecutable(Root(cacheDirectory, "directml"));
        if (preferGpu && SupportsGpu)
        {
            var device = WindowsDevice;
            if (InstalledExecutable(Root(cacheDirectory, device)) is { } native) return (native, true, device);
            if (directMl != null) return (directMl, true, "directml");
        }
        return (cpu ?? cuda ?? directMl ?? InstalledExecutable(Root(cacheDirectory, WindowsDevice)), false, "cpu");
    }

    internal static (string? Python, string Device) FindMarigold(string cacheDirectory, bool preferGpu,
        GeometryBackend? backend = null)
    {
        if (backend is { } selected)
            return (FindInstalled(cacheDirectory, selected), DeviceKey(selected));
        var gpu = Find(cacheDirectory, true);
        if (preferGpu && gpu.Device is "cuda" or "rocm" or "xpu") return (gpu.Python, gpu.Device);
        var cpu = InstalledExecutable(Root(cacheDirectory, "cpu"));
        var fallback = gpu.Device is "cuda" or "rocm" or "xpu" ? gpu.Python : null;
        return (cpu ?? fallback, "cpu");
    }

    private static string Root(string cacheDirectory, string device) =>
        Path.Combine(cacheDirectory, "geometry-runtime", device == "directml" ? "20261201-torch2.4-directml" :
            OperatingSystem.IsLinux() && device != "cpu" ? Version + "-linux-" + device + "-ort1" : Version + "-" + device);
    private static string Executable(string root) => OperatingSystem.IsWindows()
        ? Path.Combine(root, "python", "python.exe") : Path.Combine(root, "python", "bin", "python3");
    private static string? InstalledExecutable(string root) =>
        File.Exists(Path.Combine(root, "ready")) && File.Exists(Executable(root)) ? Executable(root) : null;

    public static async Task InstallAsync(string cacheDirectory, bool gpu, CancellationToken cancellation,
        IProgress<Composa.IO.TransferProgress>? progress = null)
    {
        _ = Platform ?? throw new IOException("The local geometry runtime is unavailable on this platform.");
        if (gpu && !SupportsGpu) throw new IOException("The GPU runtime requires a compatible GPU and graphics driver.");
        var device = !gpu ? "cpu" : OperatingSystem.IsLinux() ? LinuxDevices.Value[0] : WindowsDevice;
        try { await InstallDevice(cacheDirectory, device, cancellation, progress).ConfigureAwait(false); }
        catch (IOException error) when (OperatingSystem.IsWindows() && device is "xpu" or "rocm")
        {
            Trace.TraceWarning("Native {0} runtime unavailable: {1}. Trying DirectML.", device, error.Message);
            await InstallDevice(cacheDirectory, "directml", cancellation, progress).ConfigureAwait(false);
        }
    }

    private static async Task InstallDevice(string cacheDirectory, string device, CancellationToken cancellation,
        IProgress<Composa.IO.TransferProgress>? progress)
    {
        var platform = Platform!;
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
                progress?.Report(new("Downloading the Python runtime…"));
                using (var response = await Download.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    await using var file = File.Create(archive);
                    await using var input = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
                    await Composa.IO.TransferProgress.CopyAsync(input, file, "Downloading the Python runtime…",
                        response.Content.Headers.ContentLength, progress, cancellation).ConfigureAwait(false);
                    progress?.Report(new("Verifying and unpacking the runtime…"));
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
                else if (OperatingSystem.IsWindows() && device is "xpu" or "rocm")
                {
                    locks.AddRange(["-r", requirements, "-r", Path.Combine(ScriptDirectory, $"requirements-windows-{device}.lock")]);
                }
                else if (OperatingSystem.IsLinux() && device != "cpu")
                {
                    var arch = platform.TorchTag.EndsWith("aarch64", StringComparison.Ordinal) ? "aarch64" : "x86_64";
                    locks.AddRange(["-r", requirements, "-r", Path.Combine(ScriptDirectory, $"requirements-linux-{device}-{arch}.lock")]);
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
                await InstallPackages(launch, cancellation, progress).ConfigureAwait(false);
                var executable = Executable(stage);
                progress?.Report(new("Checking the installed runtime…"));
                if (OperatingSystem.IsLinux() && device != "cpu")
                    await Check(Launch(executable, ["-m", "pip", "--isolated", "check"]), cancellation).ConfigureAwait(false);
                await Check(Launch(executable, [Bridge, "--device", device, "probe"]), cancellation).ConfigureAwait(false);
                if (OperatingSystem.IsLinux() && device != "cpu")
                    await Check(Launch(executable, [LinuxOnnx.Bridge, device, "probe"]), cancellation).ConfigureAwait(false);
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

    public static Task ProbePythonAsync(string python, GeometryBackend backend, CancellationToken cancellation) =>
        Check(Launch(python, [Bridge, "--device", DeviceKey(backend), "probe"]), cancellation);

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
        if (OperatingSystem.IsLinux() && Path.GetDirectoryName(Path.GetDirectoryName(executable)) is { } root)
        {
            var lib = Path.Combine(root, "lib");
            var nvidia = Path.Combine(lib, "python3.12", "site-packages", "nvidia");
            var paths = new List<string> { lib };
            if (Directory.Exists(nvidia))
                paths.AddRange(Directory.EnumerateDirectories(nvidia).Select(dir => Path.Combine(dir, "lib")).Where(Directory.Exists));
            if (launch.Environment.TryGetValue("LD_LIBRARY_PATH", out var inherited) && !string.IsNullOrEmpty(inherited))
                paths.Add(inherited);
            if (launch.ArgumentList.Contains("rocm") && Directory.Exists("/opt/rocm/lib"))
                paths.Add("/opt/rocm/lib");
            launch.Environment["LD_LIBRARY_PATH"] = string.Join(Path.PathSeparator, paths);
        }
        return launch;
    }

    internal static Task InstallPackages(ProcessStartInfo launch, CancellationToken cancellation, IProgress<Composa.IO.TransferProgress>? progress)
    {
        progress?.Report(new("Downloading runtime dependencies…"));
        if (progress != null)
        {
            launch.ArgumentList.Add("--progress-bar");
            launch.ArgumentList.Add("raw");
        }
        return Check(launch, cancellation, progress);
    }

    internal static async Task Check(ProcessStartInfo launch, CancellationToken cancellation,
        IProgress<Composa.IO.TransferProgress>? progress = null)
    {
        using var process = Process.Start(launch) ?? throw new IOException("The local geometry runtime could not start.");
        var errors = process.StandardError.ReadToEndAsync();
        var output = progress == null ? process.StandardOutput.ReadToEndAsync() : ReadInstallOutput(process.StandardOutput, progress);
        try { await process.WaitForExitAsync(cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        var standardError = await errors.ConfigureAwait(false);
        var standardOutput = await output.ConfigureAwait(false);
        if (process.ExitCode == 23) throw new IOException(
            "PyTorch could not initialize the selected GPU. Check the graphics driver and the GPU runtime requirements. " + standardError.Trim());
        if (process.ExitCode != 0)
            throw new IOException("The local geometry runtime did not start. " + (standardError.Length > 0 ? standardError : standardOutput).Trim());
    }

    private static async Task<string> ReadInstallOutput(StreamReader output, IProgress<Composa.IO.TransferProgress> progress)
    {
        var log = new System.Text.StringBuilder();
        while (await output.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            var text = line.Trim();
            if (text.StartsWith("Progress ", StringComparison.Ordinal))
            {
                var parts = text.Split(' ');
                if (parts.Length == 4 && parts[2] == "of" && long.TryParse(parts[1], out var bytes) && long.TryParse(parts[3], out var total))
                    progress.Report(new("Downloading runtime dependencies…", bytes, total > 0 ? total : null, Measuring: true));
            }
            else
            {
                log.AppendLine(line);
                if (text.StartsWith("Installing collected packages:", StringComparison.Ordinal))
                    progress.Report(new("Installing runtime dependencies…"));
            }
        }
        return log.ToString();
    }
}
