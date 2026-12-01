using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace Composa.App;

/// <summary>Identity and local update source of the Windows scene geometry preview.</summary>
internal static class SceneGeometryChannel
{
    public const string PackageId = "ComposaSceneDepth";
    public const string Channel = "scene-geometry-win-x64";
    public const string Branch = "codex/scene-geometry-preview";
    public const string Title = "Composa · Depth Wide Bands";
    public static bool Enabled => UpdateCheck.Channel == UpdateChannel.SceneGeometryPreview;

    public static string Commit => Metadata("SceneDepthCommit");
    public static string ShortCommit => Commit.Length >= 8 ? Commit[..8] : Commit;
    public static string Change => Metadata("SceneDepthChange");
    public static string WindowTitle => $"{Title} {AppInfo.Version} · {ShortCommit}";
    public static string SourceDirectory => Metadata("SceneDepthFeed");
    public static string Identity => $"Канал: {Branch}\nВерсия: {AppInfo.Version}\nКоммит: {ShortCommit}\n{Change}";
    public static string RecoveryText => $"Полный portable ZIP этого канала доступен в {SourceDirectory}.";

    public static AppPaths.Folders Profile(string applicationDirectory)
    {
        var binaryDirectory = new DirectoryInfo(applicationDirectory);
        var portableRoot = binaryDirectory.Name.Equals("current", StringComparison.OrdinalIgnoreCase)
            ? binaryDirectory.Parent!.FullName : binaryDirectory.FullName;
        var profile = Path.Combine(portableRoot, "profile");
        return new AppPaths.Folders(Path.Combine(profile, "config"), Path.Combine(profile, "cache"));
    }

    public static string PipePrefix(string prefix)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(AppPaths.Config.ToUpperInvariant()));
        return $"{prefix}-depth-{Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant()}";
    }

    internal static bool ShapedVersion(SemanticVersion version)
        => version.Major == 1 && version.Minor == 0 && version.Patch == 0
        && version.ToString().StartsWith("1.0.0-depth.", StringComparison.Ordinal)
        && int.TryParse(version.ToString()["1.0.0-depth.".Length..], out var sequence) && sequence > 0;

    internal static bool IsOwnAsset(VelopackAsset asset)
    {
        if (asset.PackageId != PackageId || !ShapedVersion(asset.Version)) return false;
        var suffix = asset.Type switch
        {
            VelopackAssetType.Full => "full",
            VelopackAssetType.Delta => "delta",
            _ => "",
        };
        return suffix.Length != 0 && asset.FileName == $"{PackageId}-{asset.Version}-{Channel}-{suffix}.nupkg";
    }

    private static string Metadata(string name) => typeof(SceneGeometryChannel).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == name)?.Value ?? "";
}

internal sealed class SceneGeometryFileSource(string directory) : IUpdateSource, IReleaseSource
{
    private sealed record Publication(string PackageId, string Channel, string Branch, string Version,
        string Commit, string Change, string Notes, string Portable, string PortableSha256);

    private async Task<(Publication Release, VelopackAssetFeed Feed)> Read()
    {
        if (!Path.IsPathFullyQualified(directory))
            throw new InvalidDataException("Локальная папка тестового канала не задана.");
        var index = Path.Combine(directory, $"releases.{SceneGeometryChannel.Channel}.json");
        using var stream = new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, true);
        using var reader = new StreamReader(stream);
        var json = await reader.ReadToEndAsync();
        using var doc = JsonDocument.Parse(json);
        var release = doc.RootElement.GetProperty("Publication").Deserialize<Publication>()
            ?? throw new InvalidDataException("Публикация тестового канала неполна.");
        var feed = VelopackAssetFeed.FromJson(json);
        if (release.Channel != SceneGeometryChannel.Channel || release.PackageId != SceneGeometryChannel.PackageId
            || release.Branch != SceneGeometryChannel.Branch
            || !Hex(release.Commit, 40) || !Hex(release.PortableSha256, 64)
            || release.Notes != $"{SceneGeometryChannel.PackageId}-{release.Version}-notes.txt"
            || release.Portable != $"{SceneGeometryChannel.PackageId}-{release.Version}-win-x64-Portable.zip"
            || feed.Assets.Length == 0
            || feed.Assets.Any(a => !SceneGeometryChannel.IsOwnAsset(a) || a.Size <= 0 || !Hex(a.SHA256, 64))
            || feed.Assets.Where(a => a.Type == VelopackAssetType.Full).MaxBy(a => a.Version)?.Version.ToString() != release.Version)
            throw new InvalidDataException("Индекс не соответствует пакету или тестовому каналу сцены.");
        return (release, feed);
    }

    public async Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel,
        Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
    {
        if (appId != SceneGeometryChannel.PackageId || channel != SceneGeometryChannel.Channel)
            throw new InvalidDataException("Запрошен другой пакет или канал.");
        return (await Read()).Feed;
    }

    public async Task<ReleaseInfo?> Latest(CancellationToken cancel)
    {
        var (release, _) = await Read().WaitAsync(cancel);
        var notes = new Uri(Path.Combine(directory, release.Notes)).AbsoluteUri;
        return new ReleaseInfo(release.Version, notes, true, release.Change, release.Commit[..8]);
    }

    public async Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset asset, string localFile,
        Action<int> progress, CancellationToken cancelToken = default)
    {
        if (!SceneGeometryChannel.IsOwnAsset(asset) || asset.Type != VelopackAssetType.Delta)
            throw new InvalidOperationException("Для этой копии нет подходящей дельты. " + SceneGeometryChannel.RecoveryText);
        try
        {
            using var source = new FileStream(Path.Combine(directory, asset.FileName), FileMode.Open,
                FileAccess.Read, FileShare.Read, 131072, true);
            if (source.Length != asset.Size) throw new InvalidDataException("Размер дельты не совпадает.");
            using var target = new FileStream(localFile, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var bytes = new byte[131072];
            long total = 0;
            for (var count = await source.ReadAsync(bytes, cancelToken); count != 0;
                count = await source.ReadAsync(bytes, cancelToken))
            {
                hash.AppendData(bytes, 0, count);
                await target.WriteAsync(bytes.AsMemory(0, count), cancelToken);
                total += count;
                progress((int)(100 * total / asset.Size));
            }
            if (total != asset.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(asset.SHA256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Контрольная сумма дельты SHA-256 не совпадает.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new IOException($"Не удалось прочитать дельту. {error.Message} Можно повторить загрузку. {SceneGeometryChannel.RecoveryText}", error);
        }
    }

    private static bool Hex(string? value, int length) => value?.Length == length && value.All(Uri.IsHexDigit);
}
