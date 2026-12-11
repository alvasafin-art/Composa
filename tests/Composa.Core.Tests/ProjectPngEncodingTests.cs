using System.IO.Compression;
using System.Text.Json;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public class ProjectPngEncodingTests
{
    [Theory]
    [InlineData(ColorDepth.Eight, "sRGB")]
    [InlineData(ColorDepth.Eight, "P3")]
    [InlineData(ColorDepth.Eight, "RGB1998")]
    [InlineData(ColorDepth.Sixteen, "sRGB")]
    [InlineData(ColorDepth.Sixteen, "P3")]
    [InlineData(ColorDepth.Sixteen, "RGB1998")]
    public void Lossless_project_encoding_matches_the_previous_encoder_for_RGBA_ICC_masks_and_shared_pixels(ColorDepth depth, string space)
    {
        var profile = space == "P3" ? RgbProfile.DisplayP3 : space == "RGB1998" ? RgbProfile.Rgb1998 : RgbProfile.Srgb;
        using var pixels = Pixels.NewWorkingColor(83, 67, depth, profile);
        using var mask = Pixels.NewMask(83, 67);
        var values = new PixelBuffer(pixels); var alpha = mask.GetPixelSpan();
        for (var y = 0; y < 67; y++)
        for (var x = 0; x < 83; x++)
        {
            var a = ((x * 117 + y * 1987) & 65535) / 65535f;
            values.Write(x, y, new((.2f + x / 1024f) * a, (.3f + y / 1024f) * a, .1f * a, a));
            alpha[y * mask.RowBytes + x] = (byte)((x + y * 17) & 255);
        }
        var original = pixels.Bytes; var originalMask = mask.Bytes;
        var layer = Layer.Raster("RGBA", pixels); layer.Mask = mask;
        var document = new Document(100, 80) { Depth = depth, Profile = profile };
        document.InsertAboveActive(layer); document.InsertAboveActive(Layer.Raster("Shared", pixels));
        using var candidate = new MemoryStream(); ProjectFile.WriteWithStableTimestamps(document, candidate); candidate.Position = 0;
        using var legacy = new MemoryStream();
        using (var input = new ZipArchive(candidate, ZipArchiveMode.Read, leaveOpen: true))
        {
            using var manifestStream = input.GetEntry("manifest.json")!.Open(); using var manifest = JsonDocument.Parse(manifestStream);
            var colorName = "images/" + manifest.RootElement.GetProperty("layers")[0].GetProperty("imageFile").GetString();
            Assert.Equal(2, input.Entries.Count(e => e.FullName.StartsWith("images/")));
            using var zip = new ZipArchive(legacy, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var entry in input.Entries)
            {
                var copy = zip.CreateEntry(entry.FullName, CompressionLevel.NoCompression); copy.LastWriteTime = entry.LastWriteTime;
                using var output = copy.Open();
                if (entry.FullName == colorName)
                {
                    // The original CMPS writer called this exact default codec path.
                    using var encoded = pixels.Encode(SKEncodedImageFormat.Png, 90)!;
                    ImageProfiles.WritePng(output, encoded.AsSpan(), profile.IccBytes(), 72);
                }
                else { using var data = entry.Open(); data.CopyTo(output); }
            }
        }
        candidate.Position = 0; legacy.Position = 0;
        var actual = ProjectFile.Read(candidate); var expected = ProjectFile.Read(legacy);
        Assert.Equal(depth, actual.Depth); Assert.Equal(profile.IccBytes(), actual.Profile.IccBytes());
        Assert.Equal(expected.Layers[0].Pixels!.Bytes, actual.Layers[0].Pixels!.Bytes);
        Assert.Equal(expected.Layers[0].Mask!.Bytes, actual.Layers[0].Mask!.Bytes);
        Assert.Equal(mask.Bytes, actual.Layers[0].Mask!.Bytes);
        Assert.Equal(profile.IccBytes(), Pixels.ProfileOf(actual.Layers[0].Pixels!).IccBytes());
        Assert.Same(actual.Layers[0].Pixels, actual.Layers[1].Pixels);
        Assert.Equal(original, pixels.Bytes); Assert.Equal(originalMask, mask.Bytes);

        var session = new EditorSession(document);
        var changed = Pixels.Clone(pixels); new PixelBuffer(changed).Write(27, 31, new(.1f, .4f, .2f, .8f)); Pixels.Invalidate(changed);
        session.Apply("Local edit", () => layer.Pixels = changed);
        using var edited = new MemoryStream(); ProjectFile.Write(document.Clone(), edited); edited.Position = 0;
        var reopened = ProjectFile.Read(edited);
        using var reference = changed.Encode(SKEncodedImageFormat.Png, 90)!;
        using var referenceStream = reference.AsStream(); using var decoded = ImageFiles.Load(referenceStream, "old.png", preserveProfile: true);
        Assert.Equal(decoded.Bytes, reopened.Layers[0].Pixels!.Bytes);
        Assert.Same(pixels, document.Layers[1].Pixels);
        session.Undo(); Assert.Same(pixels, session.Document.Layers[0].Pixels);
        session.Redo(); Assert.Same(changed, session.Document.Layers[0].Pixels);
    }

    [Fact]
    public void Large_RGB16_fast_path_keeps_every_native_sample_and_ICC_against_the_old_encoder()
    {
        using var pixels = Pixels.NewWorkingColor(4096, 2049, ColorDepth.Sixteen, RgbProfile.DisplayP3);
        using (var canvas = new SKCanvas(pixels))
        using (var shader = SKShader.CreateLinearGradient(new(0, 0), new(4096, 2049), [new SKColor(21, 65, 190, 91), new SKColor(220, 99, 30, 233)], null, SKShaderTileMode.Clamp))
        using (var paint = new SKPaint { Shader = shader }) canvas.DrawRect(7, 11, 4070, 2020, paint);
        var document = new Document(4096, 2049) { Depth = ColorDepth.Sixteen, Profile = RgbProfile.DisplayP3 };
        document.InsertAboveActive(Layer.Raster("Large", pixels));
        using var encoded = pixels.Encode(SKEncodedImageFormat.Png, 90)!;
        using var old = encoded.AsStream(); using var expected = ImageFiles.Load(old, "old.png", preserveProfile: true);
        using var archive = new MemoryStream(); ProjectFile.WriteWithStableTimestamps(document, archive); archive.Position = 0;
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read); var image = zip.Entries.Single(e => e.FullName.StartsWith("images/"));
        using var data = image.Open(); using var seekable = new MemoryStream(); data.CopyTo(seekable); seekable.Position = 0;
        using var actual = ImageFiles.Load(seekable, "new.png", preserveProfile: true);
        Assert.True(expected.GetPixelSpan().SequenceEqual(actual.GetPixelSpan()), "PNG samples differ from the previous codec");
        Assert.Equal(RgbProfile.DisplayP3.IccBytes(), Pixels.ProfileOf(actual).IccBytes());
        Assert.Equal(SKColorType.RgbaF32, actual.ColorType);
        using var repeated = new MemoryStream(); ProjectFile.WriteWithStableTimestamps(document.Clone(), repeated);
        Assert.Equal(archive.ToArray(), repeated.ToArray());
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failed_or_cancelled_replacement_preserves_the_destination_and_removes_the_temporary_file(bool cancel)
    {
        var path = Path.Combine(Path.GetTempPath(), $"composa-codec-{Guid.NewGuid():N}.cmps");
        var session = EditorSession.NewCanvas(73, 61, SKColors.CornflowerBlue);
        var sentinel = new byte[] { 1, 7, 19, 63 };
        try
        {
            File.WriteAllBytes(path, sentinel);
            void Fail() { if (cancel) throw new OperationCanceledException(); throw new IOException("Injected replacement failure"); }
            if (cancel) Assert.Throws<OperationCanceledException>(() => ProjectFile.Save(session.Document, path, Fail));
            else Assert.Throws<IOException>(() => ProjectFile.Save(session.Document, path, Fail));
            Assert.Equal(sentinel, File.ReadAllBytes(path));
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".tmp-*"));
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel(); using var stream = new MemoryStream();
            Assert.Throws<OperationCanceledException>(() => ProjectFile.WriteWithStableTimestamps(session.Document, stream, cancelled.Token));
        }
        finally { TempFiles.Delete(path); }
    }
}
