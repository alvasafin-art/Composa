using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;
using Composa.AI;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.AI;

internal static class IdeogramWorkflow
{
    public const string EngineId = "ideogram-4.6-dev";
    private const string Int8Diffusion = "ideogram_4.6_int8_convrot.safetensors";
    private const string Int8Encoder = "qwen3vl_8b_int8_convrot.safetensors";
    private const string Bf16Diffusion = "ideogram_4.6_bf16.safetensors";
    private const string Bf16Encoder = "qwen3vl_8b_bf16.safetensors";
    private const string DiffusionLoader = "UNETLoader.unet_name";
    private const string EncoderLoader = "CLIPLoader.clip_name";

    internal static bool IsDiffusionWeight(string path)
    {
        var file = Path.GetFileName(path.Replace('\\', '/'));
        return file.Equals(Int8Diffusion, StringComparison.OrdinalIgnoreCase) ||
            file.Equals(Bf16Diffusion, StringComparison.OrdinalIgnoreCase);
    }

    internal static (string Diffusion, string Encoder)? AlternativeWeights(ComfyServerCapabilities server)
    {
        if (!server.ModelChoices.TryGetValue(DiffusionLoader, out var diffusion) ||
            !server.ModelChoices.TryGetValue(EncoderLoader, out var encoder)) return null;
        if (WorkflowModels.Resolve(Int8Diffusion, diffusion) != null && WorkflowModels.Resolve(Int8Encoder, encoder) != null)
            return null;
        var main = WorkflowModels.Resolve(Bf16Diffusion, diffusion);
        var clip = WorkflowModels.Resolve(Bf16Encoder, encoder);
        return main != null && clip != null ? (main, clip) : null;
    }

    internal static void ResolveWeights(JsonObject graph, ComfyServerCapabilities server)
    {
        if (graph["schedule"]?["class_type"]?.GetValue<string>() != "Ideogram4Scheduler" ||
            graph["unet"]?["inputs"]?["unet_name"] is not JsonValue diffusion ||
            !diffusion.TryGetValue<string>(out var main) || main != Int8Diffusion ||
            graph["clip"]?["inputs"]?["clip_name"] is not JsonValue encoder ||
            !encoder.TryGetValue<string>(out var clip) || clip != Int8Encoder ||
            AlternativeWeights(server) is not { } weights) return;
        graph["unet"]!["inputs"]!["unet_name"] = weights.Diffusion;
        graph["clip"]!["inputs"]!["clip_name"] = weights.Encoder;
    }

    internal static string? AlternativeWeight(WorkflowModelSlot slot, ComfyServerCapabilities server) =>
        AlternativeWeights(server) is { } weights ? (slot.LoaderKey, slot.Default) switch
        {
            (DiffusionLoader, Int8Diffusion) => weights.Diffusion,
            (EncoderLoader, Int8Encoder) => weights.Encoder,
            _ => null
        } : null;

    internal const string MagicPromptLora = "qwen3vl_8b_ideogram_4.6_magic_prompt_lora_bf16.safetensors";

    internal static void Bind(JsonObject graph, IReadOnlyDictionary<string, string> files,
        string prompt, long seed, int width, int height, bool scene = false, bool magicPrompt = false)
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
        var hasReferences = ReferenceWorkflow.AddImages(graph, files, references);
        // The Magic Prompt node drops bounding boxes. Pass structured captions straight to the encoder.
        if (magicPrompt && !IsStructuredCaption(prompt))
            AddMagicPrompt(graph, references, prompt, seed, width, height);
        if (!hasReferences) return;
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

    private static bool IsStructuredCaption(string prompt)
    {
        if (!prompt.AsSpan().TrimStart().StartsWith("{")) return false;
        try
        {
            using var json = JsonDocument.Parse(prompt);
            return json.RootElement.TryGetProperty("compositional_deconstruction", out _)
                || json.RootElement.TryGetProperty("instruction_caption", out _);
        }
        catch (JsonException) { return false; }
    }

    private static void AddMagicPrompt(JsonObject graph, JsonObject references, string prompt, long seed, int width, int height)
    {
        graph["magicPromptLora"] = new JsonObject { ["class_type"] = "LoraLoader", ["inputs"] = new JsonObject
        {
            ["model"] = new JsonArray("unet", 0), ["clip"] = new JsonArray("clip", 0),
            ["lora_name"] = MagicPromptLora, ["strength_model"] = 0, ["strength_clip"] = 1
        }};
        var inputs = new JsonObject
        {
            ["clip"] = new JsonArray("magicPromptLora", 1), ["prompt"] = prompt, ["seed"] = seed,
            ["width"] = width, ["height"] = height, ["max_length"] = 8192,
            ["temperature"] = 0.7, ["top_k"] = 20, ["top_p"] = 0.8
        };
        var index = 1;
        foreach (var (name, image) in references)
            if (name.StartsWith("images.", StringComparison.Ordinal))
                inputs["images.image" + index++] = image!.DeepClone();
        graph["magicPrompt"] = new JsonObject { ["class_type"] = "Ideogram46MagicPrompt", ["inputs"] = inputs };
        graph["prompt"]!["inputs"]!["text"] = new JsonArray("magicPrompt", 0);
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

    internal static string Regions(string prompt, AiTaskRequest request, SKRectI frame,
        (int Width, int Height) content, (int Width, int Height) padded)
    {
        var regions = RegionPrompt.InFrame(request.Regions, frame);
        if (regions.Length == 0) return prompt;

        int X(int x) => (int)Math.Round(1000d * (x - frame.Left) / frame.Width * content.Width / padded.Width);
        int Y(int y) => (int)Math.Round(1000d * (y - frame.Top) / frame.Height * content.Height / padded.Height);
        var elements = regions.Select(region => new
        {
            type = "obj",
            bbox = new[] { Y(region.Top), X(region.Left), Y(region.Bottom), X(region.Right) },
            desc = region.Prompt.Trim()
        }).ToArray();

        if (request.Task == AiTaskKind.GenerateImage)
            return JsonSerializer.Serialize(new { high_level_description = prompt,
                compositional_deconstruction = new { background = "", elements } },
                new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        if (request.Task == AiTaskKind.ImageEdit)
        {
            // The local ComfyUI encoder accepts the same per-instruction bbox extension as KJ's edit builder.
            var preserveAppearance = request.AdditionalPrompt.Trim() == AiPromptDefaults.PreserveAppearance;
            var instruction = preserveAppearance ? request.Prompt.Trim() : prompt;
            return JsonSerializer.Serialize(new
            {
                instruction_caption = new
                {
                    high_level_instruction = instruction.Length > 0 ? instruction : "Apply the requested edits to image 1.",
                    content_change_instructions = elements,
                    content_that_stay_the_same = new[] { new { type = "obj", desc = "Keep the rest of image 1 unchanged." } },
                    style_change_instructions = Array.Empty<object>(),
                    style_that_stay_the_same = preserveAppearance
                        ? new[] { new { type = "style", desc = AiPromptDefaults.PreserveAppearance } }
                        : []
                }
            }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        var lines = new List<string> { prompt };
        foreach (var element in elements)
        {
            var bbox = element.bbox;
            var horizontal = (bbox[1] + bbox[3]) switch { < 667 => "left", > 1333 => "right", _ => "center" };
            var vertical = (bbox[0] + bbox[2]) switch { < 667 => "upper", > 1333 => "lower", _ => "middle" };
            lines.Add(FormattableString.Invariant($"In the {vertical} {horizontal} of image 1, within {bbox[1]/10.0:0.#}–{bbox[3]/10.0:0.#}% from the left and {bbox[0]/10.0:0.#}–{bbox[2]/10.0:0.#}% from the top, {element.desc}"));
        }
        return string.Join("\n", lines);
    }
}
