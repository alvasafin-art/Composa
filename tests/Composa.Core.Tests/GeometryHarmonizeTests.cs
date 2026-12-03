using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class GeometryHarmonizeTests
{
    [Fact]
    public void Soft_cast_stops_at_the_perspective_face_and_respects_a_translucent_receiver_mask()
    {
        const int width = 300, height = 220;
        var document = new Document(width, height) { Depth = ColorDepth.Sixteen, Profile = RgbProfile.DisplayP3 };
        var ground = Pixels.NewWorkingColor(width, height, document.Depth, document.Profile);
        ground.Erase(new SKColor(202, 169, 117));
        var receiverMask = Pixels.NewMask(width, height, 255);
        using (var canvas = new SKCanvas(receiverMask))
        {
            using var half = new SKPaint { Color = SKColors.White.WithAlpha(128), BlendMode = SKBlendMode.Src };
            canvas.DrawRect(122, 0, 24, height, half);
            half.Color = SKColors.Transparent;
            canvas.DrawRect(146, 0, 16, height, half);
        }
        var receiver = Layer.Raster("Tabletop with transparent edge detail", ground);
        receiver.Mask = receiverMask;
        document.Layers.Add(receiver);

        var pixels = Pixels.NewWorkingColor(66, 97, document.Depth, document.Profile);
        using (var canvas = new SKCanvas(pixels))
        {
            using var paint = new SKPaint { Color = new SKColor(122, 188, 209, 134), IsAntialias = true };
            canvas.DrawOval(SKRect.Create(66, 96), paint);
            paint.Color = new SKColor(39, 128, 155, 240);
            canvas.DrawOval(new SKRect(8, 6, 58, 96), paint);
        }
        var caster = Layer.Raster("Vase with a semi-transparent rim", pixels, 62, 79);
        document.Layers.Add(caster);
        document.SetActive(caster.Id);
        var editor = new EditorSession(document);
        var draft = new GeometryHarmonizeDraft(editor, caster, receiver);
        var face = new MockupQuad(new(38, 77), new(165, 77), new(183, 181), new(20, 181));
        var target = (draft.Settings with
        {
            Plane = face, First = new(79, 172), Second = new(109, 172),
            Cast = new(.9f, 6, 0xff2a1c16), Contact = new(.85f, 3, 0xff2a1c16)
        }).WithEnd(new(214, 98));
        draft.Set(target);
        var timer = Stopwatch.StartNew();
        var finite = draft.RenderFinal(draft.Settings);
        var renderMs = timer.Elapsed.TotalMilliseconds;
        var continuous = draft.RenderFinal(draft.Settings with { Coverage = ShadowReceiver.Continuous });
        using var clippedAlpha = Coverage(finite.Cast!);
        using var fullAlpha = Coverage(continuous.Cast!);
        var outside = 0;
        var translucentRatios = new List<double>();
        var transparent = 0;
        var opaque = 0;
        for (var y = 86; y < 159; y++)
        for (var x = 112; x < 250; x++)
        {
            var unclipped = fullAlpha.GetPixel(x, y).Alpha;
            if (unclipped < 30) continue;
            var clipped = clippedAlpha.GetPixel(x, y).Alpha;
            if (x > 185) { outside++; Assert.Equal(0, clipped); }
            if (x is >= 125 and <= 142) translucentRatios.Add(clipped / (double)unclipped);
            if (x is >= 148 and <= 159) { transparent++; Assert.Equal(0, clipped); }
            if (x < 120 && clipped > 26) opaque++;
        }
        Assert.True(outside > 40, $"Only {outside} shadow pixels reach beyond the table.");
        Assert.True(transparent > 40);
        Assert.True(opaque > 40);
        Assert.NotEmpty(translucentRatios);
        Assert.InRange(translucentRatios.Average(), .46, .54);
        using var contactAlpha = Coverage(finite.Contact!);
        Assert.True(contactAlpha.GetPixel(80, 172).Alpha > 45);
        Assert.True(draft.Apply(draft.Settings, finite));
        Assert.Same(pixels, editor.Document.Find(caster.Id)!.Pixels);
        Assert.Equal(2, editor.Document.Layers.Count(layer => layer.ShadowOwner == caster.Id));
        editor.Undo();
        Assert.Equal(2, editor.Document.Layers.Count);
        editor.Redo();
        Assert.Equal(4, editor.Document.Layers.Count);

        var evidence = Environment.GetEnvironmentVariable("COMPOSA_GEOMETRIC_HARMONIZE_QA");
        using var project = new MemoryStream();
        using (var zip = new ZipArchive(project, ZipArchiveMode.Create, leaveOpen: true))
            ProjectFile.Write(editor.Document, zip);
        project.Position = 0;
        var loaded = ProjectFile.Read(project);
        Assert.Equal(RgbProfile.DisplayP3, loaded.Profile);
        Assert.Equal(ColorDepth.Sixteen, loaded.Depth);
        var restored = loaded.Find(caster.Id)!;
        Assert.Equal(draft.Settings, restored.GeometryHarmonize);
        var edgePixels = 0;
        for (var y = 0; y < pixels.Height; y++)
        for (var x = 0; x < pixels.Width; x++)
        {
            var original = pixels.GetPixel(x, y);
            var roundTrip = restored.Pixels!.GetPixel(x, y);
            Assert.Equal(original.Alpha, roundTrip.Alpha);
            Assert.InRange(Math.Abs(original.Red - roundTrip.Red), 0, 1);
            Assert.InRange(Math.Abs(original.Green - roundTrip.Green), 0, 1);
            Assert.InRange(Math.Abs(original.Blue - roundTrip.Blue), 0, 1);
            if (original.Alpha is > 0 and < 230) edgePixels++;
        }
        Assert.True(edgePixels > 150);
        using var clippedComposite = DocumentRenderer.Flatten(loaded);
        Assert.Equal(ground.GetPixel(192, 114), clippedComposite.GetPixel(192, 114));
        if (evidence == null) return;
        Directory.CreateDirectory(evidence);
        File.WriteAllBytes(Path.Combine(evidence, "Small tabletop · finite receiver.cmps"), project.ToArray());
        ImageFiles.Save(clippedComposite, Path.Combine(evidence, "table-finite.png"), ExportFormat.Png);
        var extension = draft.Preview(draft.Settings with { Coverage = ShadowReceiver.Continuous }, DocumentLimits.MaxSide);
        using var continuousComposite = DocumentRenderer.Flatten(extension);
        ImageFiles.Save(continuousComposite, Path.Combine(evidence, "table-continuous.png"), ExportFormat.Png);
        ImageFiles.Save(clippedAlpha, Path.Combine(evidence, "table-finite-alpha.png"), ExportFormat.Png);
        ImageFiles.Save(fullAlpha, Path.Combine(evidence, "table-continuous-alpha.png"), ExportFormat.Png);
        File.WriteAllText(Path.Combine(evidence, "table-edge.json"),
            JsonSerializer.Serialize(new { outside, transparent, opaque, partialCount = translucentRatios.Count,
                partialMaskMean = translucentRatios.Average(), edgePixels, renderMs, documentDepth = 16, icc = "Display P3" }));
        return;

        SKBitmap Coverage(Layer layer)
        {
            using var rgba = DocumentRenderer.RenderLayers(document, [layer], document.Bounds);
            var alpha = Pixels.NewMask(width, height);
            using var canvas = new SKCanvas(alpha);
            canvas.DrawImage(Pixels.ImageOf(rgba), 0, 0);
            return alpha;
        }
    }
}
