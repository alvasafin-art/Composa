using System.Text.Json;
using System.Text.Encodings.Web;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.AI;

public static class RegionPrompt
{
    public static bool Supports(AiTaskKind task) => task is AiTaskKind.GenerateImage or AiTaskKind.ImageEdit or AiTaskKind.GenerativeFill;

    public static PromptRegion[] InFrame(IEnumerable<PromptRegion> regions, SKRectI frame)
    {
        var result = new List<PromptRegion>();
        foreach (var region in regions)
        {
            var box = SKRectI.Intersect(frame, region.Bounds);
            if (!box.IsEmpty) result.Add(region with { Left = box.Left, Top = box.Top, Right = box.Right, Bottom = box.Bottom });
        }
        return result.ToArray();
    }

    // The editor's mask remains in document coordinates. A model may see only its
    // context crop, letterboxed or padded into a larger conditioning frame.
    public static string MaskedPrompt(string prompt, AiTaskRequest request, SKRectI bounds,
        SKRectI content, SKSizeI modelSize, bool fluxCaption = false, SKRectI? annotationBounds = null, Guid[]? referenceKeys = null)
    {
        if (request.Task != AiTaskKind.GenerativeFill || request.Regions.Length == 0) return prompt;
        var overlay = request.RegionDelivery == RegionDelivery.Overlay;
        var visible = InFrame(request.Regions, overlay ? annotationBounds ?? bounds : bounds);
        if (fluxCaption && !overlay)
        {
            ValidateFlux(request.Regions, referenceKeys ?? []);
            foreach (var region in request.Regions)
                if (region.Flux is { Role: FluxRegionRole.Move } move &&
                    (SKRectI.Intersect(region.Bounds, bounds).IsEmpty ||
                     SKRectI.Intersect(request.Regions.Single(s => s.Number == move.SourceNumber).Bounds, bounds).IsEmpty))
                    throw new InvalidOperationException("Extend the edit context to include both the source and destination regions.");
        }
        if (visible.Length == 0) return prompt;
        if (overlay) return prompt + "\n" + OverlayInstructions(request with { Regions = visible });
        return Coordinates(prompt, visible, bounds, (double)content.Width / modelSize.Width,
            (double)content.Height / modelSize.Height, editing: true, fluxCaption: fluxCaption,
            leftFraction: (double)content.Left / modelSize.Width, topFraction: (double)content.Top / modelSize.Height, referenceKeys: referenceKeys);
    }

    public static void Draw(SKBitmap source, IEnumerable<PromptRegion> regions)
    {
        using var canvas = new SKCanvas(source);
        using var pen = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(2, Math.Min(source.Width, source.Height) / 240f) };
        using var font = new SKFont(SKTypeface.Default, 5 * pen.StrokeWidth);
        foreach (var region in regions)
        {
            pen.Color = region.Ink.Color;
            canvas.DrawRect(region.Bounds, pen);
            if (region.Number <= PromptRegion.Palette.Length) continue;

            // A generated color may look close to its neighbors. The higher IDs carry a
            // number in the guide as well, so the prompt can refer to an unambiguous mark.
            var label = region.Number.ToString();
            var metrics = font.Metrics;
            var width = Math.Min(source.Width, font.MeasureText(label) + 4 * pen.StrokeWidth);
            var height = Math.Min(source.Height, metrics.Descent - metrics.Ascent + 2 * pen.StrokeWidth);
            var box = SKRect.Create(Math.Min(region.Left, source.Width - width),
                Math.Clamp(region.Top - height, 0, source.Height - height), width, height);
            pen.Style = SKPaintStyle.Fill;
            canvas.DrawRect(box, pen);
            pen.Color = region.Ink.Color.Red + region.Ink.Color.Green > 320 ? SKColors.Black : SKColors.White;
            canvas.DrawText(label, box.MidX, box.MidY - (metrics.Ascent + metrics.Descent) / 2, SKTextAlign.Center, font, pen);
            pen.Style = SKPaintStyle.Stroke;
        }
        Pixels.Invalidate(source);
    }

    public static string OverlayInstructions(AiTaskRequest request) =>
        string.Join("\n", request.Regions.Select(r => r.Number <= PromptRegion.Palette.Length
            ? $"Inside the {r.Ink.Name} rectangle: {r.Prompt}"
            : $"Inside the rectangle marked {r.Number} ({r.Ink.Name}): {r.Prompt}"))
        + "\nRemove all colored annotation lines and region numbers from the final image. Reconstruct the surface under those marks.";

    private static void ValidateFlux(PromptRegion[] regions, Guid[] keys)
    {
        var sources = regions.Where(r => r.Flux?.Role == FluxRegionRole.Source).Select(r => r.Number).ToHashSet();
        var used = new HashSet<int>();
        foreach (var region in regions)
        {
            if (region.Flux is not { } flux) continue;
            if (flux.Role == FluxRegionRole.Move)
            {
                if (!sources.Contains(flux.SourceNumber))
                    throw new InvalidOperationException("Select an enabled source region for the transfer.");
                used.Add(flux.SourceNumber);
            }
            if (flux.Role == FluxRegionRole.Reference &&
                (flux.ReferenceKey == Guid.Empty || !keys.Contains(flux.ReferenceKey) || flux.Crop is { Valid: false }))
                throw new InvalidOperationException("Select an attached reference image for the region.");
        }
        if (!used.SetEquals(sources))
            throw new InvalidOperationException("Choose the source region in a destination box.");
    }

    // BFL's final caption (after the upsampler) uses integer YXYX coordinates on a 1000-unit grid.
    public static string Coordinates(string prompt, PromptRegion[] regions, SKRectI frame,
        double widthFraction, double heightFraction, bool editing, bool fluxCaption = true,
        double leftFraction = 0, double topFraction = 0, Guid[]? referenceKeys = null)
    {
        var items = new List<object>();
        var phrases = new List<string> { prompt.Trim() };
        var keys = referenceKeys ?? [];
        if (fluxCaption && editing) ValidateFlux(regions, keys);
        int[] Box(PromptRegion region)
        {
            var rect = SKRectI.Intersect(frame, region.Bounds);
            if (rect.IsEmpty) throw new InvalidOperationException($"AI region {region.Number} is outside the input frame.");
            int X(int x) => (int)Math.Round(1000d * ((x - frame.Left) / (double)frame.Width * widthFraction + leftFraction));
            int Y(int y) => (int)Math.Round(1000d * ((y - frame.Top) / (double)frame.Height * heightFraction + topFraction));
            return [Y(rect.Top), X(rect.Left), Y(rect.Bottom), X(rect.Right)];
        }
        foreach (var region in regions)
        {
            var box = Box(region);
            if (!fluxCaption)
            {
                items.Add(new { region = region.Number, bbox = box, instruction = region.Prompt.Trim() });
                continue;
            }
            var id = $"object_{region.Number}";
            var desc = region.Prompt.Trim();
            if (!editing)
            {
                phrases.Add($"<{id}>: {desc}");
                items.Add(new { id, bbox = box, desc });
                continue;
            }
            var from = "ref_image_0";
            int[]? src = box, tgt = box;
            var action = "Edit";
            switch (region.Flux)
            {
                case { Role: FluxRegionRole.Source }:
                    continue; // The destination emits the single row for this pair.
                case { Role: FluxRegionRole.Move } move:
                    var origin = regions.Single(r => r.Number == move.SourceNumber);
                    src = Box(origin);
                    if (!string.IsNullOrWhiteSpace(origin.Prompt)) desc = $"{origin.Prompt.Trim()}. {desc}";
                    action = "Move";
                    break;
                case { Role: FluxRegionRole.Reference } reference:
                    from = $"ref_image_{Array.IndexOf(keys, reference.ReferenceKey) + 1}";
                    src = reference.Crop is { } crop ? [crop.Top, crop.Left, crop.Bottom, crop.Right] : [0, 0, 1000, 1000];
                    action = "Place";
                    break;
                case { Role: FluxRegionRole.Add }:
                    from = "target";
                    src = null;
                    action = "Add";
                    break;
                case { Role: FluxRegionRole.Remove }:
                    tgt = null;
                    action = "Remove";
                    break;
            }
            var source = src == null ? "" : $" from <{from}>";
            phrases.Add($"{action} <{id}>{source}: {desc}");
            items.Add(new { id, from, src_bbox = src, tgt_bbox = tgt, desc });
        }
        if (!fluxCaption) phrases.Add("Apply each instruction inside its bbox. Coordinates are [top, left, bottom, right] on a 0–1000 grid, measured from the top left.");
        return string.Join(" ", phrases) + " " + JsonSerializer.Serialize(items, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
}
