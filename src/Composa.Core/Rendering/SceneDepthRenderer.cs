using System.Buffers;
using System.Numerics;
using Composa.ColorManagement;
using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

/// <summary>Evaluates depth in document space and leaves all overlay feedback to the editor.</summary>
internal static class SceneDepthRenderer
{
    public static void Apply(SceneDepthEffect effect, SKBitmap backdrop, SKBitmap adjusted,
        double originX, double originY, double step, bool parallel)
    {
        if (effect.Kind == SceneDepthKind.SceneLight)
        {
            SceneLightRenderer.Apply(effect, backdrop, adjusted, originX, originY, step, parallel);
            return;
        }
        if (effect.Kind == SceneDepthKind.FocusBlur)
        {
            Focus(effect, backdrop, adjusted, originX, originY, step, parallel);
            return;
        }
        var sampler = effect.Sampler();
        var input = new PixelBuffer(backdrop);
        var output = new PixelBuffer(adjusted);
        var settings = effect.Controls;
        var fog = effect.Kind == SceneDepthKind.Fog;
        var profile = Pixels.ProfileOf(backdrop);
        using var converter = new RgbColorConverter(RgbProfile.Srgb, profile);
        var converted = new SKColor(converter.Convert(settings.FogColor));
        var transfer = profile.Transfer;
        var rFog = transfer.Decode(converted.Red / 255d, 0);
        var gFog = transfer.Decode(converted.Green / 255d, 1);
        var bFog = transfer.Decode(converted.Blue / 255d, 2);
        Rows(input.Height, parallel, y =>
        {
            var docY = (float)(originY + (y + .5) * step);
            for (var x = 0; x < input.Width; x++)
            {
                var v = input.Read(x, y);
                if (v.A <= 0) continue;
                var docX = (float)(originX + (x + .5) * step);
                var distance = sampler.Depth(docX, docY);
                if (!fog)
                {
                    var weight = sampler.WithBrush(docX, docY, SceneDepthSampler.Range(distance, settings));
                    if (weight < 1) output.Write(x, y, Mix(v, output.Read(x, y), weight));
                    continue;
                }
                if (!float.IsFinite(distance)) continue;
                var opacity = 1 - Math.Exp(-settings.Density * Math.Max(0, distance - settings.FogStart));
                if (opacity <= 0) continue;
                var straight = v.Straight;
                double Blend(double original, double tint, int channel) =>
                    transfer.Encode(transfer.Decode(original, channel) * (1 - opacity) + tint * opacity, channel);
                output.Write(x, y, new PixelValue((float)Blend(straight.R, rFog, 0), (float)Blend(straight.G, gFog, 1),
                    (float)Blend(straight.B, bFog, 2), v.A).Premultiplied);
            }
        });
    }

    private static PixelValue Mix(PixelValue p, PixelValue q, float weight) =>
        new(p.R + (q.R - p.R) * weight, p.G + (q.G - p.G) * weight, p.B + (q.B - p.B) * weight, p.A);

    private static void Focus(SceneDepthEffect effect, SKBitmap source, SKBitmap destination,
        double originX, double originY, double step, bool parallel)
    {
        var controls = effect.Controls;
        if (controls.Radius < .5) return;
        var input = new PixelBuffer(source);
        var output = new PixelBuffer(destination);
        var width = input.Width;
        var height = input.Height;
        var count = checked(width * height);
        var depth = new float[count];
        var radii = new float[count];
        var intermediate = new PixelValue[count];
        var sampler = effect.Sampler();
        var radius = (float)(controls.Radius / step);
        var focus = (float)controls.Focus;
        var range = (float)controls.FocusRange;
        Rows(height, parallel, y =>
        {
            var dy = (float)(originY + (y + .5) * step);
            for (var x = 0; x < width; x++)
            {
                var i = y * width + x;
                var dx = (float)(originX + (x + .5) * step);
                var z = depth[i] = sampler.Depth(dx, dy);
                if (!float.IsFinite(z)) continue;
                var blur = SceneDepthSampler.Smooth(range, Math.Min(1, range + .47f), MathF.Abs(z - focus));
                radii[i] = radius * sampler.WithBrush(dx, dy, blur);
            }
        });


        const int bins = 24;
        Rows(height, parallel, y => Convolve(y, width, horizontal: true));
        Rows(width, parallel, x => Convolve(x, height, horizontal: false));

        int Bin(float value) => Math.Clamp((int)(value * bins), 0, bins - 1);
        int Index(int fixedAxis, int moving, bool horizontal) => horizontal ? fixedAxis * width + moving : moving * width + fixedAxis;

        void Convolve(int axis, int length, bool horizontal)
        {
            var needsBlur = false;
            for (var p = 0; p < length; p++)
                if (radii[Index(axis, p, horizontal)] >= .75f) { needsBlur = true; break; }
            if (!needsBlur)
            {
                if (horizontal)
                    for (var p = 0; p < length; p++) intermediate[axis * width + p] = input.Read(p, axis);
                return;
            }

            var stride = length + 1;
            var prefix = ArrayPool<Vector4>.Shared.Rent(bins * stride);
            try
            {
                int present = 0;

                for (var p = 0; p < length; p++)
                {
                    var i = Index(axis, p, horizontal);
                    if (!float.IsFinite(depth[i])) continue;
                    var v = horizontal ? input.Read(p, axis) : intermediate[i];
                    if (v.A <= 0) continue;
                    var bin = Bin(depth[i]);
                    var bit = 1 << bin;
                    if ((present & bit) == 0)
                    {
                        Array.Clear(prefix, bin * stride, stride);
                        present |= bit;
                    }
                    prefix[bin * stride + p + 1] = new(v.R, v.G, v.B, v.A);
                }
                for (var active = (uint)present; active != 0; active &= active - 1)
                {
                    var offset = BitOperations.TrailingZeroCount(active) * stride;
                    var cumulative = Vector4.Zero;
                    for (var p = 1; p <= length; p++)
                    {
                        cumulative += prefix[offset + p];
                        prefix[offset + p] = cumulative;
                    }
                }

                for (var p = 0; p < length; p++)
                {
                    var i = Index(axis, p, horizontal);
                    var center = horizontal ? input.Read(p, axis) : input.Read(axis, p);
                    if (horizontal) intermediate[i] = center;
                    if (radii[i] < .75f || center.A <= 0) continue;
                    var z = depth[i];
                    var lo = Bin(z - .075f);
                    var hi = Bin(z + .145f);
                    var radiusPx = Math.Max(1, (int)MathF.Round(radii[i]));
                    var inner = Math.Max(1, (radiusPx + 1) / 3);
                    var middle = Math.Max(inner, (radiusPx * 2 + 1) / 3);
                    int band = present & (((1 << (hi - lo + 1)) - 1) << lo);
                    var sum = Vector4.Zero;
                    for (var active = (uint)band; active != 0; active &= active - 1)
                    {
                        var offset = BitOperations.TrailingZeroCount(active) * stride;
                        // Three weighted, nested, dense box sums approximate a Gaussian envelope.
                        // Every texel in the support contributes, even for large integer radii.
                        sum += .54f * Window(offset, p, inner) + .32f * Window(offset, p, middle)
                            + .14f * Window(offset, p, radiusPx);
                    }
                    if (sum.W <= 1e-7f) continue;
                    var scale = center.A / sum.W;
                    var result = new PixelValue(sum.X * scale, sum.Y * scale, sum.Z * scale, center.A);
                    if (horizontal) intermediate[i] = result;
                    else output.Write(axis, p, result);
                }
            }
            finally { ArrayPool<Vector4>.Shared.Return(prefix); }

            Vector4 Window(int offset, int p, int radiusPx)
            {
                var start = p - radiusPx;
                var end = p + radiusPx + 1;
                var sum = prefix[offset + Math.Min(end, length)] - prefix[offset + Math.Max(start, 0)];
                if (start < 0) sum += (prefix[offset + 1] - prefix[offset]) * -start;
                if (end > length) sum += (prefix[offset + length] - prefix[offset + length - 1]) * (end - length);
                return sum;
            }
        }
    }

    private static void Rows(int height, bool parallel, Action<int> run)
    {
        if (parallel) Parallel.For(0, height, run);
        else for (var row = 0; row < height; row++) run(row);
    }
}
