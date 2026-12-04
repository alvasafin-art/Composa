using System.Diagnostics;
using System.Globalization;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class PanoramaExperimentTests
{
    [Fact]
    public void A_saved_depth_map_can_only_seed_new_analysis_for_its_selected_model()
    {
        var selection = MoGeVersion.MoGe3;
        var depth = new MoGeDepth("", () => selection);
        var oldMap = new MoGeMap(1, 1, 1, [1], [0, 0, -1]) { ModelSha256 = MoGeDepth.ModelSha256 };
        var newMap = new MoGeMap(1, 1, 1, [1], [0, 0, -1]) { ModelSha256 = PanoramaExperiment.ModelSha256 };
        Assert.False(depth.UsesSelectedModel(oldMap));
        Assert.True(depth.UsesSelectedModel(newMap));
        selection = MoGeVersion.MoGe2;
        Assert.True(depth.UsesSelectedModel(oldMap));
        Assert.False(depth.UsesSelectedModel(newMap));
    }

    [Fact]
    public async Task Compare_real_photo_scenarios()
    {
        var fixture = Environment.GetEnvironmentVariable("COMPOSA_EXPERIMENT_QA_FIXTURES");
        var output = Environment.GetEnvironmentVariable("COMPOSA_EXPERIMENT_QA_OUTPUT");
        if (fixture == null || output == null) return;
        Directory.CreateDirectory(output);
        var weights = Environment.GetEnvironmentVariable("COMPOSA_MOGE3_WEIGHTS");
        Assert.NotNull(weights);
        var analyzer = new MoGeDepth(Path.Combine(output, "depth-cache"));
        using var logo = Open("logo");
        var report = new List<string> { "scenario,photo,model,result,value" };
        foreach (var name in new[] { "room", "portrait", "tanker", "boxclean", "boxship" })
        {
            using var photo = Open(name);
            Save(name + "-original", photo);
            foreach (var (version, weight) in new[] { ("moge2", (string?)null), ("moge3", weights) })
            {
                Environment.SetEnvironmentVariable("COMPOSA_MOGE3_WEIGHTS", weight);
                try
                {
                    var watch = Stopwatch.StartNew();
                    var map = await analyzer.Analyze(photo, CancellationToken.None);
                    Record("depth", "valid_fraction", map.Depth.Count(z => z > 0) / (double)map.Depth.Length);
                    Record("depth", "analysis_seconds", watch.Elapsed.TotalSeconds);
                    var source = new Document(photo.Width, photo.Height);
                    var layer = Layer.Raster("Photo", photo);
                    source.InsertAboveActive(layer);
                    var session = new EditorSession(source);
                    if (name is "room" or "portrait" or "tanker")
                    {
                        foreach (var kind in new[] { SceneDepthKind.Fog, SceneDepthKind.FocusBlur })
                        {
                            var draft = new SceneDepthDraft(session, kind);
                            draft.SetSource(layer.Id, false);
                            draft.SetControls(new() { FogStart = .18, Density = 1.9, Focus = .20, FocusRange = .11, Radius = 21 });
                            var input = draft.CaptureInput();
                            var coverage = await input.Refine(map, CancellationToken.None, neural: input.UsesNeuralCoverage);
                            Assert.True(draft.Adopt(input, map, coverage));
                            using var result = DocumentRenderer.Flatten(draft.Preview(false));
                            Save($"{name}-{version}-{kind}", result);
                            Record(kind.ToString(), "mean_rgb_difference", Difference(photo, result));
                        }
                        var pose = name switch
                        {
                            "room" => new SceneCameraPose { Yaw = 12 },
                            "portrait" => new SceneCameraPose { Pitch = 8, Yaw = -18 },
                            _ => new SceneCameraPose { X = .12f, Roll = 4 }
                        };
                        var settings = new SceneCameraSettings { Scene = pose };
                        var effect = new SceneCameraEffect(settings, map, photo.Width, photo.Height, 0);
                        using var plan = SceneCameraRenderer.Prepare(source, effect, false, CancellationToken.None);
                        using var frame = plan.RenderForRepair(settings, null, CancellationToken.None);
                        using var native = DocumentRenderer.Flatten(plan.Presentation(frame));
                        Save($"{name}-{version}-native-camera", native);
                        Record("native_camera", "missing_fraction", frame.MissingFraction);
                        if (PanoramaRuntime.FromEnvironment().IsAvailable)
                        {
                            try
                            {
                                watch.Restart();
                                using var panorama = PanoramaExperiment.Shoot(photo, map, settings, CancellationToken.None);
                                Save($"{name}-{version}-panorama-shot", panorama);
                                Record("panorama_camera", "shot_seconds", watch.Elapsed.TotalSeconds);
                                Record("panorama_camera", "output_width", panorama.Width);
                                Record("panorama_camera", "output_height", panorama.Height);
                            }
                            catch (Exception error)
                            {
                                File.WriteAllText(Path.Combine(output, $"{name}-{version}-panorama-error.txt"), error.ToString());
                                throw;
                            }
                        }
                    }
                    if (name is "boxclean" or "boxship" or "tanker")
                    {
                        var anchor = name switch
                        {
                            "boxclean" => new SKPoint(.64f, .55f),
                            "boxship" => new SKPoint(.60f, .61f),
                            _ => new SKPoint(.271f, .715f)
                        };
                        var mockup = new SmartMockupDraft(session, layer);
                        var artwork = new Document(logo.Width, logo.Height);
                        artwork.InsertAboveActive(Layer.Raster("Logo", logo));
                        mockup.ReplaceContent(artwork);
                        var start = mockup.Current;
                        var placement = mockup.ProposePhotoSurface(start, map, photo, layer.Matrix,
                            new SKPoint(anchor.X * photo.Width, anchor.Y * photo.Height));
                        Record("smart_mockup", "placed", placement == null ? 0 : 1);
                        if (placement != null)
                        {
                            Assert.True(mockup.ApplyPhotoSurface(start, placement));
                            Record("smart_mockup", "artwork_width", placement.Artwork.Bounds.Width);
                            using var result = DocumentRenderer.Flatten(mockup.Preview(false));
                            Save($"{name}-{version}-smart-mockup", result);
                            Record("smart_mockup", "mean_rgb_difference", Difference(photo, result));
                        }
                    }
                }
                finally
                {
                    File.WriteAllLines(Path.Combine(output, "results.csv"), report);
                    Environment.SetEnvironmentVariable("COMPOSA_MOGE3_WEIGHTS", weights);
                }

                void Record(string scenario, string result, double value) =>
                    report.Add($"{scenario},{name},{version},{result},{value.ToString("0.######", CultureInfo.InvariantCulture)}");
            }
        }

        SKBitmap Open(string name)
        {
            var path = Directory.EnumerateFiles(fixture, name + ".*").Single();
            using var source = SKBitmap.Decode(path) ?? throw new InvalidDataException(path);
            var scale = Math.Min(1, 768.0 / Math.Max(source.Width, source.Height));
            var size = new SKImageInfo((int)Math.Round(source.Width * scale), (int)Math.Round(source.Height * scale));
            return source.Resize(size, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
                ?? throw new InvalidDataException(path);
        }

        void Save(string name, SKBitmap bitmap)
        {
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using var stream = File.Create(Path.Combine(output, name + ".png"));
            data.SaveTo(stream);
        }
    }

    private static double Difference(SKBitmap original, SKBitmap changed)
    {
        var left = original.Pixels;
        var right = changed.Pixels;
        long sum = 0;
        for (var i = 0; i < left.Length; i++)
        {
            sum += Math.Abs(left[i].Red - right[i].Red);
            sum += Math.Abs(left[i].Green - right[i].Green);
            sum += Math.Abs(left[i].Blue - right[i].Blue);
        }
        return sum / (3.0 * left.Length);
    }
}
