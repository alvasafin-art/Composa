using System.Text.Json;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class SceneLightTests
{
    [Theory]
    [InlineData(ColorDepth.Eight, false)]
    [InlineData(ColorDepth.Sixteen, false)]
    [InlineData(ColorDepth.Eight, true)]
    [InlineData(ColorDepth.Sixteen, true)]
    public void Scene_light_layers_add_their_own_contribution_from_the_unlit_stack(ColorDepth depth, bool gradeBetweenLights)
    {
        const int size = 64;
        var editor = EditorSession.NewCanvas(size, size, new SKColor(77, 77, 77), depth);
        var distances = Enumerable.Repeat(1.5f, size * size).ToArray();
        var normals = Enumerable.Range(0, size * size * 3).Select(i => i % 3 == 2 ? -1f : 0f).ToArray();
        var map = new MoGeMap(size, size, 60, distances, normals);
        var first = Light(0xffff8500);
        editor.ApplySceneDepth(first);
        var lowerLight = editor.ActiveLayer!;
        if (gradeBetweenLights)
            editor.AddAdjustmentLayer(new Composa.Filters.ExposureAdjustment { Exposure = -.45 });

        var second = Light(0xff007dff);
        var preview = second.Preview(before: false);
        using var live = second.RenderGesture(preview, editor.Document.Profile);
        editor.ApplySceneDepth(second);
        var upperLight = editor.ActiveLayer!;
        using var both = editor.Flatten();
        var bothColor = both.GetPixel(32, 32);
        Assert.InRange(Math.Abs(bothColor.Green - live.GetPixel(32, 32).Green), 0, 1);

        var comparison = editor.Document.Clone();
        comparison.Find(upperLight.Id)!.Visible = false;
        using var lowerOnly = DocumentRenderer.Flatten(comparison);
        comparison.Find(lowerLight.Id)!.Visible = false;
        using var neither = DocumentRenderer.Flatten(comparison);
        comparison.Find(upperLight.Id)!.Visible = true;
        using var upperOnly = DocumentRenderer.Flatten(comparison);
        var secondAlone = upperOnly.GetPixel(32, 32).Green - neither.GetPixel(32, 32).Green;
        var secondWithFirst = bothColor.Green - lowerOnly.GetPixel(32, 32).Green;
        Assert.True(secondAlone > 10);
        Assert.InRange(Math.Abs(secondWithFirst - secondAlone), 0, 1);
        Assert.True(bothColor.Red > upperOnly.GetPixel(32, 32).Red);

        if (!gradeBetweenLights)
        {
            comparison.Find(upperLight.Id)!.SceneDepth = second.Effect! with
            {
                Controls = second.Controls with { AdditionalLights = [first.Controls.Light!] }
            };
            using var singleLayer = DocumentRenderer.Flatten(comparison);
            Assert.InRange(Math.Abs(bothColor.Green - singleLayer.GetPixel(32, 32).Green), 0, 1);
        }

        SceneDepthDraft Light(uint color)
        {
            var draft = new SceneDepthDraft(editor, SceneDepthKind.SceneLight, directionalLight: true);
            draft.SetControls(draft.Controls.WithLight(0, draft.Controls.Light! with
                { Color = color, Direction = SKPoint.Empty, Intensity = 1.25f }));
            Assert.True(draft.Adopt(draft.CaptureInput(), map));
            return draft;
        }
    }

    [Fact]
    public void Opposite_normals_receive_different_light_and_an_obstacle_blocks_only_the_beam_behind_it()
    {
        const int width = 288, height = 168;
        var document = new Document(width, height) { Depth = ColorDepth.Sixteen, Profile = RgbProfile.DisplayP3 };
        var image = Pixels.NewWorkingColor(width, height, document.Depth, document.Profile);
        var depth = new float[width * height];
        var normals = new float[width * height * 3];
        using (var canvas = new SKCanvas(image))
        using (var paint = new SKPaint())
        {
            for (var x = 0; x < width; x++)
            {
                var gray = (byte)(x % 6 < 3 ? 101 : 139);
                paint.Color = new SKColor(gray, gray, gray, 166);
                canvas.DrawRect(x, 0, 1, height, paint);
                for (var y = 0; y < height; y++)
                {
                    var at = y * width + x;
                    depth[at] = 1.5f;
                    normals[at * 3 + 2] = x < width / 2 ? -1 : 1;
                }
            }
        }
        var photo = Layer.Raster("Opposite normals · 6 px periodic texture", image);
        document.Layers.Add(photo);
        var controls = new SceneDepthControls { Light = new SceneLightControls
        {
            Intensity = 2.7f, Depth = 0, Area = 1, Position = new(.18f, .5f), Aim = new(.93f, .5f),
            Softness = .24f, Color = 0xfff4e6d6
        } };
        var registration = new SceneDepthRegistration(photo.Id, width, height, width, height, 0,
            LayerTransform.Identity(width, height), .7f, 2.8f);
        var map = new MoGeMap(width, height, 230, depth, normals);
        var light = new SceneDepthEffect(SceneDepthKind.SceneLight, controls, registration, map);
        var layer = new Layer { Kind = LayerKind.Adjustment, Name = "Light", SceneDepth = light };
        document.Layers.Add(layer);
        using var diffuse = DocumentRenderer.Flatten(document);
        var listedFront = Change(diffuse, image, 87, 68, 129, 100);
        var listedBack = Change(diffuse, image, 169, 68, 216, 100);
        Assert.True(listedFront > 13);
        Assert.Equal(0, listedBack);
        var beforeTexture = image.GetPixel(76, 84).Red - image.GetPixel(73, 84).Red;
        var afterTexture = diffuse.GetPixel(76, 84).Red - diffuse.GetPixel(73, 84).Red;
        Assert.InRange(afterTexture / (double)beforeTexture, .87, 1.3);
        Assert.Equal(image.GetPixel(76, 84).Alpha, diffuse.GetPixel(76, 84).Alpha);

        var free = light with { Controls = controls with { Light = controls.Light with { Rays = .92f } } };
        layer.SceneDepth = free;
        using var beam = DocumentRenderer.Flatten(document);
        layer.SceneDepth = free.Paint(new(126, 80), new(126, 88), 10, true);
        using var blocked = DocumentRenderer.Flatten(document);
        var blockedBehind = Change(beam, blocked, 175, 77, 197, 91);
        var leakage = Change(blocked, diffuse, 175, 77, 197, 91);
        var unblockedBefore = Change(beam, blocked, 85, 77, 110, 91);
        var beamOutsideShadow = Change(beam, blocked, 176, 124, 197, 128);
        Assert.True(blockedBehind > 18);
        Assert.Equal(0, leakage);
        Assert.Equal(0, unblockedBefore);
        Assert.InRange(beamOutsideShadow, 0, 3);
        var revised = layer.SceneDepth!.Paint(new(126, 79), new(126, 89), 14, false);
        layer.SceneDepth = revised;
        using var erased = DocumentRenderer.Flatten(document);
        Assert.Equal(beam.GetPixel(187, 84), erased.GetPixel(187, 84));
        layer.SceneDepth = free.Paint(new(126, 80), new(126, 88), 10, true);

        using var safe = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(safe, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            ProjectFile.Write(document, zip);
        safe.Position = 0;
        var reopened = ProjectFile.Read(safe);
        Assert.Equal(ColorDepth.Sixteen, reopened.Depth);
        Assert.Equal(RgbProfile.DisplayP3, reopened.Profile);
        Assert.Equal(layer.SceneDepth.Controls, reopened.Find(layer.Id)!.SceneDepth!.Controls);
        Assert.NotNull(reopened.Find(layer.Id)!.SceneDepth!.Brush);
        using var restored = DocumentRenderer.Flatten(reopened);
        Assert.Equal(blocked.GetPixel(187, 84), restored.GetPixel(187, 84));

        if (Environment.GetEnvironmentVariable("COMPOSA_SCENE_LIGHT_QA") is { } qa)
        {
            ProjectFile.Save(document, Path.Combine(qa, "Calibrated normals · light and obstacle.cmps"));
            Save(image, "calibrated-before.png");
            Save(diffuse, "calibrated-oriented-light.png");
            Save(beam, "calibrated-beam.png");
            Save(blocked, "calibrated-blocked-beam.png");
            File.WriteAllText(Path.Combine(qa, "calibrated-light.json"), JsonSerializer.Serialize(new
            {
                listedFront, listedBack, beforeTexture, afterTexture, contrastRatio = afterTexture / (double)beforeTexture,
                blockedBehind, leakage, unblockedBefore, beamOutsideShadow
            }));
            void Save(SKBitmap bitmap, string file) => ImageFiles.Save(bitmap, Path.Combine(qa, file), ExportFormat.Png);
        }
    }

    private static double Change(SKBitmap a, SKBitmap b, int x0, int y0, int x1, int y1)
    {
        double sum = 0;
        for (var y = y0; y < y1; y++)
        for (var x = x0; x < x1; x++) sum += a.GetPixel(x, y).Red - b.GetPixel(x, y).Red;
        return sum / ((x1 - x0) * (y1 - y0));
    }
}
