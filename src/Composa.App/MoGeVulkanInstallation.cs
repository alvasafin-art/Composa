using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Composa.IO;
using Composa.Vision;

namespace Composa.App;

internal static class MoGeVulkanInstallation
{
    internal const string ArchiveName = "Composa-MoGe3-Vulkan-Runner-win-x64.zip";
    private const string ExecutableName = "composa-moge-vulkan.exe";
    private const string Version = "runtime-moge3-vulkan-win-x64-v1";
    private const string ArchiveHash = "0A64E280670DBB066ECD7C8894C065B116F97DE2C83451AF95A65754DC2BE41B";
    private static readonly HttpClient http = new();

    internal static bool IsSupported => OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    private static string RunnerPath(string cache) =>
        Path.Combine(cache, "geometry-runtime", Version, ExecutableName);

    internal static string? FindInstalled(string cache)
    {
        var path = RunnerPath(cache);
        return IsSupported && File.Exists(path) ? path : null;
    }

    internal static async Task<string> Install(string cache, CancellationToken cancel, IProgress<TransferProgress>? progress = null)
    {
        if (!IsSupported) throw new PlatformNotSupportedException("The Vulkan runner requires Windows x64.");
        var executable = RunnerPath(cache);
        var directory = Path.GetDirectoryName(executable)!;
        Directory.CreateDirectory(directory);
        var staging = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".exe");
        var offline = Path.Combine(AppContext.BaseDirectory, ArchiveName);
        try
        {
            const int maximum = 20 * 1024 * 1024;
            using var bytes = new MemoryStream();
            if (File.Exists(offline))
            {
                await using var input = File.OpenRead(offline);
                await TransferProgress.CopyAsync(input, bytes, "Loading the Vulkan archive…", input.Length, progress, cancel, maximum)
                    .ConfigureAwait(false);
            }
            else
            {
                using var response = await http.GetAsync(
                    $"https://github.com/alvasafin-art/Composa/releases/download/{Version}/{ArchiveName}",
                    HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new FileNotFoundException(Locale.Message($"The Vulkan archive is unavailable. Place {ArchiveName} beside the application and retry."));
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
                await TransferProgress.CopyAsync(input, bytes, "Downloading the Vulkan runtime…", response.Content.Headers.ContentLength,
                    progress, cancel, maximum).ConfigureAwait(false);
            }
            bytes.Position = 0;
            progress?.Report(new("Verifying and unpacking the runtime…"));
            if (Convert.ToHexString(await SHA256.HashDataAsync(bytes, cancel).ConfigureAwait(false)) != ArchiveHash)
                throw new InvalidDataException("The MoGe 3 Vulkan archive did not match its SHA-256 checksum.");
            bytes.Position = 0;
            using var archive = new ZipArchive(bytes);
            var entry = archive.GetEntry(ExecutableName) ?? throw new InvalidDataException("The MoGe 3 Vulkan executable is missing.");
            await using (var output = File.Create(staging))
            await using (var input = entry.Open())
                await input.CopyToAsync(output, cancel).ConfigureAwait(false);
            progress?.Report(new("Checking the installed runtime…"));
            await VulkanGeometry.ValidateRunner(staging, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            File.Move(staging, executable, overwrite: true);
            return executable;
        }
        finally
        {
            File.Delete(staging);
        }
    }
}
