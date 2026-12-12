using System.Buffers.Binary;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Composa.AI;
using Composa.IO;

namespace Composa.App.AI;

internal sealed record ComfyModelDownload(string Name, string Type, string Base, string SavePath, string Filename,
    Uri Source, string? Sha256 = null)
{
    internal string Identifier => SavePath is "default" || !SavePath.Contains('/') ? Filename :
        SavePath[(SavePath.IndexOf('/') + 1)..] + "/" + Filename;
}

internal static class ComfyModelInstallation
{
    private const string CatalogUrl = "https://raw.githubusercontent.com/Comfy-Org/ComfyUI-Manager/main/model-list.json";
    private static readonly HttpClient Downloads = new() { Timeout = Timeout.InfiniteTimeSpan };
    private const string ZImageSource = "https://huggingface.co/Comfy-Org/Z-Image-Turbo/resolve/7506e836db5ae7c461e66f153c8aa6aa0058a2c2/split_files/";

    internal static ComfyModelDownload? KnownDownload(WorkflowModelSlot slot, string file)
    {
        const string krea = "Comfy-Org/Krea-2/resolve/588feaf955b08b9ac4723eeb751752ab045dba71/";
        const string ideogram = "ideogram-ai/Ideogram-4.6-dev-Comfy/resolve/d93b2476272e07ca999f8931ed950b7d8691c2ac/";
        if (slot.EngineId is "ideogram-4.6-dev" or "krea-2-turbo")
        {
            var (repo, sha) = (slot.EngineId, slot.Kind, file) switch
            {
                ("ideogram-4.6-dev", EngineAssetKind.DiffusionModel, "ideogram_4.6_int8_convrot.safetensors") =>
                    (ideogram, "065b12b2ccd96cf7a79a89d8bb8bd932e7fd756b24ed249c980d1a712042d5af"),
                ("ideogram-4.6-dev", EngineAssetKind.TextEncoder, "qwen3vl_8b_int8_convrot.safetensors") =>
                    ("Comfy-Org/Qwen-Image-2.1/resolve/aacf31a6d48e707f352ecba714cee0680da3479b/", "8bfd0f6e12abf2d2d697ecc888e5e90b0d6741d6708f05799f53afa560452e8f"),
                ("ideogram-4.6-dev", EngineAssetKind.Vae, "flux2-vae.safetensors") =>
                    ("Comfy-Org/Flux-2-Klein-9B/resolve/1138ce884c8e977cdacacbe779784fec4426bb3f/split_files/", "868fe7b343cc8f3a19dbcfcafbc3d5f888802be3f89bd81b65b3621a066ce8f3"),
                ("krea-2-turbo", EngineAssetKind.DiffusionModel, "krea2_turbo_int8_convrot.safetensors") =>
                    (krea, "8e4eeda70dd5037ab1ba2bef6b417f9f901e26093117cf397f741fc1fdaaf3f1"),
                ("krea-2-turbo", EngineAssetKind.TextEncoder, "qwen3vl_4b_fp8_scaled.safetensors") =>
                    (krea, "54bd5144df0bbc25dd6ccadfcb826b521445a1b06ae5a42570bdd2974ca87094"),
                ("krea-2-turbo", EngineAssetKind.Vae, "qwen_image_vae.safetensors") =>
                    (krea, "a70580f0213e67967ee9c95f05bb400e8fb08307e017a924bf3441223e023d1f"),
                _ => (null, null)
            };
            return repo == null ? null : new(file, Category(slot.Kind), slot.EngineId, "default", file,
                new Uri("https://huggingface.co/" + repo + Category(slot.Kind) + "/" + file), sha);
        }
        if (slot.EngineId != "z-image-turbo") return null;
        var (type, hash) = (slot.Kind, file) switch
        {
            (EngineAssetKind.DiffusionModel, "z_image_turbo_bf16.safetensors") =>
                ("diffusion_model", "2407613050b809ffdff18a4ac99af83ea6b95443ecebdf80e064a79c825574a6"),
            (EngineAssetKind.TextEncoder, "qwen_3_4b.safetensors") =>
                ("text_encoders", "6c671498573ac2f7a5501502ccce8d2b08ea6ca2f661c458e708f36b36edfc5a"),
            (EngineAssetKind.Vae, "ae.safetensors") =>
                ("vae", "afc8e28272cd15db3919bacdb6918ce9c1ed22e96cb12c4d5ed0fba823529e38"),
            _ => (null, null)
        };
        return type == null ? null : new(file, type, "Z-Image", "default", file,
            new Uri(ZImageSource + Category(slot.Kind) + "/" + file), hash);
    }

    internal static string Category(EngineAssetKind kind) => kind switch
    {
        EngineAssetKind.Checkpoint => "checkpoints",
        EngineAssetKind.DiffusionModel => "diffusion_models",
        EngineAssetKind.TextEncoder => "text_encoders",
        EngineAssetKind.Vae => "vae",
        EngineAssetKind.Lora => "loras",
        EngineAssetKind.Upscaler => "upscale_models",
        _ => "background_removal"
    };

    internal static async Task<ComfyModelDownload> FindAsync(WorkflowModelSlot slot, string identifier, CancellationToken token)
    {
        if (KnownDownload(slot, identifier) is { } known) return known;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        request.CancelAfter(TimeSpan.FromSeconds(25));
        using var catalog = await Downloads.GetFromJsonAsync<JsonDocument>(CatalogUrl, request.Token).ConfigureAwait(false);
        return Find(catalog!.RootElement, slot, identifier) ??
            throw new IOException($"No matching safetensors download is listed in ComfyUI Manager for {identifier}.");
    }

    internal static ComfyModelDownload? Find(JsonElement catalog, WorkflowModelSlot slot, string identifier)
    {
        var category = Category(slot.Kind);
        var requested = identifier.Replace('\\', '/');
        if (!requested.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) || !SegmentsAreSafe(requested))
            return null;
        if (!catalog.TryGetProperty("models", out var entries) || entries.ValueKind != JsonValueKind.Array) return null;
        var candidates = new List<ComfyModelDownload>();
        foreach (var entry in entries.EnumerateArray())
        {
            var filename = Text(entry, "filename");
            if (filename != requested.Split('/')[^1]) continue;
            var location = Text(entry, "save_path");
            var type = Text(entry, "type");
            var root = location == "default" ? type.ToLowerInvariant() switch
            {
                "checkpoint" => "checkpoints",
                "unet" or "diffusion_model" => "diffusion_models",
                "clip" => "text_encoders",
                "lora" => "loras",
                "upscale" => "upscale_models",
                var other => other
            } : location.Split('/')[0];
            if (root != category || !(location == "default" || SegmentsAreSafe(location))) continue;
            if (!Uri.TryCreate(Text(entry, "url"), UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Host is not ("huggingface.co" or "github.com" or "raw.githubusercontent.com")) continue;
            var candidate = new ComfyModelDownload(Text(entry, "name"), type, Text(entry, "base"), location, filename, uri);
            if (requested.Contains('/') && candidate.Identifier != requested) continue;
            candidates.Add(candidate);
        }
        var unique = candidates.DistinctBy(entry => (entry.Source, entry.Identifier)).ToArray();
        return unique.Length == 1 ? unique[0] : null;
    }

    internal static async Task InstallLocalAsync(LocalComfyInstallation installation, WorkflowModelSlot slot,
        ComfyModelDownload model, IProgress<TransferProgress>? progress, CancellationToken token, string? readToken = null)
    {
        var folder = await installation.ModelFolderAsync(Category(slot.Kind), token).ConfigureAwait(false);
        var path = Path.Combine(folder, model.Identifier.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(path)) { await VerifyModel(path, model.Sha256, token).ConfigureAwait(false); return; }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var stage = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, model.Source);
            if (!string.IsNullOrWhiteSpace(readToken) && model.Source.Scheme == "https" && model.Source.IsDefaultPort
                && model.Source.IdnHost == "huggingface.co" && model.Source.AbsolutePath.StartsWith("/ideogram-ai/Ideogram-4.6-dev-Comfy/resolve/", StringComparison.Ordinal))
                request.Headers.Authorization = new("Bearer", readToken.Trim());
            using var response = await Downloads.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength;
            if (length is { } size && new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace < size)
                throw new IOException("There is not enough space in the selected ComfyUI model library.");
            await using (var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await TransferProgress.CopyAsync(input, output, "Downloading the ComfyUI model…", length, progress, token)
                    .ConfigureAwait(false);
            if (length is { } expected && new FileInfo(stage).Length != expected)
                throw new InvalidDataException("The model download is incomplete.");
            await VerifyModel(stage, model.Sha256, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(stage, path);
        }
        finally { File.Delete(stage); }
    }

    // Only a pinned primary weight in our own portable tree is eligible. Keep shared encoders and VAEs.
    internal static string? ManagedWeight(LocalComfyInstallation install, WorkflowModelSlot slot)
    {
        if (slot.Kind != EngineAssetKind.DiffusionModel || KnownDownload(slot, slot.Default)?.Sha256 == null ||
            install != ManagedComfy.Installation || install.ExtraConfig != null) return null;
        var root = Path.GetFullPath(ManagedComfy.Folder);
        var path = Path.GetFullPath(Path.Combine(install.Models, Category(slot.Kind), slot.Default));
        if (!File.Exists(path) || !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        for (string? part = path; part != null && part.Length >= root.Length; part = Path.GetDirectoryName(part))
            if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint)) return null;
        return path;
    }

    internal static async Task RemoveManagedWeight(LocalComfyInstallation install, WorkflowModelSlot slot, CancellationToken token)
    {
        var path = ManagedWeight(install, slot) ?? throw new IOException("The managed model path changed.");
        await VerifyModel(path, KnownDownload(slot, slot.Default)!.Sha256, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (path != ManagedWeight(install, slot)) throw new IOException("The managed model path changed.");
        File.Delete(path);
    }

    private static async Task VerifyModel(string path, string? sha256, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        if (sha256 != null)
        {
            var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
            if (actual != sha256) throw new InvalidDataException("The model did not match its SHA-256 checksum.");
            return;
        }
        var prefix = new byte[8];
        await file.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt64LittleEndian(prefix);
        if (length == 0 || length > 16_000_000 || (long)length >= file.Length - prefix.Length)
            throw new InvalidDataException("The download is not a complete safetensors model.");
        var header = new byte[(int)length];
        await file.ReadExactlyAsync(header, token).ConfigureAwait(false);
        using var json = JsonDocument.Parse(header);
        long end = -1;
        foreach (var tensor in json.RootElement.EnumerateObject())
        {
            if (tensor.Name == "__metadata__") continue;
            if (!tensor.Value.TryGetProperty("data_offsets", out var offsets) ||
                offsets.ValueKind != JsonValueKind.Array || offsets.GetArrayLength() != 2 ||
                !offsets[0].TryGetInt64(out var start) || !offsets[1].TryGetInt64(out var next) || start < 0 || next < start)
                throw new InvalidDataException("The safetensors header has invalid tensor offsets.");
            end = Math.Max(end, next);
        }
        if (end != file.Length - file.Position)
            throw new InvalidDataException("The download is not a complete safetensors model.");
    }

    private static bool SegmentsAreSafe(string path) => path.Split('/').All(part =>
        part.Length != 0 && part is not ("." or "..") && part.Trim().TrimEnd('.') == part &&
        !part.Any(c => char.IsControl(c) || "\\:*?\"<>|".Contains(c)));

    private static string Text(JsonElement json, string key) =>
        json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
