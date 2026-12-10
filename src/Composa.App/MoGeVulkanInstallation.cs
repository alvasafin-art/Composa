using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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

    internal static async Task<string> Install(string cache, CancellationToken cancel)
    {
        if (!IsSupported) throw new PlatformNotSupportedException("The Vulkan runner requires Windows x64.");
        var directory = Path.Combine(cache, "geometry-runtime", Version);
        Directory.CreateDirectory(directory);
        var executable = Path.Combine(directory, ExecutableName);
        var staging = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".exe");
        var offline = Path.Combine(AppContext.BaseDirectory, ArchiveName);
        try
        {
            byte[] bytes;
            if (File.Exists(offline))
            {
                if (new FileInfo(offline).Length > 20 * 1024 * 1024) throw new InvalidDataException("Invalid Vulkan archive size.");
                bytes = await File.ReadAllBytesAsync(offline, cancel).ConfigureAwait(false);
            }
            else
            {
                using var response = await http.GetAsync(
                    $"https://github.com/alvasafin-art/Composa/releases/download/{Version}/{ArchiveName}",
                    HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(20 * 1024 * 1024, cancel).ConfigureAwait(false);
                bytes = await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
            }
            if (Convert.ToHexString(SHA256.HashData(bytes)) != ArchiveHash)
                throw new InvalidDataException("The MoGe 3 Vulkan archive did not match its SHA-256 checksum.");
            using var archive = new ZipArchive(new MemoryStream(bytes, writable: false));
            var entry = archive.GetEntry(ExecutableName) ?? throw new InvalidDataException("The MoGe 3 Vulkan executable is missing.");
            await using (var output = File.Create(staging))
            await using (var input = entry.Open())
                await input.CopyToAsync(output, cancel).ConfigureAwait(false);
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
