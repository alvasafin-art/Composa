using Composa.Rendering;
using Composa.Editing;
using Composa.ColorManagement;
using Composa.Model;
using Composa.Selections;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public class LocalSelectionGeometryTests
{
    public sealed class NativeSelectionCiFactAttribute : FactAttribute
    {
        public NativeSelectionCiFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("COMPOSA_TEST_NATIVE_SELECTION") != "1")
                Skip = "Requires the staged native MediaPipe library and pinned selection models.";
        }
    }

    [NativeSelectionCiFact]
    public void Native_selection_models_are_available_in_the_ci_build()
    {
        Assert.True(MediaPipeSelection.IsAvailable, "Native MediaPipe could not load.");
        Assert.True(LocalSelectionRuntime.CanSelect, "The MagicTouch weights are missing.");
        Assert.True(LocalSelectionRuntime.CanMatte, "The BiRefNet V1 ONNX weights are missing.");
        Assert.True(ModelRunner.CanRun(LocalSelectionModels.Openings), "The BiRefNet V2 FP16 ONNX weights are missing.");
    }

    [NativeSelectionCiFact]
    public void MagicTouch_accepts_weights_in_a_non_ascii_path()
    {
        var directory = Directory.CreateTempSubdirectory("composa-модели-");
        var model = Path.Combine(directory.FullName, LocalSelectionModels.MagicTouch.File);
        try
        {
            File.Copy(LocalSelectionModels.MagicTouch.Path, model);
            using var selection = new MediaPipeSelection(model);
            using var image = Pixels.NewColor(160, 120);
            image.Erase(SKColors.White);
            using (var canvas = new SKCanvas(image))
            using (var paint = new SKPaint { Color = SKColors.DarkRed, IsAntialias = true })
                canvas.DrawCircle(80, 60, 34, paint);

            using var mask = selection.Segment(image, image.Width, image.Height, new SKPointI(80, 60), null, default);
            Assert.Equal(255, mask.GetPixel(80, 60).Alpha);
            Assert.Equal(0, mask.GetPixel(0, 0).Alpha);
        }
        finally
        {
            File.Delete(model);
            directory.Delete();
        }
    }

    [Fact]
    public void Background_removal_multiplies_existing_alpha_without_altering_rgb_or_profile()
    {
        using var source = Pixels.NewWorkingColor(3, 1, ColorDepth.Sixteen, RgbProfile.DisplayP3);
        source.Erase(new SKColor(210, 120, 40, 192));
        using var matte = Pixels.NewMask(3, 1, 255);
        matte.SetPixel(1, 0, new SKColor(0, 0, 0, 128));
        matte.SetPixel(2, 0, SKColors.Transparent);
        using var cutout = EditorSession.ApplyForegroundAlpha(source, matte);
        Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(cutout));
        Assert.Equal(SKColorType.RgbaF32, cutout.ColorType);
        Assert.Equal(source.GetPixel(0, 0), cutout.GetPixel(0, 0));
        Assert.InRange(cutout.GetPixel(1, 0).Alpha, 95, 97);
        var before = new PixelBuffer(source).Read(1, 0).Straight;
        var after = new PixelBuffer(cutout).Read(1, 0).Straight;
        Assert.InRange(Math.Abs(after.R - before.R), 0, .0001f);
        Assert.InRange(Math.Abs(after.G - before.G), 0, .0001f);
        Assert.InRange(Math.Abs(after.B - before.B), 0, .0001f);
        Assert.Equal(0, cutout.GetPixel(2, 0).Alpha);
        Assert.Equal(192, source.GetPixel(2, 0).Alpha);
    }

    [Fact]
    public void Openings_can_lower_alpha_only_inside_the_original_selection()
    {
        using var selection = SelectionMask.FromRect(21, 21, new SKRectI(5, 5, 16, 16));
        using var result = Pixels.Clone(selection);
        using var network = Pixels.NewMask(17, 17, 255);
        network.SetPixel(8, 8, new SKColor(0, 0, 0, 40));
        network.SetPixel(3, 3, SKColors.Transparent);
        Assert.True(LocalSelectionGeometry.TransferInside(selection, result, network, new(2, 2, 19, 19), default));
        Assert.Equal(40, result.GetPixel(10, 10).Alpha);
        Assert.Equal(255, result.GetPixel(5, 5).Alpha);
        Assert.Equal(0, result.GetPixel(3, 3).Alpha);
        Assert.Equal(255, selection.GetPixel(10, 10).Alpha);
    }

    public sealed class OpeningsModelFactAttribute : FactAttribute
    {
        public OpeningsModelFactAttribute()
        {
            if (!ModelRunner.CanRun(LocalSelectionModels.Openings)) Skip = "Install BiRefNet V2 Lite DIS5K FP16.";
        }
    }

    [OpeningsModelFact]
    public void Pinned_openings_model_runs_and_keeps_the_outside_and_contour()
    {
        using var photo = Pixels.NewColor(123, 93);
        photo.Erase(SKColors.DarkSlateBlue);
        using (var canvas = new SKCanvas(photo))
        using (var paint = new SKPaint { Color = SKColors.White, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 6 })
            canvas.DrawCircle(61, 46, 25, paint);
        using var selection = SelectionMask.FromEllipse(photo.Width, photo.Height, new(32, 17, 90, 75));
        var historySource = selection.Bytes;
        using var output = LocalSelectionGeometry.RefineOpenings(photo, selection, default);
        Assert.NotNull(output);
        Assert.Equal(selection.GetPixel(0, 0).Alpha, output.GetPixel(0, 0).Alpha);
        Assert.True(output.GetPixel(61, 46).Alpha < selection.GetPixel(61, 46).Alpha);
        Assert.Equal(historySource, selection.Bytes);
    }

    [OpeningsModelFact]
    public async Task Remove_background_applies_the_model_in_one_undo_step()
    {
        var session = EditorSession.NewCanvas(160, 130);
        var photo = Pixels.NewColor(160, 130);
        photo.Erase(SKColors.DarkSlateBlue);
        using (var canvas = new SKCanvas(photo))
        using (var paint = new SKPaint { Color = SKColors.Orange, IsAntialias = true })
            canvas.DrawCircle(80, 65, 36, paint);
        session.AddImageLayer("Photo", photo, new SKPoint(80, 65), fit: false);
        var original = session.ActiveLayer!.Pixels!;
        var history = session.History.Count;
        Assert.True(await session.RemoveBackgroundAsync());
        Assert.Equal(history + 1, session.History.Count);
        Assert.InRange(session.ActiveLayer!.Pixels!.GetPixel(0, 0).Alpha, 0, 30);
        Assert.InRange(session.ActiveLayer.Pixels.GetPixel(80, 65).Alpha, 180, 255);
        session.Undo();
        Assert.Same(original, session.ActiveLayer!.Pixels);
    }
}
