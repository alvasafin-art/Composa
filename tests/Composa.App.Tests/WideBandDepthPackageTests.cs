using Avalonia.Headless.XUnit;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class WideBandDepthPackageTests
{
    [AvaloniaFact]
    public async Task Bundled_coverage_runs_from_the_editors_normal_fog_command()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_WIDE_BANDS_QA") is not { } root) return;
        Assert.True(SceneGeometryChannel.Enabled);
        ModelRunner.PreferGpu = false;
        var cache = Path.Combine(root, "qa", "map-cache");
        var evidence = Directory.CreateDirectory(Path.Combine(root, "qa", "fog-fix")).FullName;
        foreach (var file in new[] { "portrait.png", "shore.jpg", "tram.jpg" })
        {
            var window = new MainWindow(new MoGeDepth(cache));
            EditorSession? session = null;
            try
            {
                window.Show();
                session = await window.OpenPath(Path.Combine(root, "samples", file));
                Assert.NotNull(session);
                if (file == "portrait.png") session.SelectRect(new SKRect(24, 15, 849, 1279));
                var draft = window.StartSceneDepth(SceneDepthKind.Fog, analyze: false)!;
                Assert.True(draft.CaptureInput().UsesExperimentalCoverage);
                Assert.True(await window.AnalyzeVisibleSceneDepth(), $"Fog analysis failed for {file}.");
                var coverage = Assert.IsType<SceneDepthCoverage>(draft.Effect!.Coverage);
                Assert.True(coverage.IsCurrent);
                Assert.Equal(session.Document.Width, coverage.Width);
                Assert.Equal(session.Document.Height, coverage.Height);
                draft.SetControls(draft.Controls with { FogStart = .08, Density = 4.9, FogColor = 0xffb5c9df });
                using var opaque = DocumentRenderer.Flatten(draft.Preview(false));
                using var original = DocumentRenderer.Flatten(draft.Preview(true));
                var (x, y) = file switch
                {
                    "portrait.png" => (150, 62), "shore.jpg" => (500, 585), _ => (530, 502)
                };
                Assert.NotEqual(original.GetPixel(x, y), opaque.GetPixel(x, y));
                if (file == "tram.jpg") Assert.True(opaque.GetPixel(604, 554).Red > original.GetPixel(604, 554).Red + 10);
                if (file == "shore.jpg") VerifyShore(root, evidence, original, opaque);
                session.ApplySceneDepth(draft);
                using var committed = session.Flatten();
                Assert.Equal(opaque.GetPixel(x, y), committed.GetPixel(x, y));
            }
            finally
            {
                session?.MarkSaved(Path.Combine(root, "qa", "check.cmps"));
                window.Close();
            }
        }
    }

    private static void VerifyShore(string root, string evidence, SKBitmap original, SKBitmap after)
    {
        var upperHaze = after.GetPixel(630, 98).Red - original.GetPixel(630, 98).Red;
        var lowerHaze = after.GetPixel(630, 505).Red - original.GetPixel(630, 505).Red;
        Assert.True(upperHaze > 8 && lowerHaze > upperHaze + 8, $"Shore sky haze {upperHaze}/{lowerHaze}.");

        var reference = Path.Combine(root, "..", "rgb-compositor-wide-bands", "results", "shore", "depth16-fog.png");
        using var originalDepth = ImageFiles.Load(reference);
        foreach (var (x, y) in new[] { (862, 581), (904, 585), (855, 589), (772, 675), (820, 700), (879, 703), (790, 651) })
        {
            var expected = originalDepth.GetPixel(x, y);
            var actual = after.GetPixel(x, y);
            var error = Math.Max(Math.Abs(expected.Red - actual.Red),
                Math.Max(Math.Abs(expected.Green - actual.Green), Math.Abs(expected.Blue - actual.Blue)));
            Assert.InRange(error, 0, 4);
        }
        ImageFiles.Save(after, Path.Combine(evidence, "shore-fog-fixed.png"), ExportFormat.Png);
    }
}
