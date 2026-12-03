using System.Numerics;
using Composa.ColorManagement;
using Composa.Model;
using Composa.Rendering;

namespace Composa.Vision;

public sealed partial class SceneDepthCoverage
{
    private static readonly Lazy<float[]> LinearSrgb = new(() => Enumerable.Range(0, 256)
        .Select(n => (float)RgbProfile.Srgb.Transfer.Decode(n / 255.0, 0)).ToArray());

    // Opacity and the differential transmission of the distant component.
    // DistantColor is already weighted by DistantTransmission, in linear sRGB.
    internal readonly record struct EffectSample(float Opacity, float DistantTransmission, Vector3 DistantColor)
    {
        public EffectSample Add(EffectSample other) => new(Opacity + other.Opacity,
            DistantTransmission + other.DistantTransmission, DistantColor + other.DistantColor);
        public EffectSample Scale(float amount) => new(Opacity * amount, DistantTransmission * amount, DistantColor * amount);
    }

    internal EffectSample Evaluate(float x, float y, Func<float, float> response, float smoothing, bool interpolate,
        bool splitColor, float? skyOpacity = null)
    {
        if (!(x >= 0 && y >= 0 && x < Width && y < Height)) return default;
        var colors = splitColor && optical != null ? LinearSrgb.Value : null;
        if (!IsCurrent || !interpolate) return AtIndex((int)y * Width + (int)x);
        var px = Math.Clamp(x - .5f, 0, Width - 1);
        var py = Math.Clamp(y - .5f, 0, Height - 1);
        var left = (int)px;
        var top = (int)py;
        var u = px - left;
        var v = py - top;
        var a = AtIndex(top * Width + left);
        if (u < .001f && v < .001f) return a;
        var right = Math.Min(left + 1, Width - 1);
        var bottom = Math.Min(top + 1, Height - 1);
        var upper = a.Scale(1 - u).Add(AtIndex(top * Width + right).Scale(u));
        var lower = AtIndex(bottom * Width + left).Scale(1 - u).Add(AtIndex(bottom * Width + right).Scale(u));
        return upper.Scale(1 - v).Add(lower.Scale(v));

        EffectSample AtIndex(int index)
        {
            var packed = samples[index];
            var near = packed & Missing;
            var far = (packed >> 12) & Missing;
            var front = Foreground(index, smoothing);
            if (front >= 1 || near == far) return new(Response(near), 0, default);
            var b = Response(far);
            if (skyOpacity.HasValue && far == SkyCode && near < FarCode && optical != null)
            {
                // Pure sky samples carry the low-air mixture in DVC3's
                // two layers. A solid/sky matte samples that same backdrop
                // continuously, leaving both alpha lanes and RGB intact.
                var low = NearbySkyMixture(index);
                b += (response(1) - b) * low;
            }
            if (front <= 0) return new(b, 0, default);
            var a = Response(near);
            var opacity = a * front + b * (1 - front);
            var color = optical == null ? 0 : optical[index] & 0x00ffffff;
            if (colors == null || color == 0) return new(opacity, 0, default);
            // The contribution vanishes continuously at both unmixed endpoints.
            // A mostly distant pixel already supplies its own best color estimate.
            var factor = (b - a) * (1 - front) * SceneDepthSampler.Smooth(0, .18f, front);
            var linear = new Vector3(colors[(int)(color >> 16)], colors[(int)(color >> 8) & 255],
                colors[(int)color & 255]);
            return new(opacity, factor, linear * factor);
        }

        float Response(uint code) => code == SkyCode && skyOpacity.HasValue ? skyOpacity.Value : response(Decode(code));
    }

    private float NearbySkyMixture(int index)
    {
        var x = index % Width;
        var y = index / Width;
        var sum = 0f;
        var weight = 0f;
        for (var yy = Math.Max(0, y - 2); yy <= Math.Min(Height - 1, y + 2); yy++)
        for (var xx = Math.Max(0, x - 2); xx <= Math.Min(Width - 1, x + 2); xx++)
            Add(xx, yy);
        if (weight == 0)
        {
            for (var radius = 3; radius <= 12; radius += 3)
            {
                Add(x - radius, y); Add(x + radius, y); Add(x, y - radius); Add(x, y + radius);
                Add(x - radius, y - radius); Add(x + radius, y - radius);
                Add(x - radius, y + radius); Add(x + radius, y + radius);
                if (weight > 0) break;
            }
        }
        return weight > 0 ? sum / weight : 0;

        void Add(int xx, int yy)
        {
            if ((uint)xx >= Width || (uint)yy >= Height) return;
            var other = yy * Width + xx;
            if ((optical![other] & 0x00ffffff) != 0) return;
            var packed = samples[other];
            var near = packed & Missing;
            var far = (packed >> 12) & Missing;
            if (!(near == FarCode && far == SkyCode) && !(near == SkyCode && far == Missing)) return;
            var dx = xx - x;
            var dy = yy - y;
            var evidence = 1f / (dx * dx + dy * dy + 1);
            weight += evidence;
            if (near == FarCode) sum += evidence * (packed >> 24) / 255f;
        }
    }

    internal static float[] RangeResponse(SceneDepthControls controls)
    {
        var response = new float[Missing + 1];
        for (uint code = 0; code <= Missing; code++)
            response[code] = SceneDepthSampler.Range(Sample.RangeDepth(Decode(code)), controls);
        return response;
    }

    internal float RangeAt(float x, float y, float[] response, float smoothing)
    {
        if (!(x >= 0 && y >= 0 && x < Width && y < Height)) return 0;
        var index = (int)y * Width + (int)x;
        var packed = samples[index];
        var near = packed & Missing;
        var far = (packed >> 12) & Missing;
        if (near == far) return response[near];
        var front = Foreground(index, smoothing);
        return response[near] * front + response[far] * (1 - front);
    }

    private float Foreground(int index, float smoothing)
    {
        var raw = (samples[index] >> 24) * (1f / 255);
        if (optical == null) return raw;
        var smooth = (optical[index] >> 24) * (1f / 255);
        return raw + (smooth - raw) * smoothing;
    }

    private static Vector3 FeatureColor(Vector3 feature)
    {
        var redMinusGreen = feature.X / .88f;
        var greenMinusBlue = feature.Y;
        var green = (4 * feature.Z - redMinusGreen + greenMinusBlue) / 3;
        return new(green + redMinusGreen, green, green - greenMinusBlue);
    }

    private static uint PackColor(Vector3 rgb, bool preserveBlack = false)
    {
        static uint Byte(float value) => (uint)MathF.Round(255 * Math.Clamp(value, 0, 1));
        var packed = (Byte(rgb.X) << 16) | (Byte(rgb.Y) << 8) | Byte(rgb.Z);
        return preserveBlack ? packed : Math.Max(1, packed);
    }

    // Regularize projected opacity over the optical edge, using only neighbors
    // that share its two depth layers. Separately collect the unoccluded color
    // of each layer for the mixed samples. No source RGB is blurred.
    private static void RefineLocalMatte(uint[] input, uint[] output, PixelBuffer rgb, int width, int height, CancellationToken token)
    {
        Parallel.For(0, height, new ParallelOptions { CancellationToken = token }, y =>
        {
            for (var x = 0; x < width; x++)
            {
                var index = y * width + x;
                var packed = input[index];
                var fallback = output[index];
                var n = packed & Missing;
                var f = (packed >> 12) & Missing;
                var raw = packed >> 24;
                output[index] = fallback | (raw << 24);
                if (n >= SkyCode || f >= SkyCode || f <= n + 100) continue;
                var near = n * (1f / FarCode);
                var far = f * (1f / FarCode);
                var original = (255 - raw) * (1f / 255);
                var color = ColorFeature(rgb.Read(x, y));
                float sum = 0, total = 0, backgroundMass = 0, foregroundMass = 0;
                float opticalSum = 0, opticalMass = 0;
                Vector3 background = default, foreground = default;
                for (var v = Math.Max(0, y - 3); v <= Math.Min(height - 1, y + 3); v++)
                for (var u = Math.Max(0, x - 3); u <= Math.Min(width - 1, x + 3); u++)
                {
                    var radius = (u - x) * (u - x) + (v - y) * (v - y);
                    if (radius > 10) continue;
                    var other = input[v * width + u];
                    var a = other & Missing;
                    var b = (other >> 12) & Missing;
                    if (a >= SkyCode || b >= SkyCode) continue;
                    var nearAt = a * (1f / FarCode);
                    var farAt = b * (1f / FarCode);
                    var fraction = (255 - (other >> 24)) * (1f / 255);
                    if (b <= a + 100)
                    {
                        if (MathF.Abs(nearAt - near) < .025f) fraction = 0;
                        else if (MathF.Abs(nearAt - far) < .043f) fraction = 1;
                        else continue;
                    }
                    else if (MathF.Abs(nearAt - near) > .042f || MathF.Abs(farAt - far) > .085f) continue;

                    var neighbor = ColorFeature(rgb.Read(u, v));
                    var spatial = 1 / (1 + .36f * radius);
                    var difference = Vector3.DistanceSquared(neighbor, color);
                    var amount = spatial / (1 + 430 * difference + 24000 * difference * difference);
                    total += amount;
                    sum += fraction * amount;
                    // A one-pixel optical footprint gives a fractional response
                    // even when a hard, high-contrast label changed between
                    // adjacent samples. Bound this to the two matching depths.
                    var footprint = radius switch { 0 => 1f, 1 => .76f, 2 => .60f, 4 => .34f,
                        5 => .25f, 8 => .11f, 9 => .08f, 10 => .05f, _ => 0f };
                    opticalSum += fraction * footprint;
                    opticalMass += footprint;
                    if (radius == 0) continue;
                    var farMark = spatial * SceneDepthSampler.Smooth(.73f, .995f, fraction);
                    var nearMark = spatial * (1 - SceneDepthSampler.Smooth(.005f, .26f, fraction));
                    background += neighbor * farMark; backgroundMass += farMark;
                    foreground += neighbor * nearMark; foregroundMass += nearMark;
                }
                if (total <= 0) continue;
                var next = sum / total;
                if (backgroundMass > .1f)
                {
                    background /= backgroundMass;
                    fallback = PackColor(FeatureColor(background));
                    if (foregroundMass > .11f)
                    {
                        foreground /= foregroundMass;
                        var axis = background - foreground;
                        var separation = axis.LengthSquared();
                        if (separation > .0015f)
                        {
                            var along = Math.Clamp(Vector3.Dot(color - foreground, axis) / separation, 0, 1);
                            var error = Vector3.DistanceSquared(color, foreground + axis * along);
                            var explained = (1 - SceneDepthSampler.Smooth(.08f, .54f, error / separation)) *
                                SceneDepthSampler.Smooth(.12f, .76f, Math.Min(backgroundMass, foregroundMass));
                            next += (along - next) * explained * .70f;
                        }
                    }
                }
                if (opticalMass > 0 && foregroundMass > .10f && backgroundMass > .10f)
                {
                    var area = opticalSum / opticalMass;
                    var edgeStrength = 1 - .50f * SceneDepthSampler.Smooth(.19f, .48f, MathF.Abs(area - original));
                    next += (area - next) * (.94f * edgeStrength);
                }
                if (original == 0 && next < .024f) next = 0;
                if (original == 1 && next > .975f) next = 1;
                output[index] = fallback | ((uint)MathF.Round(255 * (1 - next)) << 24);
            }
        });
    }
}
