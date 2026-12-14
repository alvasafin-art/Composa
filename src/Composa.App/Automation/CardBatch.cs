using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Composa.Editing;
using Composa.IO;
using Composa.Model;

namespace Composa.App.Automation;

internal static class CardBatch
{
    private const string Usage = "composa --batch-cards --template FILE.cmps --variants FILE.json --script FILE.js --output DIRECTORY";
    private const int ReceiptVersion = 1;
    private const int ManifestLimit = 16 * 1024 * 1024;
    private const int ScriptLimit = 1024 * 1024;
    private const string ProjectName = "card.cmps";
    private const string PngName = "card.png";
    private const string ReceiptName = "result.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string RecipeVersion = $"{ReceiptVersion}/{typeof(CardBatch).Module.ModuleVersionId}/{typeof(ProjectFile).Module.ModuleVersionId}";

    internal sealed record Request(string Template, string Variants, string Script, string Output);
    internal sealed record Progress(string Status, string? Id = null, string? Directory = null, int? Total = null,
        int? Published = null, int? Skipped = null, string? Error = null);
    private sealed record Variant(string Id, JsonElement Data, SortedDictionary<string, string> Files);
    private sealed record Asset(string Path, string Extension, string Digest);
    private sealed record Receipt(int Version, string Id, string Fingerprint, string ProjectSha256, string PngSha256);

    internal static int RunCommand(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine(Usage);
            return 0;
        }
        void Report(Progress progress)
        {
            Console.WriteLine(JsonSerializer.Serialize(progress, Json));
            Console.Out.Flush();
        }

        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < args.Length; i += 2)
        {
            if (args[i] is not ("--template" or "--variants" or "--script" or "--output") ||
                string.IsNullOrWhiteSpace(args[i + 1]) || !options.TryAdd(args[i], args[i + 1])) break;
        }
        if (args.Length != 8 || options.Count != 4)
        {
            Report(new("failed", Error: Usage));
            return 2;
        }

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += stop;
        using var term = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
        {
            signal.Cancel = true;
            cancellation.Cancel();
        });
        try
        {
            return RunAsync(new(options["--template"], options["--variants"], options["--script"], options["--output"]),
                Report, cancellation.Token).GetAwaiter().GetResult();
        }
        finally { Console.CancelKeyPress -= stop; }
    }

    internal static async Task<int> RunAsync(Request request, Action<Progress> report, CancellationToken token)
    {
        string? current = null, destination = null;
        int? total = null;
        var published = 0;
        var skipped = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            var templatePath = SourceFile(request.Template);
            var manifestPath = SourceFile(request.Variants);
            var scriptBytes = await ReadBoundedAsync(SourceFile(request.Script), ScriptLimit, token);
            var script = new UTF8Encoding(false, true).GetString(scriptBytes).TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(script)) throw new InvalidDataException("The card script is empty.");
            var variants = ReadVariants(await ReadBoundedAsync(manifestPath, ManifestLimit, token));
            total = variants.Count;
            var scriptDigest = Hex(SHA256.HashData(scriptBytes));
            var output = Path.GetFullPath(request.Output);
            CheckPath(output);
            Directory.CreateDirectory(output);
            var lockPath = Path.Combine(output, ".composa-batch.lock");
            CheckPath(lockPath);
            using var outputLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            report(new("started", Directory: output, Total: total));
            var templateDigest = await DigestAsync(templatePath, token);

            Document? template = null;
            JavaScriptRuntime runtime = new();
            foreach (var variant in variants)
            {
                token.ThrowIfCancellationRequested();
                current = variant.Id;
                destination = null;
                report(new("checking", current));
                var assets = await ReadAssetsAsync(Path.GetDirectoryName(manifestPath)!, variant, token);
                var fingerprint = Hex(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    RecipeVersion, templateDigest, scriptDigest, variant.Id, variant.Data,
                    Files = assets.Select(pair => new { Alias = pair.Key, pair.Value.Extension, pair.Value.Digest }).ToArray()
                }, Json)));
                destination = Path.Combine(output, variant.Id + "-" + fingerprint);
                if (await IsPublishedAsync(destination, variant.Id, fingerprint, token))
                {
                    skipped++;
                    report(new("skipped", current, destination));
                    continue;
                }

                var staging = Path.Combine(output, ".pending-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                try
                {
                    if (template == null)
                    {
                        var copy = Path.Combine(staging, "template.cmps");
                        await CopyVerifiedAsync(templatePath, copy, templateDigest, token);
                        template = ProjectFile.Load(copy);
                        File.Delete(copy);
                    }
                    var inputs = Path.Combine(staging, "inputs");
                    Directory.CreateDirectory(inputs);
                    foreach (var (alias, asset) in assets)
                        await CopyVerifiedAsync(asset.Path, Path.Combine(inputs, "image-" + alias + asset.Extension), asset.Digest, token);

                    var session = new EditorSession(template.Clone());
                    var imageNumber = 0;
                    (SkiaSharp.SKBitmap, Guid) LoadImage(string alias)
                    {
                        if (!assets.TryGetValue(alias, out var asset))
                            throw new InvalidDataException($"Variant '{variant.Id}' does not declare image '{alias}'.");
                        var key = Encoding.UTF8.GetBytes(FormattableString.Invariant($"{fingerprint}/{++imageNumber}/{alias}"));
                        var id = new Guid(SHA256.HashData(key).AsSpan(0, 16));
                        var image = ImageFiles.Load(Path.Combine(inputs, "image-" + alias + asset.Extension), session.Document.Depth, preserveProfile: true);
                        return (image, id);
                    }
                    report(new("editing", current, destination));
                    await runtime.ExecuteBatchAsync(session, script, new(variant.Id, variant.Data, LoadImage), token);
                    Directory.Delete(inputs, recursive: true);

                    var project = Path.Combine(staging, ProjectName);
                    var png = Path.Combine(staging, PngName);
                    report(new("writing-project", current, destination));
                    token.ThrowIfCancellationRequested();
                    using (var stream = new FileStream(project, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        ProjectFile.WriteWithStableTimestamps(session.CaptureProject(), stream, token);
                        stream.Flush(flushToDisk: true);
                    }
                    report(new("writing-png", current, destination));
                    token.ThrowIfCancellationRequested();
                    using (var composite = session.Flatten())
                        ImageFiles.Save(composite, png, ExportFormat.Png, quality: 100, resolution: session.Document.Resolution,
                            cancellationToken: token, colorMode: session.Document.ColorMode);
                    var receipt = new Receipt(ReceiptVersion, variant.Id, fingerprint,
                        await DigestAsync(project, token), await DigestAsync(png, token));
                    using (var record = new FileStream(Path.Combine(staging, ReceiptName), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        await JsonSerializer.SerializeAsync(record, receipt, Json, token);
                        record.Flush(flushToDisk: true);
                    }
                    token.ThrowIfCancellationRequested();
                    // Same-directory rename publishes the pair and its receipt as one generation.
                    Directory.Move(staging, destination);
                }
                finally
                {
                    if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                }
                published++;
                report(new("published", current, destination));
            }
            report(new("completed", Total: total, Published: published, Skipped: skipped));
            return 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            report(new("cancelled", current, destination, total, published, skipped));
            return 130;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            report(new("failed", current, destination, total, published, skipped, error.Message));
            return 1;
        }
    }

    private static List<Variant> ReadVariants(byte[] bytes)
    {
        ReadOnlyMemory<byte> content = bytes;
        if (content.Span.StartsWith(Encoding.UTF8.Preamble)) content = content[Encoding.UTF8.Preamble.Length..];
        using var manifest = JsonDocument.Parse(content);
        var items = manifest.RootElement.GetProperty("variants");
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
            throw new InvalidDataException("'variants' must be a nonempty array.");
        var variants = new List<Variant>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items.EnumerateArray())
        {
            var id = item.GetProperty("id").GetString();
            if (!ValidKey(id) || !ids.Add(id!)) throw new InvalidDataException($"Invalid or duplicate variant id '{id}'.");
            var data = item.TryGetProperty("data", out var value) ? value.Clone() : JsonSerializer.SerializeToElement(new { });
            if (data.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"Variant '{id}': 'data' must be an object.");
            var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (item.TryGetProperty("files", out var aliases))
            {
                if (aliases.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"Variant '{id}': 'files' must be an object.");
                foreach (var alias in aliases.EnumerateObject())
                {
                    var path = alias.Value.GetString();
                    if (!ValidKey(alias.Name) || string.IsNullOrWhiteSpace(path) || !files.TryAdd(alias.Name, path))
                        throw new InvalidDataException($"Variant '{id}': invalid or duplicate file alias '{alias.Name}'.");
                }
            }
            variants.Add(new(id!, data, files));
        }
        return variants;
    }

    private static bool ValidKey(string? value) => value is { Length: >= 1 and <= 32 } && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_');

    private static async Task<SortedDictionary<string, Asset>> ReadAssetsAsync(string root, Variant variant, CancellationToken token)
    {
        var assets = new SortedDictionary<string, Asset>(StringComparer.Ordinal);
        foreach (var (alias, path) in variant.Files)
        {
            var fullPath = Path.GetFullPath(path, root);
            var relative = Path.GetRelativePath(root, fullPath);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException($"Variant '{variant.Id}': '{alias}' is outside the variants folder.");
            var extension = Path.GetExtension(fullPath).ToLowerInvariant();
            if (extension is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp"))
                throw new InvalidDataException($"Variant '{variant.Id}': '{alias}' has an unsupported image extension.");
            assets.Add(alias, new(SourceFile(fullPath), extension, await DigestAsync(fullPath, token)));
        }
        return assets;
    }

    private static async Task<bool> IsPublishedAsync(string directory, string id, string fingerprint, CancellationToken token)
    {
        var kind = CheckPath(directory);
        if (kind == null) return false;

        var receiptPath = Path.Combine(directory, ReceiptName);
        var project = Path.Combine(directory, ProjectName);
        var png = Path.Combine(directory, PngName);
        if (kind.Value.HasFlag(FileAttributes.Directory) && IsFile(receiptPath) && IsFile(project) && IsFile(png))
        {
            Receipt? receipt = null;
            try { receipt = JsonSerializer.Deserialize<Receipt>(await ReadBoundedAsync(receiptPath, 4096, token), Json); }
            catch (JsonException) { }
            catch (InvalidDataException) { }
            if (receipt is { Version: ReceiptVersion } && receipt.Id == id && receipt.Fingerprint == fingerprint &&
                receipt.ProjectSha256 == await DigestAsync(project, token) && receipt.PngSha256 == await DigestAsync(png, token))
                return true;
        }
        throw new IOException($"Existing output cannot be verified: '{directory}'. Move it aside before retrying.");
    }

    private static string SourceFile(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!IsFile(fullPath)) throw new FileNotFoundException($"Input file not found: '{fullPath}'.", fullPath);
        return fullPath;
    }

    private static bool IsFile(string path) => CheckPath(path) is { } kind && !kind.HasFlag(FileAttributes.Directory);

    private static FileAttributes? CheckPath(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (parent != null) CheckPath(parent);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"Links are not allowed in batch paths: '{path}'.");
        return attributes;
    }

    private static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
        FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<byte[]> ReadBoundedAsync(string path, int maxBytes, CancellationToken token)
    {
        await using var stream = OpenRead(path);
        if (stream.Length > maxBytes) throw new InvalidDataException($"'{path}' exceeds {maxBytes} bytes.");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, token);
        if (stream.ReadByte() != -1) throw new IOException($"Input changed while reading: '{path}'.");
        return bytes;
    }

    private static async Task<string> DigestAsync(string path, CancellationToken token)
    {
        await using var stream = OpenRead(path);
        return Hex(await SHA256.HashDataAsync(stream, token));
    }

    private static async Task CopyVerifiedAsync(string source, string copy, string expected, CancellationToken token)
    {
        await using (var input = OpenRead(SourceFile(source)))
        await using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            await input.CopyToAsync(output, token);
        if (expected != await DigestAsync(copy, token)) throw new IOException($"Input changed during batch: '{source}'. Retry the command.");
    }

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
}
