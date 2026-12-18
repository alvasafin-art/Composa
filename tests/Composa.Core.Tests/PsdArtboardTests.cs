using Composa.Editing;
using Composa.IO.Psd;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public class PsdArtboardTests
{
    [Theory]
    [InlineData("photoshop-type.psd", "White card", 0, 0, 0xffffffffu, 240, 25, true)]
    [InlineData("photoshop-offset.psd", "Colored card", -75, -35, 0xff235a9bu, -260, -275, false)]
    public void Photoshop_artboards_round_trip_with_local_geometry_background_and_editable_layers(
        string fixture, string firstName, int x, int y, uint color, int secondX, int secondY, bool hasText)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Artboards", fixture);
        var imported = PsdImport.Load(path, DocumentLimits.DocumentPixelBudget, preserveProfile: true);
        var original = imported.ToDocument();
        Assert.Equal(2, original.Artboards.Count);
        var first = Assert.Single(original.Artboards, board => board.Name == firstName);
        var second = Assert.Single(original.Artboards, board => board.Name == "Transparent banner");
        Assert.Equal(SKRectI.Create(x, y, 180, 120), first.Bounds);
        Assert.Equal(new SKColor(color), first.Background);
        Assert.Equal(SKRectI.Create(secondX, secondY, 220, 150), second.Bounds);
        Assert.Null(second.Background);
        if (hasText)
            foreach (var board in original.Artboards)
            {
                Assert.Contains(board.Contents.AllLayers().Where(layer => layer.Text != null).Select(layer => layer.Text!.Text.TrimEnd()),
                    text => text == "Editable " + board.Name);
                Assert.Contains(board.Contents.AllLayers(), layer => layer.Name == "Editable pixels " + board.Name && layer.Pixels != null);
            }

        // Exercise the same project snapshot used by Save and Save As, including the inactive area.
        var session = new EditorSession(original);
        using var encoded = new MemoryStream();
        PsdExport.Write(session.CaptureProject(), encoded);
        var bytes = encoded.ToArray();
        var reopened = PsdImport.Load(bytes, DocumentLimits.DocumentPixelBudget, preserveProfile: true).ToDocument();
        Assert.Equal(original.Surfaces.Count, reopened.Surfaces.Count);
        foreach (var (before, after) in original.Surfaces.Zip(reopened.Surfaces))
        {
            Assert.Equal(before.IsPasteboard, after.IsPasteboard);
            if (!before.IsPasteboard)
            {
                Assert.Equal(before.Name, after.Name);
                Assert.Equal(before.Bounds, after.Bounds);
                Assert.Equal(before.Background, after.Background);
                using var wanted = DocumentRenderer.Flatten(before.Contents);
                using var actual = DocumentRenderer.Flatten(after.Contents);
                Assert.Equal(wanted.Pixels, actual.Pixels);
            }
            Assert.Equal(before.Contents.AllLayers().Select(layer => (layer.Name, layer.Kind, layer.Text?.Text, layer.Bounds)),
                after.Contents.AllLayers().Select(layer => (layer.Name, layer.Kind, layer.Text?.Text, layer.Bounds)));
        }
        if (Environment.GetEnvironmentVariable("COMPOSA_PSD_ARTBOARD_ROUNDTRIP") is { } output)
            File.WriteAllBytes(Path.Combine(output, "composa-" + fixture), bytes);
    }

    [Fact]
    public void Artboard_background_round_trip_keeps_high_precision_color_samples()
    {
        var session = EditorSession.NewCanvas(8, 8, null, ColorDepth.Sixteen, "Board");
        session.SetArtboard("Board", SKRectI.Create(0, 0, 8, 8), new SKColor(130, 50, 230));
        session.ConvertColorProfile(Composa.ColorManagement.RgbProfile.DisplayP3, flatten: false);
        var source = session.CaptureProject();

        using var encoded = new MemoryStream();
        PsdExport.Write(source, encoded);
        var reopened = PsdImport.Load(encoded.ToArray(), DocumentLimits.DocumentPixelBudget, preserveProfile: true).ToDocument();
        using var before = DocumentRenderer.Flatten(source.Artboards[0].Contents);
        using var after = DocumentRenderer.Flatten(reopened.Artboards[0].Contents);
        var expected = new PixelBuffer(before).Read(4, 4);
        var actual = new PixelBuffer(after).Read(4, 4);
        for (var channel = 0; channel < 4; channel++)
            Assert.InRange(Math.Abs(expected[channel] - actual[channel]), 0, 1f / ushort.MaxValue);
    }

    [Fact]
    public void Psd_artboards_reject_mixed_depth_instead_of_silently_reducing_precision()
    {
        var session = new EditorSession(new Document(16, 16));
        session.AddArtboard("Second", SKRectI.Create(20, 0, 16, 16));
        var project = session.CaptureProject();
        project.Artboards[1].Contents.Depth = ColorDepth.Sixteen;
        using var stream = new MemoryStream();
        Assert.Throws<PsdException>(() => PsdExport.Write(project, stream));
        Assert.Equal(0, stream.Length);
    }
}
