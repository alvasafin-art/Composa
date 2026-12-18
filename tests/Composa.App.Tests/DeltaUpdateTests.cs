using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Velopack;
using Velopack.Exceptions;
using Velopack.Locators;
using Velopack.Sources;

namespace Composa.App.Tests;

public class DeltaUpdateTests
{
    [Fact]
    public void Offline_retry_applies_only_to_the_requested_version_and_is_consumed_once()
    {
        var installation = Directory.CreateTempSubdirectory("composa-update-retry-");
        var retry = new UpdateRetry(installation.FullName);
        try
        {
            const string target = "1.3.0-preview.4.studio.19";
            retry.Arm(target);
            Assert.False(retry.Take("1.3.0-preview.4.studio.20"));
            Assert.True(retry.Take(target));
            Assert.False(retry.Take(target));
        }
        finally
        {
            retry.Cancel();
            installation.Delete();
        }
    }

    [Fact]
    public void A_skipped_update_clears_its_offline_retry_request()
    {
        var installation = Directory.CreateTempSubdirectory("composa-update-skip-");
        var retry = new UpdateRetry(installation.FullName);
        try
        {
            retry.Arm("1.3.0-preview.4.studio.19");
            retry.Cancel();
            Assert.Empty(installation.GetFileSystemInfos());
        }
        finally
        {
            retry.Cancel();
            installation.Delete();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_published_recipe_restores_a_deleted_cache_after_an_upgrade(bool changeInstalledFile)
    {
        var installation = Directory.CreateTempSubdirectory("composa-update-recipe-");
        try
        {
            var root = installation.FullName;
            var cache = Path.Combine(root, "packages");
            const string version = "1.3.0-preview.4.studio.20";
            const string channel = "win-x64";
            const string package = $"ComposaStudio-{version}-{channel}-full.nupkg";
            var binary = new byte[] { 10, 42, 100 };
            Directory.CreateDirectory(Path.Combine(root, "current"));
            File.WriteAllText(Path.Combine(root, "portable-baseline.json"),
                """{"Version":"1.3.0-preview.4.studio.19","Package":"old","Entries":[]}""");
            File.WriteAllBytes(Path.Combine(root, "current", "composa.dll"), changeInstalledFile ? [0] : binary);
            var published = JsonSerializer.SerializeToElement(new
            {
                Version = version,
                Package = package,
                Entries = new[]
                {
                    new { Path = "lib/app/composa.dll", Source = "current/composa.dll", Hash = Convert.ToHexString(SHA256.HashData(binary)) }
                }
            });
            var token = TestContext.Current.CancellationToken;
            Assert.False(PortableBaseline.Ensure(root, cache, version, channel, token));

            if (changeInstalledFile)
            {
                Assert.Throws<InvalidDataException>(() => PortableBaseline.Ensure(root, cache, version, channel, token, published));
                Assert.Empty(Directory.GetFiles(cache));
            }
            else
            {
                Assert.True(PortableBaseline.Ensure(root, cache, version, channel, token, published));
                using var zip = ZipFile.OpenRead(Path.Combine(cache, package));
                using var stream = zip.GetEntry("lib/app/composa.dll")!.Open();
                using var data = new MemoryStream();
                stream.CopyTo(data);
                Assert.Equal(binary, data.ToArray());
            }
        }
        finally { installation.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Catch_up_downloads_the_full_package_and_verifies_its_checksum(bool hasBaseline, bool badChecksum)
    {
        var installation = Directory.CreateTempSubdirectory("composa-update-fallback-");
        try
        {
            string packages = Path.Combine(installation.FullName, "packages");
            var running = new ReleaseVersion(1, 0, 0, "");
            var target = new ReleaseVersion(1, 2, 0, "");
            const string channel = "win-x64";
            var downloader = new CatchUpDownloads(badChecksum);
            var baseline = hasBaseline ? new VelopackAsset
            {
                PackageId = "ComposaStudio",
                Version = SemanticVersion.Parse(running.ToString()),
                FileName = "ComposaStudio-1.0.0-win-x64-full.nupkg",
                Type = VelopackAssetType.Full
            } : null;
            if (baseline != null)
            {
                Directory.CreateDirectory(packages);
                File.WriteAllBytes(Path.Combine(packages, baseline.FileName), [1]);
            }
            else
            {
                // A locally modified portable installation cannot reconstruct the original package.
                File.WriteAllBytes(Path.Combine(installation.FullName, "composa.dll"), [0]);
                File.WriteAllText(Path.Combine(installation.FullName, "portable-baseline.json"), """
                    {"Version":"1.0.0","Package":"ComposaStudio-1.0.0-win-x64-full.nupkg",
                    "Entries":[{"Path":"lib/app/composa.dll","Source":"composa.dll","Hash":"old"}]}
                    """);
            }
            var locator = new TestVelopackLocator("ComposaStudio", running.ToString(), packages,
                appDir: null, rootDir: installation.FullName, updateExe: null, channel: channel, localPackage: baseline);
            var source = new DeltaGithubSource(running, channel, downloader);
            var updater = new DeltaUpdates(source, locator);
            var token = TestContext.Current.CancellationToken;

            var latest = await updater.Latest(token);
            Assert.Equal("v" + target, latest?.Tag);
            Assert.Equal(0, downloader.FeedRequests);
            Assert.Empty(downloader.PackageRequests);

            var path = Path.Combine(packages, CatchUpDownloads.FullName);
            if (badChecksum)
            {
                await Assert.ThrowsAsync<ChecksumFailedException>(() => updater.Prepare(target, _ => { }, token));
                Assert.False(File.Exists(path));
                Assert.False(File.Exists(path + ".partial"));
                Assert.True(File.Exists(Path.Combine(packages, baseline!.FileName)));
            }
            else
            {
                var update = await updater.Prepare(target, _ => { }, token);
                Assert.Equal(target.ToString(), update.Version.ToString());
                Assert.Equal(CatchUpDownloads.FullBytes, await File.ReadAllBytesAsync(path, token));
            }
            Assert.Equal([CatchUpDownloads.FullName], downloader.PackageRequests);
        }
        finally { installation.Delete(recursive: true); }
    }

    private sealed class CatchUpDownloads(bool badChecksum) : IFileDownloader
    {
        internal const string FullName = "ComposaStudio-1.2.0-win-x64-full.nupkg";
        internal static readonly byte[] FullBytes = [10, 42, 100];
        internal int FeedRequests { get; private set; }
        internal List<string> PackageRequests { get; } = [];

        public Task<string> DownloadString(string url, IDictionary<string, string>? headers = null, double timeout = 30) =>
            Task.FromResult("""
                [
                  {"tag_name":"v1.3.0","draft":false,"assets":[{"name":"releases.win-arm64.json"}]},
                  {"tag_name":"v1.1.0","draft":false,"assets":[
                    {"name":"releases.win-x64.json","browser_download_url":"https://example.test/1.1.0/feed"}]},
                  {"tag_name":"v1.2.0","draft":false,"assets":[
                    {"name":"releases.win-x64.json","browser_download_url":"https://example.test/1.2.0/feed"},
                    {"name":"ComposaStudio-1.2.0-win-x64-full.nupkg","browser_download_url":"https://example.test/ComposaStudio-1.2.0-win-x64-full.nupkg"}]},
                  {"tag_name":"v1.0.0","draft":false,"assets":[]}
                ]
                """);

        public Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers = null, double timeout = 30)
        {
            FeedRequests++;
            var latest = url.Contains("/1.2.0/");
            var version = latest ? "1.2.0" : "1.1.0";
            var delta = new
            {
                PackageId = "ComposaStudio", Version = version, Type = "Delta", Size = 2,
                FileName = $"ComposaStudio-{version}-win-x64-delta.nupkg"
            };
            object[] assets = latest ? [delta, new
            {
                PackageId = "ComposaStudio", Version = version, Type = "Full", Size = FullBytes.Length,
                FileName = FullName, SHA256 = Convert.ToHexString(SHA256.HashData(badChecksum ? [0, 0, 0] : FullBytes))
            }] : [delta];
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(new { Assets = assets }));
        }

        public Task DownloadFile(string url, string path, Action<int> progress, IDictionary<string, string>? headers = null,
            double timeout = 30, CancellationToken cancelToken = default)
        {
            var name = Path.GetFileName(new Uri(url).AbsolutePath);
            PackageRequests.Add(name);
            Assert.Equal(FullName, name);
            return File.WriteAllBytesAsync(path, FullBytes, cancelToken);
        }
    }
}
