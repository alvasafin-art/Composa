using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Composa.IO;

namespace Composa.App.AI;

internal static class ManagedComfy
{
    internal sealed record Package(string Label, string File, long Size, string Sha256)
    {
        public override string ToString() => Label;
    }

    internal const string Endpoint = "http://127.0.0.1:8188";
    internal const string OwnerMarker = ".composa-managed";
    private const string Version = "v0.48.0";
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static Process? server;
    internal static string Folder => Path.Combine(AiStorage.Root, "ComfyUI");
    internal static bool IsRunning => server is { HasExited: false };
    internal static LocalComfyInstallation? Installation => File.Exists(Path.Combine(Folder, OwnerMarker))
        ? LocalComfyInstallation.Resolve(Folder, null) : null;

    internal static Package[] Packages => !OperatingSystem.IsWindows() ? [] : RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 =>
        [
            new("NVIDIA / CPU (CUDA 13)", "nvidia", 2049102226, "66356e4e1bf2271f1198c52c6b4260ed6efbc7b606c951aac53df21ab41d3d08"),
            new("NVIDIA (CUDA 12.6)", "nvidia_cu126", 1940385665, "0b30c6538e235521bf38e0cf751c45fb4bc756a1e8aaae4e3115cfdc7e50684"),
            new("AMD (ROCm)", "amd", 1666383450, "72721d29634412516af8823a3b1ba1888495dab18eee9466fc92489433d17d84"),
            new("Intel (XPU)", "intel", 1481545258, "78121e8b251452916fdfce5ad9d80804891f77530f677d7d0385455a916abad5")
        ],
        Architecture.Arm64 =>
        [
            new("NVIDIA (Windows ARM64)", "nvidia_arm64", 1886670301, "dc2b1117618957989068a4b7109e817a366831967971a4df1d9992b57b03bcdc")
        ],
        _ => []
    };

    internal static async Task InstallAsync(Package package, IProgress<TransferProgress> progress, CancellationToken token)
    {
        if (!Packages.Contains(package)) throw new PlatformNotSupportedException();
        if (Installation != null) return;
        if (Directory.Exists(Folder)) throw new IOException("The ComfyUI folder already exists. Connect it as an existing installation.");
        var tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
        if (!File.Exists(tar)) throw new IOException("Windows tar.exe is required to extract ComfyUI Portable.");
        var root = AiStorage.Root;
        if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < package.Size * 4)
            throw new IOException("There is not enough free space for the ComfyUI archive and its extracted files.");
        var stage = Path.Combine(root, "comfy-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            var archive = Path.Combine(stage, "release.7z");
            var expanded = Directory.CreateDirectory(Path.Combine(stage, "expanded")).FullName;
            var url = $"https://github.com/Comfy-Org/ComfyUI/releases/download/{Version}/ComfyUI_windows_portable_{package.File}.7z";
            using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await using var output = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await TransferProgress.CopyAsync(source, output, "Downloading ComfyUI Portable…", package.Size, progress, token,
                    package.Size).ConfigureAwait(false);
            }
            progress.Report(new("Checking the ComfyUI archive…"));
            await using (var file = File.OpenRead(archive))
                if (!Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)).Equals(package.Sha256, StringComparison.Ordinal))
                    throw new InvalidDataException("The ComfyUI archive did not match its SHA-256 checksum.");

            progress.Report(new("Extracting ComfyUI Portable…"));
            var start = new ProcessStartInfo(tar) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-xf", archive, "-C", expanded }) start.ArgumentList.Add(arg);
            using var extract = Process.Start(start) ?? throw new IOException("The ComfyUI extractor could not start.");
            var errors = extract.StandardError.ReadToEndAsync();
            try { await extract.WaitForExitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (!extract.HasExited) extract.Kill(entireProcessTree: true);
                await extract.WaitForExitAsync().ConfigureAwait(false);
                throw;
            }
            if (extract.ExitCode != 0) throw new IOException(await errors.ConfigureAwait(false));
            var portable = Directory.EnumerateDirectories(expanded)
                .Select(path => (Path: path, Installation: LocalComfyInstallation.Resolve(path, null)))
                .FirstOrDefault(item => item.Installation?.Python != null).Path;
            if (portable == null) throw new InvalidDataException("The portable archive does not contain ComfyUI and Python.");
            token.ThrowIfCancellationRequested();
            await File.WriteAllTextAsync(Path.Combine(portable, OwnerMarker), Version, token).ConfigureAwait(false);
            Directory.Move(portable, Folder);
        }
        finally { Directory.Delete(stage, recursive: true); }
    }

    // OwnerMarker identifies the original archive. Portable updates only the checkout inside it.
    internal static ReleaseVersion? InstalledVersion(string root)
    {
        foreach (var (name, key) in new[] { ("comfyui_version.py", "__version__"), ("pyproject.toml", "version") })
        {
            var path = Path.Combine(root, name);
            if (!File.Exists(path)) continue;
            try
            {
                var project = name != "pyproject.toml";
                foreach (var line in File.ReadLines(path).Take(100))
                {
                    var text = line.Trim();
                    if (text.StartsWith('[')) project = text == "[project]";
                    if (!project || !text.StartsWith(key, StringComparison.Ordinal)) continue;
                    var pair = text.Split('=', 2, StringSplitOptions.TrimEntries);
                    if (pair.Length == 2 && pair[0] == key &&
                        ReleaseVersion.TryParse(pair[1].Split('#', 2)[0].Trim().Trim('"', '\''), out var version))
                        return version;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    internal static async Task<ReleaseVersion?> LatestStableAsync(IReleaseSource source, CancellationToken token)
    {
        try
        {
            var release = await source.Latest(token);
            if (release is { PreRelease: false } && ReleaseVersion.TryParse(release.Tag, out var version) && !version.IsPreRelease)
                return version;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException) { }
        return null;
    }

    private static bool updating;

    internal static async Task UpdateAsync(CancellationToken token)
    {
        if (updating || IsRunning) throw new IOException("Stop local ComfyUI before updating.");
        var installation = Installation ?? throw new IOException("Install ComfyUI Portable first.");
        CheckPortAvailable(8188);
        updating = true;
        try
        {
            await UpdatePortableAsync(Folder, installation, RunUpdater, token);
        }
        finally { updating = false; }
    }

    // Mirror Portable's update_comfyui_stable.bat with the bundled interpreter and no interactive pause.
    internal static async Task UpdatePortableAsync(string folder, LocalComfyInstallation installation,
        Func<ProcessStartInfo, CancellationToken, Task> run, CancellationToken token)
    {
        var directory = Path.Combine(folder, "update");
        var script = Path.Combine(directory, "update.py");
        var python = Path.Combine(folder, "python_embeded", "python.exe");
        if (!File.Exists(Path.Combine(folder, OwnerMarker)) || !File.Exists(script) || !File.Exists(python) ||
            !AiStorage.Same(installation.Root, Path.Combine(folder, "ComfyUI")))
            throw new IOException("The ComfyUI Portable updater is missing.");
        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (var arg in new[] { "-s", script, installation.Root, "--stable" }) start.ArgumentList.Add(arg);
        start.Environment["PIP_DISABLE_PIP_VERSION_CHECK"] = "1";
        start.Environment["PIP_CACHE_DIR"] = Path.Combine(folder, "cache", "pip");
        token.ThrowIfCancellationRequested();
        await run(start, token).ConfigureAwait(false);
        var replacement = Path.Combine(directory, "update_new.py");
        if (File.Exists(replacement))
        {
            File.Move(replacement, script, overwrite: true);
            start.ArgumentList.Add("--skip_self_update");
            await run(start, token).ConfigureAwait(false);
        }
        // Portable can swallow pip failures. The recorded requirements only advance on success.
        var recorded = Path.Combine(directory, "current_requirements.txt");
        var required = Path.Combine(installation.Root, "requirements.txt");
        if (!File.Exists(recorded) || !File.Exists(required) ||
            !File.ReadAllBytes(recorded).AsSpan().SequenceEqual(File.ReadAllBytes(required)))
            throw new IOException("ComfyUI dependencies were not updated. Check your connection and retry.");
    }

    private static async Task RunUpdater(ProcessStartInfo start, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("The ComfyUI Portable updater is missing.");
        process.StandardInput.Close();
        var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        finally { await Task.WhenAll(output, errors).ConfigureAwait(false); }
        if (process.ExitCode != 0)
            throw new IOException("ComfyUI update failed. Check the network and write access to the installation folder.");
    }

    private static string ProcessorMarker => Path.Combine(Folder, ".composa-cpu");
    internal static bool CpuOnly => File.Exists(ProcessorMarker);
    internal static void SetProcessor(bool cpu)
    {
        if (Installation == null) return;
        if (cpu) File.WriteAllText(ProcessorMarker, "cpu");
        else if (CpuOnly) File.Delete(ProcessorMarker);
    }

    internal static bool OwnsEndpoint(Settings settings) => settings.ComfyServerUrl == Endpoint &&
        settings.ComfyLocalInstallations.GetValueOrDefault(Endpoint) == ".";

    internal static void CheckPortAvailable(int number)
    {
        using var port = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, number);
        try { port.Start(); }
        catch (System.Net.Sockets.SocketException error)
        {
            throw new IOException($"Composa could not reserve local port {number} for ComfyUI Portable. Free the port or explicitly configure a different server in AI Settings.", error);
        }
        finally { port.Stop(); }
    }

    internal static async Task EnsureReadyAsync(CancellationToken token)
    {
        var started = !IsRunning;
        if (started)
        {
            CheckPortAvailable(8188);
            token.ThrowIfCancellationRequested();
            Start(CpuOnly);
        }
        try
        {
            for (int attempt = 0; attempt < 90 && IsRunning; attempt++)
            {
                using var client = new ComfyClient(Endpoint) { ConnectionTimeout = TimeSpan.FromSeconds(2) };
                try
                {
                    await client.MemoryInfoAsync(token);
                    if (IsRunning) return;
                }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException && !token.IsCancellationRequested) { }
                await Task.Delay(1000, token);
            }
            throw new IOException("ComfyUI did not start. Check the device and installation in Settings.");
        }
        catch
        {
            if (started) Stop();
            throw;
        }
    }

    internal static void Start(bool cpu)
    {
        if (updating) throw new IOException("Updating ComfyUI Portable…");
        if (IsRunning) return;
        Stop();
        var installation = Installation ?? throw new IOException("Install ComfyUI Portable first.");
        var start = new ProcessStartInfo(installation.Python ?? throw new IOException("The ComfyUI Python executable is missing."))
        {
            WorkingDirectory = Folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-s", Path.Combine(installation.Root, "main.py"), "--listen", "127.0.0.1",
            "--port", "8188", "--windows-standalone-build", "--disable-auto-launch" })
            start.ArgumentList.Add(arg);
        if (cpu) start.ArgumentList.Add("--cpu");
        var temporary = Directory.CreateDirectory(Path.Combine(Folder, "temp")).FullName;
        start.Environment["TEMP"] = start.Environment["TMP"] = start.Environment["TMPDIR"] = temporary;
        start.Environment["HF_HOME"] = Path.Combine(Folder, "cache", "huggingface");
        start.Environment["TORCH_HOME"] = Path.Combine(Folder, "cache", "torch");
        start.Environment["PIP_CACHE_DIR"] = Path.Combine(Folder, "cache", "pip");
        SetProcessor(cpu);
        server = Process.Start(start) ?? throw new IOException("ComfyUI could not start.");
        server.OutputDataReceived += (_, args) => { if (args.Data != null) Trace.WriteLine(args.Data, "ComfyUI"); };
        server.ErrorDataReceived += (_, args) => { if (args.Data != null) Trace.WriteLine(args.Data, "ComfyUI"); };
        server.BeginOutputReadLine();
        server.BeginErrorReadLine();
    }

    internal static void Stop()
    {
        var process = server;
        server = null;
        if (process == null) return;
        using (process)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }
    }
}
