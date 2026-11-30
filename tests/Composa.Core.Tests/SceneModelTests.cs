using System.IO.Compression;
using System.Text.Json;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class SceneModelTests
{
    [Fact]
    public void Rejects_corrupt_container_before_any_asset_is_created()
    {
        using var input = new MemoryStream(new byte[40]);
        Assert.Throws<InvalidDataException>(() => SceneModelAsset.Read(input, input.Length));
    }

    [Fact]
    public async Task Glb_projects_real_sidefaces_and_reopens_with_an_embedded_texture_and_photo_depth()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_SCENE_MODEL_QA") is not { } qa) return;
        const int w = 640, h = 480;
        var asset = await SceneModelAsset.OpenAsync(Path.Combine(qa, "inputs", "Orient 23.glb"));
        Assert.Equal(28, asset.Triangles);
        Assert.Equal(6, asset.Materials);
        Assert.Equal(2, asset.Textures);
        await Assert.ThrowsAsync<InvalidDataException>(() => SceneModelAsset.OpenAsync(Path.Combine(qa, "inputs", "truncated.glb")));
        await Assert.ThrowsAsync<InvalidDataException>(() => SceneModelAsset.OpenAsync(Path.Combine(qa, "inputs", "unsupported.glb")));

        var depth = new float[w * h];
        var normals = new float[w * h * 3];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                depth[y * w + x] = y > h * .515 ? Math.Clamp(4 * h * .20f / (y + .5f - h * .5f), .5f, 12) : 12;
                normals[(y * w + x) * 3 + 1] = -1;
            }
        var map = new MoGeMap(w, h, 602, depth, normals);
        var document = new Document(w, h) { Depth = ColorDepth.Sixteen, Profile = RgbProfile.Srgb };
        var settings = new SceneModelControls
        {
            Position = new(.51f, .70f),
            FloorPoint = new(.51f, .70f),
            FloorDepth = 4,
            Size = .34f,
            Shadow = 0,
            Occlude = false
        };
        var effect = new SceneModelEffect(asset, settings, map, w, h);
        var shapeColors = new Dictionary<int, (int Coral, int Jade, int Transparent, int Partial)>();
        foreach (var angle in new[] { 0, 35, -35 })
        {
            using var model = SceneModelRenderer.Render(effect with { Controls = settings with { Yaw = angle } }, document, w, h, interactive: false);
            using var frame = Full(model);
            ShapeColors(frame, angle);
            Save(frame, $"composa-geometry-{angle}.png");
        }
        Assert.True(shapeColors[35].Coral > shapeColors[0].Coral + 1050);
        Assert.True(shapeColors[-35].Jade > shapeColors[0].Jade + 1050);
        Assert.True(shapeColors[0].Transparent > 1000);
        Assert.True(shapeColors[0].Partial > 50);

        using var floor = SceneModelRenderer.Render(effect with { Controls = settings with { Yaw = 35, Shadow = .6f, Softness = 3 } }, document, w, h, false);
        using var withShadow = Full(floor);
        Save(withShadow, "composa-floor-35.png");
        using var withoutShadow = ImageFiles.Load(Path.Combine(qa, "composa-geometry-35.png"));
        var shadow = 0;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                if (withoutShadow.GetPixel(x, y).Alpha <= 6 && withShadow.GetPixel(x, y).Alpha >= 12) shadow++;
        Assert.True(shadow > 120, $"Only {shadow} pixels show the cast shadow.");

        var occupied = (float[])depth.Clone();
        for (var y = 160; y < 300; y++)
            for (var x = 291; x < 333; x++) occupied[y * w + x] = 2.1f;
        var obstructed = effect with { Map = new MoGeMap(w, h, 602, occupied, normals), Controls = settings with { Occlude = true } };
        using var unoccludedShape = SceneModelRenderer.Render(effect, document, w, h, false);
        using var occludedShape = SceneModelRenderer.Render(obstructed, document, w, h, false);
        using var unoccluded = Full(unoccludedShape);
        using var occluded = Full(occludedShape);
        var blocked = 0;
        for (var y = 160; y < 300; y++)
            for (var x = 291; x < 333; x++)
                if (unoccluded.GetPixel(x, y).Alpha > 100 && occluded.GetPixel(x, y).Alpha == 0) blocked++;
        Assert.True(blocked > 1800, $"Depth rejected only {blocked} model pixels");
        Save(occluded, "composa-analytic-occluded.png");

        var backdrop = Pixels.NewWorkingColor(w, h, ColorDepth.Sixteen, RgbProfile.DisplayP3);
        backdrop.Erase(new SKColor(182, 177, 163));
        document.Profile = RgbProfile.DisplayP3;
        document.Layers.Add(Layer.Raster("Calibrated photo", backdrop));
        var owner = new EditorSession(document);
        var draft = new SceneModelDraft(owner, asset, "Orient 23");
        Assert.True(draft.Adopt(draft.Capture(), map));
        draft.Set(settings);
        var layer = draft.Bake(draft.Controls, DocumentLimits.MaxSide, false);
        Assert.True(draft.Apply(layer));
        owner.Undo();
        Assert.Null(owner.Document.Find(layer.Id));
        owner.Redo();
        Assert.NotNull(owner.Document.Find(layer.Id));
        using var before = owner.Flatten();
        owner.Document.SceneCamera = new(new SceneCameraSettings
        {
            Scene = new SceneCameraPose { Anchor = new(.51f, .70f), Yaw = 31 }
        }, map, w, h, owner.Revision);
        using var moved = owner.Flatten();

        var sourceColors = CountColors(before);
        var movedColors = CountColors(moved);
        Assert.True(Math.Abs(movedColors.Coral - sourceColors.Coral) + Math.Abs(movedColors.Jade - sourceColors.Jade) > 550);
        Save(moved, "composa-shared-camera.png");
        var path = Path.Combine(qa, "Calibrated GLB and camera.cmps");
        ProjectFile.Save(owner.Document, path);
        using (var zip = ZipFile.OpenRead(path))
        {
            var embedded = Assert.Single(zip.Entries, p => p.Name.EndsWith(".glb", StringComparison.Ordinal));
            using var stream = embedded.Open();
            using var captured = new MemoryStream();
            stream.CopyTo(captured);
            Assert.Equal(asset.Data.ToArray(), captured.ToArray());
        }
        var loaded = ProjectFile.Load(path);
        Assert.Equal(RgbProfile.DisplayP3, loaded.Profile);
        Assert.Equal(ColorDepth.Sixteen, loaded.Depth);
        Assert.Equal(settings, loaded.Find(layer.Id)!.SceneModel!.Controls);
        Assert.Same(loaded.SceneCamera!.Map, loaded.Find(layer.Id)!.SceneModel!.Map);
        using var roundTrip = DocumentRenderer.Flatten(loaded);
        Assert.Equal(moved.GetPixel(212, 285), roundTrip.GetPixel(212, 285));
        File.WriteAllText(Path.Combine(qa, "geometry-metrics.json"), JsonSerializer.Serialize(new { shapeColors, shadow, blocked, sourceColors, movedColors, path },
            new JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));

        SKBitmap Full(SceneModelRaster value)
        {
            var result = Pixels.NewWorkingColor(w, h, ColorDepth.Sixteen, RgbProfile.Srgb);
            using var canvas = new SKCanvas(result);
            canvas.DrawImage(Pixels.ImageOf(value.Pixels), value.Bounds.Left, value.Bounds.Top);
            return result;
        }

        void Save(SKBitmap image, string name) => ImageFiles.Save(image, Path.Combine(qa, name), ExportFormat.Png);

        void ShapeColors(SKBitmap frame, int angle)
        {
            var colors = CountColors(frame);
            var transparent = 0;
            var partial = 0;
            for (var y = 75; y < 344; y++)
                for (var x = 185; x < 470; x++)
                {
                    var alpha = frame.GetPixel(x, y).Alpha;
                    if (alpha == 0) transparent++;
                    if (alpha is > 0 and < 250) partial++;
                }
            shapeColors[angle] = (colors.Coral, colors.Jade, transparent, partial);
        }
    }

    private static (int Coral, int Jade) CountColors(SKBitmap frame)
    {
        var coral = 0;
        var jade = 0;
        for (var y = 0; y < frame.Height; y++)
            for (var x = 0; x < frame.Width; x++)
            {
                var c = frame.GetPixel(x, y);
                if (c.Alpha < 240) continue;
                if (c.Red > 165 && c.Green is >= 70 and <= 128 && c.Blue < 110) coral++;
                if (c.Red < 100 && c.Green > 145 && c.Blue is > 95 and < 180) jade++;
            }
        return (coral, jade);
    }
}
