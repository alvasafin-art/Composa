using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using Composa.Vision;
using Composa.ColorManagement;
using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

/// <summary>Evaluates depth in document space and leaves all overlay feedback to the editor.</summary>
internal static class SceneDepthRenderer
{
    private static readonly ConditionalWeakTable<RgbProfile, FogTransfer> FogTransfers = new();
    private static readonly ConditionalWeakTable<SceneDepthControls, float[]> FogCurves = new();
    private static readonly ConditionalWeakTable<RgbProfile, LinearRgbTransform> MatteColorTransforms = new();
    private const int DepthLevels = 4096;

    private sealed class FogTransfer(RgbTransfer transfer)
    {
        private const int Steps = 4096;
        private readonly float[][] decode = Build(transfer, encode: false);
        private readonly float[][] encode = Build(transfer, encode: true);

        private static float[][] Build(RgbTransfer transfer, bool encode)
        {
            var tables = new float[3][];
            for (var c = 0; c < tables.Length; c++)
            {
                var table = tables[c] = new float[Steps + 1];
                for (var i = 0; i <= Steps; i++)
                {
                    var value = i / (double)Steps;
                    table[i] = (float)(encode ? transfer.Encode(value, c) : transfer.Decode(value, c));
                }
            }
            return tables;
        }

        private static float Lookup(float[] values, float value)
        {
            var x = Math.Clamp(value, 0, 1) * Steps;
            var a = Math.Min((int)x, Steps - 1);
            return values[a] + (values[a + 1] - values[a]) * (x - a);
        }

        public float Decode(float v, int c) => Lookup(decode[c], v);
        public float Encode(float v, int c) => Lookup(encode[c], v);
    }
    public static void Apply(SceneDepthEffect effect, SKBitmap backdrop, SKBitmap adjusted,
        double originX, double originY, double step, bool parallel)
    {
        if (RelativeSceneDepth.DetailOf(effect.Map).HasValue && effect.Kind is (SceneDepthKind.Fog or SceneDepthKind.FocusBlur))
        {
            RelativeDepthRenderer.Apply(effect, backdrop, adjusted, originX, originY, step, parallel);
            return;
        }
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
        var tint = Vector3.Zero;
        FogTransfer? transfer = null;
        LinearRgbTransform? matteColor = null;
        float[]? curve = null;
        (float Upper, float Lower)? skyFog = null;
        if (fog)
        {
            var profile = Pixels.ProfileOf(backdrop);
            using var converter = new RgbColorConverter(RgbProfile.Srgb, profile);
            var converted = new SKColor(converter.Convert(settings.FogColor));
            transfer = FogTransfers.GetValue(profile, p => new(p.Transfer));
            if (effect.Coverage is { IsCurrent: true })
                matteColor = MatteColorTransforms.GetValue(profile, p => new(RgbProfile.Srgb, p));
            tint = new(transfer.Decode(converted.Red / 255f, 0), transfer.Decode(converted.Green / 255f, 1),
                transfer.Decode(converted.Blue / 255f, 2));
            curve = FogCurves.GetValue(settings, settings =>
            {
                var values = new float[DepthLevels + 1];
                for (var i = 0; i <= DepthLevels; i++)
                    values[i] = (float)(1 - Math.Exp(-settings.Density * Math.Max(0, i / (double)DepthLevels - settings.FogStart)));
                return values;
            });
            // An atmospheric background still picks up haze, with more haze
            // toward the horizon than overhead. Missing depth stays separate.
            var skyExposure = settings.Density * Math.Max(0, 1 - settings.FogStart);
            skyFog = ((float)(1 - Math.Exp(-.10 * skyExposure)), (float)(1 - Math.Exp(-.55 * skyExposure)));
        }
        Func<float, float> opacityAtDepth = Weight;
        Rows(input.Height, parallel, y =>
        {
            var docY = (float)(originY + (y + .5) * step);
            for (var x = 0; x < input.Width; x++)
            {
                var v = input.Read(x, y);
                if (v.A <= 0) continue;
                var docX = (float)(originX + (x + .5) * step);
                var weightAtDepth = DepthWeight(docX, docY);
                if (!fog)
                {
                    var weight = sampler.WithBrush(docX, docY, weightAtDepth.Opacity);
                    if (weight < 1) output.Write(x, y, Mix(v, output.Read(x, y), weight));
                    continue;
                }
                var opacity = weightAtDepth.Opacity;
                if (opacity <= 0) continue;
                var straight = v.Straight;
                var differential = weightAtDepth.DistantTransmission;
                var (r, g, b) = differential != 0 && matteColor != null
                    ? matteColor.Map(weightAtDepth.DistantColor.X, weightAtDepth.DistantColor.Y, weightAtDepth.DistantColor.Z)
                    : default;
                // C = aF + (1-a)B. Remove the estimated old distant
                // contribution before adding its fogged replacement. Applying
                // the distant weight directly to C would retain a dark fringe
                // and tint the foreground that already shares this pixel.
                float Blend(float original, float fogColor, double distant, int channel)
                {
                    var source = transfer!.Decode(original, channel);
                    var limit = Math.Min(MathF.Abs(differential), source);
                    var signedLimit = MathF.CopySign(limit, differential);
                    var inherited = Math.Clamp((float)distant, Math.Min(0, signedLimit), Math.Max(0, signedLimit));
                    return transfer.Encode(source * (1 - opacity + differential) + fogColor * opacity - inherited, channel);
                }
                output.Write(x, y, new PixelValue(Blend(straight.R, tint.X, r, 0), Blend(straight.G, tint.Y, g, 1),
                    Blend(straight.B, tint.Z, b, 2), v.A).Premultiplied);
            }
        });

        SceneDepthCoverage.EffectSample DepthWeight(float x, float y)
        {
            if (!sampler.HasCoverage) return new(Weight(sampler.Depth(x, y)), 0, default);
            if (step <= 1.35) return sampler.EvaluateCoverage(x, y, opacityAtDepth, interpolate: true, splitColor: fog, skyFog);
            var offset = (float)(step * .25);
            return sampler.EvaluateCoverage(x - offset, y - offset, opacityAtDepth, interpolate: false, splitColor: fog, skyFog)
                .Add(sampler.EvaluateCoverage(x + offset, y - offset, opacityAtDepth, interpolate: false, splitColor: fog, skyFog))
                .Add(sampler.EvaluateCoverage(x - offset, y + offset, opacityAtDepth, interpolate: false, splitColor: fog, skyFog))
                .Add(sampler.EvaluateCoverage(x + offset, y + offset, opacityAtDepth, interpolate: false, splitColor: fog, skyFog)).Scale(.25f);
        }

        float Weight(float z)
        {
            if (!fog) return SceneDepthSampler.Range(SceneDepthCoverage.Sample.RangeDepth(z), settings);
            // Covered sky uses its own atmospheric response. Unclassified depth has no fog.
            if (!float.IsFinite(z)) return 0;
            var p = Math.Clamp(z, 0, 1) * DepthLevels;
            var i = Math.Min((int)p, DepthLevels - 1);
            return curve![i] + (curve[i + 1] - curve[i]) * (p - i);
        }
    }

    internal static void ApplyRangeGesture(SceneDepthEffect effect, SKBitmap backdrop, SKBitmap adjusted,
        SKBitmap output, double step)
    {
        var sampler = effect.Sampler();
        var input = new PixelBuffer(backdrop);
        var graded = new PixelBuffer(adjusted);
        var pixels = new PixelBuffer(output);
        var response = SceneDepthCoverage.RangeResponse(effect.Controls);
        var offset = (float)(step * .25);
        Rows(input.Height, true, y =>
        {
            var dy = (float)((y + .5) * step);
            for (var x = 0; x < input.Width; x++)
            {
                var value = input.Read(x, y);
                if (value.A <= 0) { pixels.Write(x, y, value); continue; }
                var dx = (float)((x + .5) * step);
                var weight = sampler.WithBrush(dx, dy, sampler.RangeGesture(dx, dy, offset, response));
                pixels.Write(x, y, weight <= 0 ? value : Mix(value, graded.Read(x, y), weight));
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
