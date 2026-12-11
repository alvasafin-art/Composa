using System.IO.Compression;
using System.Security.Cryptography;
using Composa.IO;

namespace Composa.Vision;

/// <summary>Installs pinned local weights from an explicit download or an existing copy.</summary>
public static class LocalModelStore
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(15) };
    private static readonly SemaphoreSlim Writer = new(1);

    public static async Task DownloadAsync(OnnxModel model, IProgress<long>? progress, CancellationToken token)
    {
        await Writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (model.Verify()) { progress?.Report(model.Bytes); return; }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            using var response = await Client.GetAsync(model.Url, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != model.Bytes)
                throw new InvalidDataException("The server returned a file of an unexpected size.");
            using var source = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            await InstallAsync(model, source, OnnxModels.Directory, progress, deadline.Token).ConfigureAwait(false);
        }
        finally { Writer.Release(); }
    }

    public static Task ImportAsync(IEnumerable<OnnxModel> models, IEnumerable<string> directories,
        IEnumerable<Stream> bundles, CancellationToken token, IProgress<TransferProgress>? progress = null) =>
        ImportAsync(models, directories, bundles, OnnxModels.Directory, token, progress);

    internal static async Task ImportAsync(IEnumerable<OnnxModel> models, IEnumerable<string> directories,
        IEnumerable<Stream> bundles, string destination, CancellationToken token, IProgress<TransferProgress>? progress = null)
    {
        await Writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var pending = models.Where(model => !model.Verify(Path.Combine(destination, model.File))).ToList();
            foreach (var directory in directories)
            {
                foreach (var model in pending.ToArray())
                {
                    token.ThrowIfCancellationRequested();
                    var path = Path.Combine(directory, model.File);
                    if (!model.HasExpectedSize(path)) continue;
                    using var file = File.OpenRead(path);
                    if (await TryImport(model, file, destination, token, progress).ConfigureAwait(false)) pending.Remove(model);
                }
                if (pending.Count == 0) return;
            }
            foreach (var bundle in bundles)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var archive = new ZipArchive(bundle, ZipArchiveMode.Read, leaveOpen: true);
                    foreach (var model in pending.ToArray())
                    {
                        var entry = archive.Entries.FirstOrDefault(entry => entry.Length == model.Bytes &&
                            entry.FullName.EndsWith("/models/" + model.File, StringComparison.OrdinalIgnoreCase));
                        if (entry == null) continue;
                        using var source = entry.Open();
                        if (await TryImport(model, source, destination, token, progress).ConfigureAwait(false)) pending.Remove(model);
                    }
                }
                catch (InvalidDataException) { }
                if (pending.Count == 0) return;
            }
        }
        finally { Writer.Release(); }
    }

    private static async Task<bool> TryImport(OnnxModel model, Stream source, string destination, CancellationToken token,
        IProgress<TransferProgress>? progress)
    {
        var stage = "Importing installed models… · " + model.Name;
        progress?.Report(new(stage, 0, model.Bytes));
        try { await InstallAsync(model, source, destination, TransferProgress.CountBytes(progress, stage, model.Bytes), token).ConfigureAwait(false); return true; }
        catch (InvalidDataException) { return false; }
    }

    private static async Task InstallAsync(OnnxModel model, Stream source, string directory, IProgress<long>? progress, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, model.File);
        var partial = Path.Combine(directory, $"{model.File}.{Guid.NewGuid():N}.part");
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long total = 0;
            long reported = 0;
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                int read;
                while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > model.Bytes) throw new InvalidDataException("The model file exceeds its expected size.");
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    hash.AppendData(buffer, 0, read);
                    if (total - reported >= model.Bytes / 100 || total == model.Bytes)
                    {
                        progress?.Report(total);
                        reported = total;
                    }
                }
            }
            if (total != model.Bytes || Convert.ToHexStringLower(hash.GetHashAndReset()) != model.Sha256)
                throw new InvalidDataException("The model file failed verification.");
            token.ThrowIfCancellationRequested();
            if (!model.Verify(path)) File.Move(partial, path, overwrite: true);
        }
        finally { File.Delete(partial); }
    }
}
