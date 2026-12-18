using System.Text.Json;
using Composa.AI;

namespace Composa.App.AI;

/// <summary>Provider-advertised image fields, scoped to the connection and exact model identifier.</summary>
internal sealed class ImageApiOptions(IReadOnlyDictionary<string, string[]> fields)
{
    internal const string ResolutionSetting = "imageApiResolution";
    internal const string TargetWidth = "imageApiTargetWidth";
    internal const string TargetHeight = "imageApiTargetHeight";
    internal const string QualitySetting = "imageApiQuality";
    internal const string ReasoningSetting = "imageApiReasoning";
    internal static readonly string[] Backgrounds = ["auto", "opaque", "transparent"];
    private static readonly string[] Qualities = ["auto", "low", "medium", "high"];
    private static readonly string[] FieldNames =
        ["resolution", "image_resolution", "size", "quality", "background", "thinking_level", "reasoning_effort", "aspect_ratio", "input_references", "n", "output_format"];

    internal static Dictionary<string, string[]>? Read(JsonElement model)
    {
        if (!model.TryGetProperty("supported_parameters", out var parameters)) return null;
        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (parameters.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in Strings(parameters).Where(FieldNames.Contains)) result[name] = [];
        }
        else if (parameters.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in parameters.EnumerateObject().Where(field => FieldNames.Contains(field.Name)))
            {
                var values = field.Value;
                if (values.ValueKind == JsonValueKind.Object)
                    values = values.TryGetProperty("values", out var choices) ? choices : default;
                result[field.Name] = Strings(values);
            }
        }
        else return null;
        return result;
    }

    private static string[] Strings(JsonElement values) => values.ValueKind == JsonValueKind.Array
        ? values.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String ? value.GetString() : null)
            .OfType<string>().Where(value => value.Length is > 0 and <= 64).Distinct(StringComparer.Ordinal).Take(64).ToArray()
        : [];

    internal static ImageApiOptions For(ImageApiProvider provider, string model, IReadOnlyDictionary<string, string[]>? advertised)
    {
        if (advertised != null) return new(advertised);
        if (provider == ImageApiProvider.OpenAiImages && model.StartsWith("gpt-image-", StringComparison.Ordinal))
        {
            var quality = model.StartsWith("gpt-image-2.5-", StringComparison.Ordinal) ||
                model.StartsWith("gpt-image-2.6-", StringComparison.Ordinal) ? Qualities.Concat(["xhigh", "max"]).ToArray() : Qualities;
            return new(new Dictionary<string, string[]> { ["size"] = [], ["quality"] = quality, ["background"] = Backgrounds });
        }
        if (GeminiImageProfile.GatewayEngineId(provider) != null && GeminiImageProfile.IsNanoBanana3Model(model))
            return new(new Dictionary<string, string[]>
            {
                [provider == ImageApiProvider.Polza ? "image_resolution" : "resolution"] = NanoBanana.Resolutions(NanoBanana.Model3).ToArray(),
                ["background"] = Backgrounds, ["aspect_ratio"] = []
            });
        return new(new Dictionary<string, string[]>());
    }

    internal string? ResolutionField => new[] { "resolution", "image_resolution", "size" }.FirstOrDefault(fields.ContainsKey);
    internal string? ReasoningField => new[] { "thinking_level", "reasoning_effort" }.FirstOrDefault(fields.ContainsKey);
    internal string[] ResolutionChoices => ResolutionField is { } parameter
        ? Choices(parameter).Where(value => value != "auto").ToArray() : [];
    internal string[] Choices(string field) => fields.GetValueOrDefault(field) is { } options && options.Length > 0 ? options : field switch
    {
        "quality" when fields.ContainsKey(field) => Qualities,
        "background" when fields.ContainsKey(field) => Backgrounds,
        _ => []
    };

    internal (int Width, int Height)? Aspect(int width, int height)
    {
        if (!fields.ContainsKey("aspect_ratio") || width <= 0 || height <= 0) return null;
        var allowed = Choices("aspect_ratio");
        if (allowed.Length == 0) return NanoBanana.Ratio(width, height);
        return allowed.Select(value => Dimensions(value, ':')).Where(ratio => ratio.HasValue)
            .OrderBy(ratio => Math.Abs(Math.Log((double)ratio!.Value.Width / ratio.Value.Height * height / width)))
            .FirstOrDefault();
    }

    internal (int Width, int Height)? FixedSize(string? selected, int width, int height) =>
        ResolutionField == "size" && ResolutionChoices.Length > 0 &&
        ResolveResolution("size", selected, "", width, height) is { } size ? Dimensions(size, 'x') : null;

    private static (int Width, int Height)? Dimensions(string value, char separator)
    {
        var parts = value.Split(separator);
        return parts.Length == 2 && int.TryParse(parts[0], out var width) && int.TryParse(parts[1], out var height) &&
            width is > 0 and <= 16384 && height is > 0 and <= 16384 ? (width, height) : null;
    }

    internal IReadOnlyDictionary<string, string> Request(string model, int width, int height, IReadOnlyDictionary<string, object?>? settings)
    {
        var args = new Dictionary<string, string>();
        if (ResolutionField is { } field)
        {
            var selected = settings?.GetValueOrDefault(ResolutionSetting) as string;
            if (GeminiImageProfile.IsNanoBanana3Model(model) && field != "size")
                selected = settings?.GetValueOrDefault("apiQuality") as string ?? selected;
            if (ResolveResolution(field, selected, model, width, height) is { } resolution) args[field] = resolution;
        }
        if (!args.ContainsKey("size") && Aspect(width, height) is { } aspect)
            args["aspect_ratio"] = $"{aspect.Width}:{aspect.Height}";
        Add("quality", QualitySetting);
        Add("background", GeminiImageProfile.BackgroundSetting);
        if (ReasoningField is { } reasoning) Add(reasoning,
            reasoning == "thinking_level" && GeminiImageProfile.IsNanoBanana3Model(model) ? NanoBanana.ThinkingSetting : ReasoningSetting);
        return args;

        void Add(string field, string key)
        {
            var allowed = Choices(field);
            var selected = settings?.GetValueOrDefault(key) as string;
            if (selected != null && allowed.Contains(selected)) args[field] = selected;
            else if (allowed.Contains("auto")) args[field] = "auto";
        }
    }

    private string? ResolveResolution(string field, string? selected, string model, int width, int height)
    {
        var choices = ResolutionChoices;
        if (selected != null && choices.Contains(selected)) return selected;
        if (width <= 0 || height <= 0) return null;
        if (field == "size")
        {
            if (choices.Length == 0) return $"{width}x{height}";
            var sizes = choices.Select(value => (Value: value, Size: Dimensions(value, 'x')))
                .Where(size => size.Size.HasValue)
                .Select(size => (size.Value, W: size.Size!.Value.Width, H: size.Size.Value.Height)).ToArray();
            if (sizes.Length == 0) return Choices(field).Contains("auto") ? "auto" : null;
            return sizes.OrderBy(size => size.W < width || size.H < height)
                .ThenBy(size => Math.Abs(Math.Log((double)size.W / size.H * height / width)))
                .ThenBy(size => size.W >= width && size.H >= height ? (long)size.W * size.H : -(long)size.W * size.H)
                .First().Value;
        }
        var tiers = NanoBanana.OrderResolutionTiers(choices);
        if (tiers.Length == 0) return null;
        return NanoBanana.Resolution(NanoBanana.AutoResolution,
            GeminiImageProfile.IsNanoBanana3Model(model) ? NanoBanana.Model3 : model, width, height, tiers, Aspect(width, height));
    }
}
