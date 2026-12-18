using System.Text.Json;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;
using Velopack.Sources;

namespace Composa.App;

/// <summary>Finds Studio packages and supplies the release history needed to build delta updates.</summary>
internal sealed class DeltaGithubSource(ReleaseVersion running, string channel, IFileDownloader? downloader = null)
    : GithubSource("https://github.com/" + AppInfo.GitHubRepository, null, running.IsPreRelease, downloader)
{
    protected override async Task<GithubRelease[]> GetReleases(bool includePrereleases)
    {
        var releases = await ReadReleases(CancellationToken.None).ConfigureAwait(false);
        var target = releases.FirstOrDefault(r => CanInstall(r.Version, r.Release, includePrereleases));
        if (target.Release == null) return [];
        // A stable client can use intermediate preview patches on the way to a stable target.
        return releases.Where(r => r.Version.CompareTo(target.Version) <= 0 &&
            r.Release.Assets.Any(a => a.Name == $"releases.{channel}.json")).Select(r => r.Release).ToArray();
    }

    internal async Task<ReleaseInfo?> Latest(CancellationToken cancel)
    {
        var releases = await ReadReleases(cancel).ConfigureAwait(false);
        var target = releases.FirstOrDefault(r => CanInstall(r.Version, r.Release, Prerelease));
        if (target.Release == null) return null;
        return new ReleaseInfo("v" + target.Version, AppInfo.ReleasesUrl + "/tag/v" + target.Version,
            target.Version.IsPreRelease || target.Release.Prerelease);
    }

    private bool CanInstall(ReleaseVersion version, GithubRelease release, bool preview) =>
        (preview || (!version.IsPreRelease && !release.Prerelease)) &&
        release.Assets.Any(a => a.Name == $"releases.{channel}.json") &&
        release.Assets.Any(a => a.Name == $"ComposaStudio-{version}-{channel}-full.nupkg");

    private async Task<(ReleaseVersion Version, GithubRelease Release)[]> ReadReleases(CancellationToken cancel)
    {
        // The standard source reads only ten releases, which drops intermediate patches for infrequent users.
        var result = new List<(ReleaseVersion Version, GithubRelease Release)>();
        for (int page = 1; ; page++)
        {
            cancel.ThrowIfCancellationRequested();
            var url = $"https://api.github.com/repos/{AppInfo.GitHubRepository}/releases?per_page=100&page={page}";
            var json = await Downloader.DownloadString(url, GetRequestHeaders("application/vnd.github+json"), timeout: 0.25)
                .WaitAsync(cancel).ConfigureAwait(false);
            using var releases = JsonDocument.Parse(json);
            var reachedInstalled = false;
            foreach (var item in releases.RootElement.EnumerateArray())
            {
                if (item.GetProperty("draft").GetBoolean() || !ReleaseVersion.TryParse(item.GetProperty("tag_name").GetString(), out var version)) continue;
                if (version.CompareTo(running) == 0) reachedInstalled = true;
                if (version.CompareTo(running) > 0)
                    result.Add((version, item.Deserialize<GithubRelease>()!));
            }
            if (reachedInstalled || releases.RootElement.GetArrayLength() < 100) break;
        }
        return result.OrderByDescending(r => r.Version).ToArray();
    }

    internal async Task<JsonElement> Baseline(string version, CancellationToken cancellation)
    {
        var url = $"{AppInfo.ReleasesUrl}/download/v{Uri.EscapeDataString(version)}/releases.{Uri.EscapeDataString(channel)}.json";
        using var client = new HttpClient
        {
            MaxResponseContentBufferSize = 2 * 1024 * 1024,
            Timeout = TimeSpan.FromSeconds(15)
        };
        using var response = await client.GetAsync(url, cancellation).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return default;
        response.EnsureSuccessStatusCode();
        using var feed = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false));
        return feed.RootElement.TryGetProperty("PortableBaseline", out var baseline) ? baseline.Clone() : default;
    }
}

internal sealed class DeltaUpdates(DeltaGithubSource source, IVelopackLocator locator)
    : UpdateManager(source, new UpdateOptions { MaximumDeltasBeforeFallback = int.MaxValue }, locator), IReleaseSource
{
    private UpdateRetry Retry => new(Locator.RootAppDir!);

    public static DeltaUpdates? ForInstallation()
    {
        if (!OperatingSystem.IsWindows() || UpdateCheck.Channel == UpdateChannel.Managed) return null;
        var locator = VelopackLocator.Current;
        if (!ReleaseVersion.TryParse(locator.CurrentlyInstalledVersion?.ToString(), out var running)) return null;
        return new DeltaUpdates(new DeltaGithubSource(running, locator.Channel ?? "win"), locator);
    }

    public async Task<ReleaseInfo?> Latest(CancellationToken cancel)
    {
        var version = UpdatePendingRestart?.Version ?? CurrentVersion!;
        var latest = await source.Latest(cancel).ConfigureAwait(false);
        if (latest != null && SemanticVersion.Parse(latest.Tag[1..]) > version) return latest;
        return new ReleaseInfo("v" + version, AppInfo.ReleasesUrl + "/tag/v" + version, version.IsPrerelease);
    }

    public async Task<VelopackAsset> Prepare(ReleaseVersion expected, Action<int> progress, CancellationToken cancel)
    {
        if (UpdatePendingRestart is {} ready && ready.Version.ToString() == expected.ToString()) return ready;
        await TryRestoreBaseline(cancel).ConfigureAwait(false);
        var update = await CheckForUpdatesAsync().WaitAsync(cancel).ConfigureAwait(false);
        if (update?.TargetFullRelease.Version.ToString() != expected.ToString())
            throw new InvalidOperationException(Locale.T("The release has changed. Check for updates again."));
        if (update!.BaseRelease?.Version != CurrentVersion)
            update = new UpdateInfo(update.TargetFullRelease, false);
        cancel.ThrowIfCancellationRequested();
        // Velopack falls back to the published full package if patches are missing, larger than
        // the full package, or fail to apply. It verifies the download before staging it.
        await DownloadUpdatesAsync(update, progress, cancelToken: cancel).ConfigureAwait(false);
        return update.TargetFullRelease;
    }

    private async Task TryRestoreBaseline(CancellationToken cancel)
    {
        if (Locator.GetLatestLocalFullPackage()?.Version != CurrentVersion &&
            Locator.RootAppDir is { } root && Locator.PackagesDir is { } packages && CurrentVersion is { } current)
        {
            try
            {
                var version = current.ToString();
                var restored = await Task.Run(() => PortableBaseline.Ensure(root, packages, version, Channel, cancel), cancel)
                    .ConfigureAwait(false);
                if (!restored)
                {
                    var recipe = await source.Baseline(version, cancel).ConfigureAwait(false);
                    if (recipe.ValueKind == JsonValueKind.Object)
                        await Task.Run(() => PortableBaseline.Ensure(root, packages, version, Channel, cancel, recipe), cancel)
                            .ConfigureAwait(false);
                }
            }
            catch (Exception error) when (!cancel.IsCancellationRequested && error is
                (IOException or UnauthorizedAccessException or HttpRequestException or JsonException
                or InvalidDataException or FormatException or OperationCanceledException))
            {
                Log.Warn(error, "Could not restore the local delta baseline.");
            }
        }
    }

    internal void RestartForInstall(VelopackAsset update, bool allowRetry, string[]? args = null)
    {
        if (Locator.PackagesDir is not { } packages || !File.Exists(Path.Combine(packages, update.FileName)))
            throw new InvalidOperationException(Locale.T("The downloaded update is missing. Check for updates and download the changes again."));

        WaitExitThenApplyUpdates(update, silent: false, restart: true, restartArgs: args);
        if (allowRetry)
        {
            try { Retry.Arm(update.Version.ToString()); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Log.Warn(error, "Could not record the offline update retry."); }
        }
    }

    internal bool RetryOnLaunch(VelopackAsset pending, string[] args)
    {
        try
        {
            if (!Retry.Take(pending.Version.ToString())) return false;
            RestartForInstall(pending, allowRetry: false, args);
            return true;
        }
        catch (FileNotFoundException) { return false; } // No user-authorized retry.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            Log.Warn(error, "Could not retry the staged update at launch.");
            return false;
        }
    }

    internal void CancelOfflineRetry()
    {
        try { Retry.Cancel(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Log.Warn(error, "Could not clear the offline update retry."); }
    }

    protected override void CleanPackagesExcept(string? assetToKeep)
    {
        if (assetToKeep == null) return;
        if (File.Exists(assetToKeep)) base.CleanPackagesExcept(assetToKeep);
        else
        {
            // Preserve the installed baseline after a failed transfer, but free the incomplete download.
            try { File.Delete(assetToKeep + ".partial"); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Log.Warn(error, "Could not clean up the incomplete update."); }
        }
    }
}
