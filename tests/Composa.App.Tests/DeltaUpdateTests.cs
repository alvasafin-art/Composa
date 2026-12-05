using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Velopack;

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

    [Fact]
    public async Task Full_download_fallback_is_refused_before_contacting_GitHub()
    {
        var source = new DeltaGithubSource(preview: true);
        var full = new VelopackAsset { Type = VelopackAssetType.Full };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            source.DownloadReleaseEntry(null!, full, "unused", _ => { }, TestContext.Current.CancellationToken));
    }
}
