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
    // Pin the exact upstream revisions. Substitutes keep their real file names in server preferences.
    internal sealed record Weight(EngineAssetKind Kind, long Bytes, string Path, string Sha, bool Gated);
    internal static readonly IReadOnlyDictionary<string, Weight> Weights = new Dictionary<string, Weight>
    {
        ["flux3-image-klein-int8-convrot.safetensors"] = new(EngineAssetKind.DiffusionModel, 5827874779L,
            "black-forest-labs/flux-3-image-klein-comfy/resolve/09192d1abae1e57e1a2fcbc5b701cd1d9e2abd51/diffusion_models/flux3-image-klein-int8-convrot.safetensors",
            "847d8933548afd93df4af2cac2498e70891bf28d9dae06d695f536992e168fe2", true),
        ["flux-2-klein-9b-fp8.safetensors"] = new(EngineAssetKind.DiffusionModel, 9433061528L,
            "black-forest-labs/FLUX.2-klein-9b-fp8/resolve/4d7225e69b516f7dc74779d1f6602abbe6ab4647/flux-2-klein-9b-fp8.safetensors",
            "865ba09f5b4c3cbd3468a4bd3acb9fcb2f8740c54317482f0bcd4ed1d3655cee", true),
        ["qwen_3_8b_fp8mixed.safetensors"] = new(EngineAssetKind.TextEncoder, 8664848742L,
            "Comfy-Org/Flux-2-Klein-9B/resolve/1138ce884c8e977cdacacbe779784fec4426bb3f/split_files/text_encoders/qwen_3_8b_fp8mixed.safetensors",
            "abad16806e0cbabc54e0325d6565847443fe396d5f0be38bb3cd3fe75a1201d6", false),
        ["flux2-vae.safetensors"] = new(EngineAssetKind.Vae, 336211292L,
            "Comfy-Org/Flux-2-Klein-9B/resolve/1138ce884c8e977cdacacbe779784fec4426bb3f/split_files/vae/flux2-vae.safetensors",
            "868fe7b343cc8f3a19dbcfcafbc3d5f888802be3f89bd81b65b3621a066ce8f3", false),
        ["qwen_image_2.1_turbo_int8_convrot.safetensors"] = new(EngineAssetKind.DiffusionModel, 7256787829L,
            "Comfy-Org/Qwen-Image-2.1/resolve/aacf31a6d48e707f352ecba714cee0680da3479b/diffusion_models/qwen_image_2.1_turbo_int8_convrot.safetensors",
            "8144a0182964aa8403ad6dbc011db837304167d235161b9aabaa8532e967314c", false),
        ["qwen3vl_8b_int8_convrot.safetensors"] = new(EngineAssetKind.TextEncoder, 9350798360L,
            "Comfy-Org/Qwen-Image-2.1/resolve/aacf31a6d48e707f352ecba714cee0680da3479b/text_encoders/qwen3vl_8b_int8_convrot.safetensors",
            "8bfd0f6e12abf2d2d697ecc888e5e90b0d6741d6708f05799f53afa560452e8f", false),
        ["texture_fix_vae_for_qwen_image_2.1_bf16.safetensors"] = new(EngineAssetKind.Vae, 675509688L,
            "madebyollin/texture-fix-vae-for-qwen-image-2.1/resolve/9a10df811f183323e4e94d255c18add1924ce340/texture_fix_vae_for_qwen_image_2.1_bf16.safetensors",
            "36f56608b02077a50a08ea3dbcdb88351298ceba49948f41f9f87186378e6908", false),
        ["z_image_bf16.safetensors"] = new(EngineAssetKind.DiffusionModel, 12309866400L,
            "Comfy-Org/Z-Image/resolve/94d47a468ec820d29a5dc09d4642539d76d49542/split_files/diffusion_models/z_image_bf16.safetensors",
            "996a67d3ff666946b1c25cbc16d1b1918b6cc0ac166309e23fe3b3d830263dee", false),
        ["qwen_3_4b.safetensors"] = new(EngineAssetKind.TextEncoder, 8044982048L,
            "Comfy-Org/Z-Image/resolve/94d47a468ec820d29a5dc09d4642539d76d49542/split_files/text_encoders/qwen_3_4b.safetensors",
            "6c671498573ac2f7a5501502ccce8d2b08ea6ca2f661c458e708f36b36edfc5a", false),
        ["ae.safetensors"] = new(EngineAssetKind.Vae, 335304388L,
            "Comfy-Org/Z-Image/resolve/94d47a468ec820d29a5dc09d4642539d76d49542/split_files/vae/ae.safetensors",
            "afc8e28272cd15db3919bacdb6918ce9c1ed22e96cb12c4d5ed0fba823529e38", false),
        ["z_image_turbo_bf16.safetensors"] = new(EngineAssetKind.DiffusionModel, 12309866400L,
            "Comfy-Org/Z-Image-Turbo/resolve/6fc90a3b1b653e935a0d175e260736de25b84df5/split_files/diffusion_models/z_image_turbo_bf16.safetensors",
            "2407613050b809ffdff18a4ac99af83ea6b95443ecebdf80e064a79c825574a6", false),
        ["krea2_turbo_int8_convrot.safetensors"] = new(EngineAssetKind.DiffusionModel, 13492686496L,
            "Comfy-Org/Krea-2/resolve/588feaf955b08b9ac4723eeb751752ab045dba71/diffusion_models/krea2_turbo_int8_convrot.safetensors",
            "8e4eeda70dd5037ab1ba2bef6b417f9f901e26093117cf397f741fc1fdaaf3f1", false),
        ["qwen3vl_4b_fp8_scaled.safetensors"] = new(EngineAssetKind.TextEncoder, 5242467968L,
            "Comfy-Org/Krea-2/resolve/588feaf955b08b9ac4723eeb751752ab045dba71/text_encoders/qwen3vl_4b_fp8_scaled.safetensors",
            "54bd5144df0bbc25dd6ccadfcb826b521445a1b06ae5a42570bdd2974ca87094", false),
        ["qwen_image_vae.safetensors"] = new(EngineAssetKind.Vae, 253806246L,
            "Comfy-Org/Krea-2/resolve/588feaf955b08b9ac4723eeb751752ab045dba71/vae/qwen_image_vae.safetensors",
            "a70580f0213e67967ee9c95f05bb400e8fb08307e017a924bf3441223e023d1f", false),
        ["ideogram_4.6_int8_convrot.safetensors"] = new(EngineAssetKind.DiffusionModel, 9588217306L,
            "ideogram-ai/Ideogram-4.6-dev-Comfy/resolve/d93b2476272e07ca999f8931ed950b7d8691c2ac/diffusion_models/ideogram_4.6_int8_convrot.safetensors",
            "065b12b2ccd96cf7a79a89d8bb8bd932e7fd756b24ed249c980d1a712042d5af", true),
        ["seedvr2_7b_int8_convrot.safetensors"] = new(EngineAssetKind.DiffusionModel, 8334897976L,
            "Comfy-Org/SeedVR2/resolve/a31b4bb015e3c4c5e0f518cfbe071c808e3929ce/diffusion_models/seedvr2_7b_int8_convrot.safetensors",
            "5aa0d25fc9d35e449b659d0c9a5dcb22e2a4fa04032101b95a39da42b32c1be6", false),
        ["seedvr2_ema_vae_fp16.safetensors"] = new(EngineAssetKind.Vae, 501324814L,
            "Comfy-Org/SeedVR2/resolve/a31b4bb015e3c4c5e0f518cfbe071c808e3929ce/vae/seedvr2_ema_vae_fp16.safetensors",
            "20678548f420d98d26f11442d3528f8b8c94e57ee046ef93dbb7633da8612ca1", false),
        ["4x-UltraSharpV2.safetensors"] = new(EngineAssetKind.Upscaler, 139792588L,
            "Kim2091/UltraSharpV2/resolve/2d1db39ff692c111da92112d49f833e4ad7035ae/4x-UltraSharpV2.safetensors",
            "2b5db674aa8f3864a696dccd1d07d7cc0500fbf220f35044cd30eee9a7f971a7", false),
        ["birefnet_v2_cod_bf16.safetensors"] = new(EngineAssetKind.BackgroundRemoval, 624812706L,
            "Comfy-Org/BiRefNet-v2/resolve/cdde562a53680d340ea4ce19dd645c9b4d5079ea/background_removal/birefnet_v2_cod_bf16.safetensors",
            "ed154cac39f6b67e54da65934902d79d15c414bdd056cb57e03cae8bbc256842", false),
        ["birefnet-matting.safetensors"] = new(EngineAssetKind.BackgroundRemoval, 884878856L,
            "ZhengPeng7/BiRefNet-matting/resolve/eccde0a8cbdce7ac5fecfeb06340fe7b949e85d9/model.safetensors",
            "a9875de5b1e6c8eb5fdaa8c727a82927ce442cdc87ba3abee6a77e6fa46c25bb", false),
        ["birefnet_v2_dis5k_bf16.safetensors"] = new(EngineAssetKind.BackgroundRemoval, 624812706L,
            "Comfy-Org/BiRefNet-v2/resolve/cdde562a53680d340ea4ce19dd645c9b4d5079ea/background_removal/birefnet_v2_dis5k_bf16.safetensors",
            "173c6334faa6e6622a08fbc7ecc69187ccf797323006be9cd51aae31d85a18e1", false),
        ["birefnet_v2_hrsod_bf16.safetensors"] = new(EngineAssetKind.BackgroundRemoval, 624812706L,
            "Comfy-Org/BiRefNet-v2/resolve/cdde562a53680d340ea4ce19dd645c9b4d5079ea/background_removal/birefnet_v2_hrsod_bf16.safetensors",
            "4381665909516655f8c9c12b0182e044f0f24824a6a2ef0ec70ce34c8c6e0ee0", false),
        ["birefnet_v2_lite_dis5k_bf16.safetensors"] = new(EngineAssetKind.BackgroundRemoval, 70840762L,
            "Comfy-Org/BiRefNet-v2/resolve/cdde562a53680d340ea4ce19dd645c9b4d5079ea/background_removal/birefnet_v2_lite_dis5k_bf16.safetensors",
            "a48ac78f2032585406560961102e9a217d424c80649ebc737a42d5c09dbc212a", false),
        ["4x_NMKD-Siax_200k.pth"] = new(EngineAssetKind.Upscaler, 66957746L,
            "gemasai/4x_NMKD-Siax_200k/resolve/6a21e0d6db5fe699873c9d1a6ae05c7dfe038171/4x_NMKD-Siax_200k.pth",
            "560424d9f68625713fc47e9e7289a98aabe1d744e1cd6a9ae5a35e9957fd127e", false),
    };

    internal static string PortableFile(string name) => name switch
    {
        "flux-2-klein-9b_int8_convrot.safetensors" => "flux-2-klein-9b-fp8.safetensors",
        "flux3_image_klein_sd_int8_convrot.safetensors" => "flux3-image-klein-int8-convrot.safetensors",
        "birefnet.safetensors" => "birefnet_v2_dis5k_bf16.safetensors",
        _ => name
    };

    internal static ComfyModelDownload? KnownDownload(WorkflowModelSlot slot, string file)
    {
        if (!Weights.TryGetValue(file, out var weight) || weight.Kind != slot.Kind) return null;
        return new(file, Category(slot.Kind), slot.EngineId, "default", file,
            new Uri("https://huggingface.co/" + weight.Path), weight.Sha);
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
                && model.Source.IdnHost == "huggingface.co" && Weights.TryGetValue(model.Filename, out var weight) && weight.Gated &&
                model.Source == new Uri("https://huggingface.co/" + weight.Path))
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
