using Velopack;
using Velopack.Logging;
using Velopack.Sources;
using System.Text.Json;

namespace Composa.App;

/// <summary>The release feed supplies metadata for full packages, but only patches can cross the network.</summary>
internal sealed class DeltaGithubSource(bool preview)
    : GithubSource("https://github.com/" + AppInfo.GitHubRepository, null, preview)
{
    protected override async Task<GithubRelease[]> GetReleases(bool includePrereleases)
    {
        // The standard source reads only ten releases, which drops intermediate patches for infrequent users.
        var result = new List<(ReleaseVersion Version, GithubRelease Release)>();
        ReleaseVersion.TryParse(AppInfo.Version, out var running);
        for (int page = 1; ; page++)
        {
            var url = $"https://api.github.com/repos/{AppInfo.GitHubRepository}/releases?per_page=100&page={page}";
            var json = await Downloader.DownloadString(url, GetRequestHeaders("application/vnd.github+json"));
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
        // Build one chronological patch chain. A stable client may need intermediate patches, but
        // must only be offered a stable target. Discard everything newer than that target here.
        var targets = result.Where(r => includePrereleases || (!r.Release.Prerelease && !r.Version.IsPreRelease)).ToArray();
        if (targets.Length == 0) return [];
        var latest = targets.MaxBy(r => r.Version).Version;
        return result.Where(r => r.Version.CompareTo(latest) <= 0).Select(r => r.Release).ToArray();
    }

    internal async Task<JsonElement> Baseline(string version, string channel, CancellationToken cancellation)
    {
        var url = $"{AppInfo.ReleasesUrl}/download/v{Uri.EscapeDataString(version)}/releases.{Uri.EscapeDataString(channel)}.json";
        using var client = new HttpClient { MaxResponseContentBufferSize = 2 * 1024 * 1024 };
        using var response = await client.GetAsync(url, cancellation).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return default;
        response.EnsureSuccessStatusCode();
        using var feed = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false));
        return feed.RootElement.TryGetProperty("PortableBaseline", out var baseline) ? baseline.Clone() : default;
    }

    public override Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry, string localFile,
        Action<int> progress, CancellationToken cancelToken)
    {
        if (releaseEntry.Type != VelopackAssetType.Delta)
            throw new InvalidOperationException("A verified incremental update is unavailable. Try again later or open the release notes for installation options.");
        return base.DownloadReleaseEntry(logger, releaseEntry, localFile, progress, cancelToken);
    }
}

internal sealed class DeltaUpdates(IUpdateSource source) : UpdateManager(source, new UpdateOptions { MaximumDeltasBeforeFallback = int.MaxValue }), IReleaseSource
{
    private UpdateRetry Retry => new(Locator.RootAppDir!);

    public static DeltaUpdates? ForInstallation()
    {
        if (!OperatingSystem.IsWindows() || UpdateCheck.Channel == UpdateChannel.Managed) return null;
        var updater = new DeltaUpdates(new DeltaGithubSource(ReleaseVersion.TryParse(AppInfo.Version, out var v) && v.IsPreRelease));
        return updater.IsInstalled ? updater : null;
    }

    public async Task<ReleaseInfo?> Latest(CancellationToken cancel)
    {
        var update = await CheckForUpdatesAsync().WaitAsync(cancel);
        var version = update?.TargetFullRelease.Version ?? UpdatePendingRestart?.Version ?? CurrentVersion!;
        return new ReleaseInfo("v" + version, AppInfo.ReleasesUrl + "/tag/v" + version, version.IsPrerelease);
    }

    public async Task<VelopackAsset> Prepare(ReleaseVersion expected, Action<int> progress, CancellationToken cancel)
    {
        if (UpdatePendingRestart is {} ready && ready.Version.ToString() == expected.ToString()) return ready;
        if (Locator.GetLatestLocalFullPackage()?.Version != CurrentVersion &&
            Locator.RootAppDir is { } root && Locator.PackagesDir is { } packages && CurrentVersion is { } current)
        {
            var version = current.ToString();
            var restored = await Task.Run(() => PortableBaseline.Ensure(root, packages, version, Channel, cancel), cancel);
            if (!restored && Source is DeltaGithubSource github)
            {
                var recipe = await github.Baseline(version, Channel, cancel);
                if (recipe.ValueKind == JsonValueKind.Object)
                    await Task.Run(() => PortableBaseline.Ensure(root, packages, version, Channel, cancel, recipe), cancel);
            }
        }
        var update = await CheckForUpdatesAsync().WaitAsync(cancel);
        if (update?.TargetFullRelease.Version.ToString() != expected.ToString())
            throw new InvalidOperationException("The release has changed. Check for updates again.");
        if (Locator.GetLatestLocalFullPackage()?.Version != CurrentVersion)
            throw new InvalidOperationException(Locale.T("The package for this installed version is missing. Restore its original installer or portable ZIP, then retry."));
        if (update!.BaseRelease?.Version != CurrentVersion || update.DeltasToTarget.Length == 0)
            throw new InvalidOperationException(Locale.T("There is no incremental update to this release. See the release notes for installation options."));
        await DownloadUpdatesAsync(update, progress, cancelToken: cancel);
        return update.TargetFullRelease;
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
        // Velopack also cleans up after a failed transfer. Keep the installed baseline for retries.
        if (assetToKeep != null && File.Exists(assetToKeep)) base.CleanPackagesExcept(assetToKeep);
    }
}
