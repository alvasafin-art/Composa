using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.AI;

internal static class IdeogramWorkflow
{
    public const string EngineId = "ideogram-4.6-dev";

    internal static void Bind(JsonObject graph, IReadOnlyDictionary<string, string> files,
        string prompt, long seed, int width, int height, bool scene = false)
    {
        graph["prompt"]!["inputs"]!["text"] = prompt;
        graph["noise"]!["inputs"]!["noise_seed"] = seed;
        foreach (var id in new[] { "latent", "schedule" })
        {
            graph[id]!["inputs"]!["width"] = width;
            graph[id]!["inputs"]!["height"] = height;
        }
        var source = files.ContainsKey("sourceImage");
        if (scene && !source) throw new InvalidDataException("Scene editing requires a source image.");
        var references = new JsonObject
        {
            ["positive"] = new JsonArray("prompt", 0), ["vae"] = new JsonArray("vae", 0),
            ["resolution"] = "keep resolution"
        };
        if (!ReferenceWorkflow.AddImages(graph, files, references)) return;
        graph["guider"]!["inputs"]!["conditioning"] = new JsonArray("references", 0);
        if (!source) return;
        if (scene)
        {
            // Preserve subtle lighting changes for the scene finisher and shadow extraction.
            ReferenceWorkflow.AddBaseline(graph, "Ideogram46");
            return;
        }
        graph["snapback"] = new JsonObject { ["class_type"] = "Ideogram46Snapback", ["inputs"] = new JsonObject
        {
            ["image"] = new JsonArray("decode", 0), ["reference"] = new JsonArray(files.ContainsKey("latentSource") ? "clean" : "reference0", 0),
            ["change_threshold"] = 15, ["blur"] = 8, ["feather"] = 60, ["shade_match"] = true
        }};
        graph["save"]!["inputs"]!["images"] = new JsonArray("snapback", 0);
    }

    // The model can reproduce a guide even with a clean Snapback reference.
    // Restore only edges that still match the guide color along most of their length.
    internal static void RestoreGuides(SKBitmap result, SKBitmap clean, PromptRegion[] regions)
    {
        using var draw = new SKCanvas(result);
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
        var radius = (int)Math.Ceiling(Math.Max(2, Math.Min(clean.Width, clean.Height) / 240f) / 2) + 1;
        foreach (var region in regions)
        {
            var ink = region.Ink.Color;
            void Edge(int x, int y, int dx, int dy)
            {
                var hits = 0;
                const int samples = 24;
                for (var i = 0; i < samples; i++)
                {
                    var fraction = (i + .5) / samples;
                    var pixel = result.GetPixel((int)(x + dx * fraction), (int)(y + dy * fraction));
                    if (Math.Abs(pixel.Red - ink.Red) + Math.Abs(pixel.Green - ink.Green) + Math.Abs(pixel.Blue - ink.Blue) < 100)
                        hits++;
                }
                if (hits < samples * .6) return;
                var strip = SKRectI.Intersect(clean.Info.Rect, new SKRectI(x - radius, y - radius, x + dx + radius, y + dy + radius));
                draw.DrawBitmap(clean, strip, strip, paint);
            }
            var box = region.Bounds;
            Edge(box.Left, box.Top, box.Width, 0);
            Edge(box.Left, box.Bottom - 1, box.Width, 0);
            Edge(box.Left, box.Top, 0, box.Height);
            Edge(box.Right - 1, box.Top, 0, box.Height);
        }
        Pixels.Invalidate(result);
    }

    // The official instruction caption has no bbox field. Describe edit positions
    // in words. Only generation uses the structured YXYX layout.
    internal static string Regions(string prompt, PromptRegion[] regions, SKRectI frame,
        (int Width, int Height) content, (int Width, int Height) padded, bool generate)
    {
        var elements = new List<object>();
        var lines = new List<string> { prompt };
        int X(int x) => (int)Math.Round(1000d * (x - frame.Left) / frame.Width * content.Width / padded.Width);
        int Y(int y) => (int)Math.Round(1000d * (y - frame.Top) / frame.Height * content.Height / padded.Height);
        foreach (var region in Composa.AI.RegionPrompt.InFrame(regions, frame))
        {
            int[] bbox = [Y(region.Top), X(region.Left), Y(region.Bottom), X(region.Right)];
            if (generate) elements.Add(new { type = "obj", bbox, desc = region.Prompt.Trim() });
            else
            {
                var horizontal = (bbox[1] + bbox[3]) switch { < 667 => "left", > 1333 => "right", _ => "center" };
                var vertical = (bbox[0] + bbox[2]) switch { < 667 => "upper", > 1333 => "lower", _ => "middle" };
                lines.Add(FormattableString.Invariant($"In the {vertical} {horizontal} of image 1, within {bbox[1]/10.0:0.#}–{bbox[3]/10.0:0.#}% from the left and {bbox[0]/10.0:0.#}–{bbox[2]/10.0:0.#}% from the top, {region.Prompt.Trim()}"));
            }
        }
        if (elements.Count == 0) return string.Join("\n", lines);
        return JsonSerializer.Serialize(new { high_level_description = prompt,
            compositional_deconstruction = new { background = "", elements } },
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
}
