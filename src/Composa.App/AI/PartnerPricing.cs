using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Composa.AI;

namespace Composa.App.AI;

internal sealed record PartnerPriceEstimate(double MinimumUsd, double MaximumUsd)
{
    public string RoundedCredits(int variants) => "≈" + Math.Ceiling(MaximumUsd * PartnerPricing.CreditsPerDollar * variants).ToString("0", CultureInfo.InvariantCulture);
    public string Label => $"≈ {(MinimumUsd * PartnerPricing.CreditsPerDollar).ToString("0.0", CultureInfo.InvariantCulture)}–{(MaximumUsd * PartnerPricing.CreditsPerDollar).ToString("0.0", CultureInfo.InvariantCulture)} cr / ${MinimumUsd.ToString("0.000", CultureInfo.InvariantCulture)}–{MaximumUsd.ToString("0.000", CultureInfo.InvariantCulture)}";
}

/// <summary>Reads data tables from official partner price badges. Never evaluates remote code/JSONata.</summary>
internal static class PartnerPricing
{
    // Official Comfy rate, verified 2026-10-01: https://support.comfy.org/articles/1982697177-partner-nodes-pricing
    public const double CreditsPerDollar = 211;
    public static string Reported(double credits) => $"{credits.ToString("0.##", CultureInfo.InvariantCulture)} cr / ${(credits / CreditsPerDollar).ToString("0.000", CultureInfo.InvariantCulture)}";
    public static PartnerPriceEstimate? EstimateForTask(AiTaskKind task, ComfyServerCapabilities? capabilities, string model, string quality, int images, int variants, string? thinkingLevel = null)
    {
        if (NanoBanana.IsModel(model) && NanoBanana.IsAutoResolution(quality))
        {
            var estimates = Choices(capabilities, model, "resolution")
                .Select(tier => EstimateForTask(task, capabilities, model, tier, images, variants, thinkingLevel))
                .OfType<PartnerPriceEstimate>().ToArray();
            return estimates.Length == 0 ? null : new(estimates.Min(value => value.MinimumUsd), estimates.Max(value => value.MaximumUsd));
        }
        var estimate = Estimate(capabilities, model, quality, "Custom", images, variants, thinkingLevel);
        if (task != AiTaskKind.ChangeBackground || estimate == null) return estimate;

        // The cleanup pass removes the generated stand-in subject using the generated image alone.
        var cleanup = Estimate(capabilities, model, quality, "Custom", 1, variants, thinkingLevel);
        return cleanup == null ? null : new(estimate.MinimumUsd + cleanup.MinimumUsd, estimate.MaximumUsd + cleanup.MaximumUsd);
    }

    public static PartnerPriceEstimate? Estimate(ComfyServerCapabilities? capabilities, string model, string quality, string size, int images, int variants, string? thinkingLevel = null)
    {
        var expression = capabilities?.NodeDefinitions.GetValueOrDefault(PartnerNodes.NodeFor(model))?["price_badge"]?["expr"]?.GetValue<string>();
        if (expression == null || variants is < 1 or > 3 || images is < 0 or > 16) return null;
        JsonObject? Table(string name)
        {
            var match = Regex.Match(expression, @"\$" + name + @"\s*:=\s*(\{[\s\S]*?\})\s*;", RegexOptions.None, TimeSpan.FromMilliseconds(100));
            return match.Success ? JsonNode.Parse(match.Groups[1].Value) as JsonObject : null;
        }
        try
        {
            if (model == PartnerNodes.Seedream)
            {
                // Match the server's named 5.5 price expressions. An unfamiliar schema gets an unknown estimate.
                var fee = Regex.Match(expression, @"\$in55\s*:=\s*\$type\(\$refs\).*?\$refs\s*\*\s*([\d.]+)");
                var tiers = Regex.Match(expression, @"\$price55\s*:=\s*\$isCustom\s*\?\s*\(\$px\s*<=\s*\d+\s*\?\s*([\d.]+)\s*:\s*([\d.]+)\)");
                if (!fee.Success || !tiers.Success) return null;
                double Read(Group g) => double.Parse(g.Value, CultureInfo.InvariantCulture);
                var refs = images * Read(fee.Groups[1]);
                return new((refs + Read(tiers.Groups[1])) * variants, (refs + Read(tiers.Groups[2])) * variants);
            }
            if (model == NanoBanana.Model3)
            {
                var resolution = NanoBanana.Resolution(quality, model, available: Choices(capabilities, model, "resolution"));
                var image = Table("image")?[resolution.ToLowerInvariant()]?.GetValue<double>();
                var reasoning = Table("thinking")?[(thinkingLevel ?? "MINIMAL").ToLowerInvariant()]?.GetValue<double>();
                var price = (image + reasoning) * variants;
                return price is { } total && double.IsFinite(total) && total >= 0 ? new(total, total) : null;
            }
            if(NanoBanana.IsModel(model))
            {
                var price=Table("prices")?[quality.ToLowerInvariant()]?.GetValue<double>();
                return price is { } p && double.IsFinite(p) && p>=0 ? new(p*variants,p*variants) : null;
            }
            var range = Table("ranges")?[model]?[quality] as JsonArray;
            var perImage = Table("perImage")?[model] as JsonArray;
            if (range?.Count != 2 || perImage?.Count != 2) return null;
            var preset = Table("presets")?[model.StartsWith("gpt-image-2.5-", StringComparison.Ordinal) ? "gpt-image-2.5" : model]?[quality]?[size]?.GetValue<double>();
            var minimum = ((preset ?? range[0]!.GetValue<double>()) + images * perImage[0]!.GetValue<double>()) * variants;
            var maximum = ((preset ?? range[1]!.GetValue<double>()) + images * perImage[1]!.GetValue<double>()) * variants;
            return double.IsFinite(minimum) && double.IsFinite(maximum) && minimum >= 0 && maximum >= minimum ? new(minimum, maximum) : null;
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException or RegexMatchTimeoutException or FormatException) { return null; }
    }

    public static bool SupportsModel(ComfyServerCapabilities server, string model) => PartnerNodes.IsTool(model) ? server.NodeTypes.Contains(model) : model == NanoBanana.Model3
        ? Choices(server, model, "resolution").Count > 0
        : ModelChoice(server, model) != null;

    private static JsonNode? ModelChoice(ComfyServerCapabilities? server,string model)
    {
        var node=PartnerNodes.NodeFor(model);
        return server?.NodeDefinitions.GetValueOrDefault(node)?["input"]?["required"]?["model"]?[1]?["options"] is JsonArray choices
            ? choices.FirstOrDefault(value=>value?["key"]?.GetValue<string>()==model) : null;
    }

    public static IReadOnlyList<string> Choices(ComfyServerCapabilities? server, string model, string input)
    {
        if (model == NanoBanana.Model3)
        {
            var options = server?.NodeDefinitions.GetValueOrDefault(NanoBanana.Node3)?["input"]?["required"]?[input]?[1]?["options"] as JsonArray;
            if (options == null) return [];
            return input == "resolution"
                ? ResolutionChoices(options)
                : options.Select(option => option!.GetValue<string>()).ToArray();
        }
        var selected = ModelChoice(server,model);
        if (selected?["inputs"]?["required"]?[input]?[1]?["options"] is not JsonArray choices) return [];
        return input == "resolution" && NanoBanana.IsModel(model)
            ? ResolutionChoices(choices)
            : choices.Select(value => value!.GetValue<string>()).ToArray();
    }

    private static string[] ResolutionChoices(JsonArray options) => NanoBanana.OrderResolutionTiers(options
        .Select(option => option is JsonObject choice ? choice["key"] : option)
        .Select(value => value is JsonValue text && text.TryGetValue<string>(out var tier) ? tier : null)
        .OfType<string>());
}
