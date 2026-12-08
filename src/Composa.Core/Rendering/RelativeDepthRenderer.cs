using System.Numerics;
using System.Runtime.CompilerServices;
using Composa.ColorManagement;
using Composa.Model;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Rendering;

/// <summary>Atmospheric attenuation and a circular aperture for relative photographic depth.</summary>
internal static class RelativeDepthRenderer
{
    private static readonly Vector3 DefaultAir = new(.78f, .82f, .86f);
    private static readonly ConditionalWeakTable<MoGeMap, AirColor> AirByMap = new();
    private sealed record AirColor(Vector3 Color);

    private static readonly Vector2[] Aperture = Enumerable.Range(0, 64).Select(i =>
    {
        var r = MathF.Sqrt((i + .5f) / 64);
        var theta = i * (Math.PI * (3 - Math.Sqrt(5)));
        return new Vector2(r * (float)Math.Cos(theta), r * (float)Math.Sin(theta));
    }).ToArray();

    internal static void Apply(SceneDepthEffect effect, SKBitmap backdrop, SKBitmap output,
        double x0, double y0, double step, bool parallel)
    {
        var input = new PixelBuffer(backdrop);
        var destination = new PixelBuffer(output);
        var sampler = effect.Sampler();
        var settings = effect.Controls;
        var map = effect.Map;
        var profile = Pixels.ProfileOf(backdrop);
        var toSrgb = profile.Equals(RgbProfile.Srgb) ? null : new EncodedRgbTransform(profile, RgbProfile.Srgb);

        void ForRows(Action<int> paint)
        {
            if (parallel) Parallel.For(0, input.Height, paint);
            else for (var row = 0; row < input.Height; row++) paint(row);
        }

        float DocX(int col) => (float)(x0 + (col + .5) * step);
        float DocY(int row) => (float)(y0 + (row + .5) * step);
        float Depth(int col, int row, PixelValue sample)
        {
            var point = sampler.MapPoint(new(DocX(col), DocY(row)));
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || point.X < 0 || point.Y < 0 ||
                point.X >= map.Width || point.Y >= map.Height) return float.NaN;
            var straight = sample.Straight;
            var reference = new Vector3(straight.R, straight.G, straight.B);
            if (toSrgb != null) reference = toSrgb.Map(reference);
            return SampleDepth(map, point, reference, (float)settings.EdgeSmoothing);
        }

        if (effect.Kind == SceneDepthKind.Fog)
        {
            var tint = settings.AutoFogColor && settings.SampledAirColor == null ? AirByMap.GetValue(map, m => EstimateAir(m, null)).Color :
                Rgb(settings.AutoFogColor ? settings.SampledAirColor!.Value : settings.FogColor);
            if (!profile.Equals(RgbProfile.Srgb)) tint = new EncodedRgbTransform(RgbProfile.Srgb, profile).Map(tint);
            var start = (float)settings.FogStart;
            var denominator = Math.Max(1e-3f, 1 - start);
            ForRows(y =>
            {
                for (var x = 0; x < input.Width; x++)
                {
                    var pixel = input.Read(x, y);
                    if (pixel.A <= 0) continue;
                    var z = Depth(x, y, pixel);
                    if (!float.IsFinite(z)) continue;
                    var distance = Math.Clamp((z - start) / denominator, 0, 1);
                    var opacity = 1 - MathF.Exp(-(float)settings.Density * MathF.Pow(distance, (float)settings.FogFalloff));
                    var fog = sampler.WithBrush(DocX(x), DocY(y), opacity);
                    if (fog <= 0) continue;
                    var p = pixel.Straight;
                    var color = new Vector3(p.R, p.G, p.B);
                    var rgb = Vector3.Lerp(color, new Vector3(Vector3.Dot(color, RelativeSceneDepth.Luma)), (float)settings.FogDesaturation * fog);
                    rgb = Vector3.Lerp(rgb, tint, fog) * pixel.A;
                    destination.Write(x, y, new(rgb.X, rgb.Y, rgb.Z, pixel.A));
                }
            });
            return;
        }

        var radius = (float)(settings.Radius / step);
        if (radius <= .1f) return;
        var sharp = (float)settings.FocusRange * .5f;
        var focus = (float)settings.Focus;
        var samples = new (float Depth, float Radius, float Highlight)[input.Width * input.Height];
        var offsets = Aperture.Select(tap => (X: (int)MathF.Floor(tap.X * radius + .5f),
            Y: (int)MathF.Floor(tap.Y * radius + .5f), Distance: tap.Length() * radius)).ToArray();
        var highlightThreshold = (float)settings.BlurHighlightThreshold;
        var highlightScale = 4 * (float)settings.BlurHighlights;
        ForRows(y =>
        {
            for (var x = 0; x < input.Width; x++)
            {
                var pixel = input.Read(x, y);
                var z = Depth(x, y, pixel);
                if (!float.IsFinite(z)) continue;
                var coc = radius * Math.Clamp((MathF.Abs(z - focus) - sharp) / Math.Max(.001f, 1 - sharp), 0, 1);
                var p = pixel.Straight;
                var luma = Vector3.Dot(new(p.R, p.G, p.B), RelativeSceneDepth.Luma);
                var hot = Math.Max(0, luma - highlightThreshold) / Math.Max(.001f, 1 - highlightThreshold);
                samples[y * input.Width + x] = (z, coc, 1 + highlightScale * hot * hot);
            }
        });

        var cell = radius / 8;
        float Share(float coc) { var ratio = cell / Math.Max(cell, coc); return ratio * ratio; }
        ForRows(y =>
        {
            for (var x = 0; x < input.Width; x++)
            {
                var center = samples[y * input.Width + x];
                if (center.Highlight <= 0) continue;
                var original = input.Read(x, y);
                var strength = sampler.WithBrush(DocX(x), DocY(y), 1);
                if (strength <= 0) continue;
                var behind = SceneDepthSampler.Smooth(.05f, .15f, center.Radius / radius);
                var total = Share(center.Radius) * center.Highlight;
                var sum = original * total;
                foreach (var (dx, dy, distance) in offsets)
                {
                    var sx = Math.Clamp(x + dx, 0, input.Width - 1);
                    var sy = Math.Clamp(y + dy, 0, input.Height - 1);
                    var other = samples[sy * input.Width + sx];
                    if (other.Highlight <= 0 || other.Radius < distance) continue;
                    var weight = Share(Math.Max(center.Radius, other.Radius)) * other.Highlight;
                    if (other.Depth > center.Depth + 1e-4f) weight *= behind;
                    if (weight > 0)
                    {
                        sum += input.Read(sx, sy) * weight;
                        total += weight;
                    }
                }
                destination.Write(x, y, sum * (strength / total) + original * (1 - strength));
            }
        });
    }

    private static float SampleDepth(MoGeMap map, SKPoint point, Vector3 source, float snap)
    {
        var x = point.X - .5f; var y = point.Y - .5f;
        var bilinear = RelativeSceneDepth.Bilinear(map.Depth, map.Width, map.Height, x, y) - 1;
        if (snap <= 0) return bilinear;
        var left = (int)MathF.Floor(x) - 1;
        var top = (int)MathF.Floor(y) - 1;
        var minimum = 2f; var maximum = 1f;
        Span<int> indices = stackalloc int[16];
        for (var iy = 0; iy < 4; iy++)
        for (var ix = 0; ix < 4; ix++)
        {
            var i = Math.Clamp(top + iy, 0, map.Height - 1) * map.Width + Math.Clamp(left + ix, 0, map.Width - 1);
            indices[iy * 4 + ix] = i;
            minimum = Math.Min(minimum, map.Depth[i]);
            maximum = Math.Max(maximum, map.Depth[i]);
        }
        var edge = SceneDepthSampler.Smooth(.02f, .04f, maximum - minimum);
        if (edge <= 0) return bilinear;
        var sigma = .25f - .21f * snap;
        var scale = .5f / (sigma * sigma);
        var sum = 0f; var total = 0f;
        for (var iy = 0; iy < 4; iy++)
        for (var ix = 0; ix < 4; ix++)
        {
            var i = indices[iy * 4 + ix];
            var rgb = new Vector3(map.Normal[i * 3], map.Normal[i * 3 + 1], map.Normal[i * 3 + 2]);
            var dx = left + ix - x; var dy = top + iy - y;
            var weight = MathF.Exp(-.5f * (dx * dx + dy * dy) - scale * Vector3.DistanceSquared(rgb, source));
            total += weight;
            sum += weight * (map.Depth[i] - 1);
        }
        return total > 1e-6f ? bilinear + edge * (sum / total - bilinear) : bilinear;
    }

    private static Vector3 Rgb(uint color) => new(((color >> 16) & 255) / 255f, ((color >> 8) & 255) / 255f, (color & 255) / 255f);

    internal static uint AirFromPhoto(MoGeMap map, SKBitmap photo)
    {
        var rgb = EstimateAir(map, photo).Color * 255;
        return (uint)new SKColor((byte)MathF.Round(rgb.X), (byte)MathF.Round(rgb.Y), (byte)MathF.Round(rgb.Z));
    }

    private static AirColor EstimateAir(MoGeMap map, SKBitmap? photo)
    {
        // A small full-picture sample keeps the color identical across independently rendered bands.
        var histogram = new int[256];
        var scale = Math.Min(1d, 256d / Math.Max(map.Width, map.Height));
        var width = Math.Max(1, (int)Math.Round(map.Width * scale));
        var height = Math.Max(1, (int)Math.Round(map.Height * scale));
        using var small = photo == null ? null : Pixels.NewColor(width, height);
        if (small != null)
        {
            using var canvas = new SKCanvas(small);
            canvas.DrawImage(Pixels.ImageOf(photo!), SKRect.Create(width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }
        var colors = small == null ? default : new PixelBuffer(small);
        int count = 0;
        var depths = new float[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var sx = (x + .5f) * map.Width / width - .5f;
            var sy = (y + .5f) * map.Height / height - .5f;
            var d = RelativeSceneDepth.Bilinear(map.Depth, map.Width, map.Height, sx, sy) - 1;
            depths[y * width + x] = d;
            if (small != null && colors.Read(x, y).A == 0) continue;
            count++;
            histogram[Math.Clamp((int)(d * 255.999f), 0, 255)]++;
        }
        var threshold = 0;
        for (var covered = histogram[0]; threshold < 255 && covered < (int)(count * .98);)
            covered += histogram[++threshold];
        var sum = Vector3.Zero; float used = 0;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            if (depths[y * width + x] < threshold / 255f) continue;
            if (small != null)
            {
                var pixel = colors.Read(x, y);
                sum += new Vector3(pixel.R, pixel.G, pixel.B);
                used += pixel.A;
                continue;
            }
            var sx = (x + .5f) * map.Width / width - .5f;
            var sy = (y + .5f) * map.Height / height - .5f;
            var left = Math.Clamp((int)MathF.Floor(sx), 0, map.Width - 1);
            var top = Math.Clamp((int)MathF.Floor(sy), 0, map.Height - 1);
            var right = Math.Min(left + 1, map.Width - 1);
            var bottom = Math.Min(top + 1, map.Height - 1);
            sum += Vector3.Lerp(Vector3.Lerp(ReadGuide(left, top), ReadGuide(right, top), sx - left),
                Vector3.Lerp(ReadGuide(left, bottom), ReadGuide(right, bottom), sx - left), sy - top);
            used++;
        }
        return new(used == 0 ? DefaultAir : Vector3.Dot(sum / used, RelativeSceneDepth.Luma) < .35f
            ? (sum / used + DefaultAir) * .5f : sum / used);

        Vector3 ReadGuide(int x, int y)
        {
            var i = (y * map.Width + x) * 3;
            return new(map.Normal[i], map.Normal[i + 1], map.Normal[i + 2]);
        }
    }

    private sealed class EncodedRgbTransform(RgbProfile from, RgbProfile to)
    {
        private readonly LinearRgbTransform linear = new(from, to);

        public Vector3 Map(Vector3 rgb)
        {
            var (r, g, b) = linear.Map((float)from.Transfer.Decode(rgb.X, 0), (float)from.Transfer.Decode(rgb.Y, 1),
                (float)from.Transfer.Decode(rgb.Z, 2));
            return new Vector3((float)to.Transfer.Encode(r, 0), (float)to.Transfer.Encode(g, 1), (float)to.Transfer.Encode(b, 2));
        }
    }
}
