using System.IO.Compression;
using System.Security.Cryptography;
using Composa.Vision;

namespace Composa.Core.Tests;

public class LocalModelStoreTests
{
    private sealed record Fixture(string FileName, byte[] Data) : OnnxModel(
        FileName, FileName, FileName, Convert.ToHexStringLower(SHA256.HashData(Data)),
        Data.Length, "MIT", "", "", "");

    [Fact]
    public async Task An_old_full_package_restores_verified_weights_and_rejects_a_same_size_bad_copy()
    {
        var root = Path.Combine(Path.GetTempPath(), "composa-model-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var a = new Fixture("test-legacy-" + Guid.NewGuid().ToString("N") + ".onnx", [5, 2, 7, 9]);
        var b = new Fixture("test-corrupt-" + Guid.NewGuid().ToString("N") + ".onnx", [5, 2, 7, 9]);
        try
        {
            using var package = new MemoryStream();
            using (var archive = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var good = archive.CreateEntry("lib/app/models/" + a.File).Open()) good.Write(a.Data);
                using (var bad = archive.CreateEntry("lib/app/models/" + b.File).Open()) bad.Write(new byte[b.Bytes]);
            }
            package.Position = 0;
            await LocalModelStore.ImportAsync([a, b], [], [package], root, CancellationToken.None);
            Assert.True(a.Verify(Path.Combine(root, a.File)));
            Assert.False(File.Exists(Path.Combine(root, b.File)));
            Assert.Empty(Directory.EnumerateFiles(root, "*.part"));
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root)) File.Delete(file);
            Directory.Delete(root);
        }
    }
}
