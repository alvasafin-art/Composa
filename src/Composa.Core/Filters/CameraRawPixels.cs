using System.Runtime.CompilerServices;
using System.Buffers;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Filters;

public enum CameraRawPreviewMode { Grade, HighlightClipping, ShadowClipping, SharpenMask, PointRange }

/// <summary>Inspector-only overlays. Kept outside the filter settings and saved document.</summary>
public readonly record struct CameraRawPreview(CameraRawPreviewMode Mode, int PointIndex = 0,
    bool ShadowWarning = false, bool HighlightWarning = false);

/// <summary>
/// The Camera Raw Filter's pixel pipeline on premultiplied RGBA, in this order: calibration, white balance and the
/// Light and Color sliders, the curve, the color mixer and grading, the Effects (texture, clarity, dehaze, glow,
/// vignette, grain), optics, then detail (noise reduction and sharpening). Local stages share straight color until a spatial stage or the output
/// requires premultiplied pixels. <c>scale</c> is picture pixels per layer pixel, so radii given
/// in layer pixels land the same on a reduced preview.
/// </summary>
public static unsafe partial class CameraRawPixels
{
    /// <summary>A new bitmap with the grade applied; the source is left as it is.</summary>
    public static SKBitmap Apply(SKBitmap source, CameraRawSettings settings, double scale = 1, uint seed = 0) =>
        Apply(source, settings, scale, seed, default(CameraRawPreview));

    public static SKBitmap Apply(SKBitmap source, CameraRawSettings settings, CancellationToken cancellation, double scale = 1, uint seed = 0) =>
        Apply(source, settings, scale, seed, default(CameraRawPreview), cancellation: cancellation);

    internal static SKBitmap Apply(SKBitmap source, CameraRawSettings settings, double scale, uint seed, CameraRawPreview preview,
        DraftCache? cache = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var s = settings.Normalized();
        bool clipping = preview.Mode is CameraRawPreviewMode.HighlightClipping or CameraRawPreviewMode.ShadowClipping;
        if (clipping)
        {
            foreach (var group in new[] { CameraRawGroup.Calibration, CameraRawGroup.Curve, CameraRawGroup.Mixer,
                CameraRawGroup.Grading, CameraRawGroup.Effects, CameraRawGroup.Optics, CameraRawGroup.Detail, CameraRawGroup.Geometry })
                s = s.Without(group);
        }
        CameraRawPointColor? point = preview.Mode == CameraRawPreviewMode.PointRange && (uint)preview.PointIndex < (uint)s.Mixer.Points.Length
            ? s.Mixer.Points[preview.PointIndex] : null;
        bool sharpenMask = preview.Mode == CameraRawPreviewMode.SharpenMask;
        if (scale <= 0) scale = 1;
        if (preview == default && (cache == null || !s.AdjustsEffects) && source.ColorType == SKColorType.Rgba8888 &&
            (long)source.Width * source.Height >= 1024 && (s.AdjustsLight || s.AdjustsColor) && HasIndependentTone(s) &&
            !s.Geometry.Adjusts && !s.Calibration.Adjusts && !s.Curve.Adjusts && !s.Mixer.Adjusts && !s.Grading.Adjusts &&
            !s.Optics.Adjusts && !s.Detail.Adjusts && (!s.AdjustsEffects || HasOnlyClarity(s)))
            return ApplyIndependentTone(source, s, scale, cancellation);

        var spatial = s.Texture != 0 || s.Clarity != 0 || s.Glow > 0;
        if (cache != null && spatial)
            cache.SetInput(source, settings.Without(CameraRawGroup.Effects).Without(CameraRawGroup.Detail).Without(CameraRawGroup.Optics), point);
        bool hasPrefix = spatial && cache?.Prefix != null;
        var result = hasPrefix ? Pixels.Clone(cache!.Prefix!) : s.Geometry.Adjusts ? s.Geometry.Apply(source) : Pixels.Clone(source);
        if (s.IsIdentity && preview == default) return result;
        var floating = result.ColorType == SKColorType.RgbaF32;
        try
        {
            ApplyLocal(result, s, scale, seed, point, spatial ? cache : null, hasPrefix, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (s.Optics.Adjusts) Optics(result, s.Optics, scale, cancellation);
            if (s.Detail.Adjusts || sharpenMask)
                Detail((byte*)result.GetPixels(), result.Width, result.Height, result.RowBytes, s.Detail, scale, floating, sharpenMask, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (clipping) ShowClippedChannels(result, preview.Mode == CameraRawPreviewMode.ShadowClipping);
            else if (preview.Mode == CameraRawPreviewMode.Grade) PaintClipping(result, preview.ShadowWarning, preview.HighlightWarning);
            Pixels.Invalidate(result);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private static void ShowClippedChannels(SKBitmap bitmap, bool shadows)
    {
        var floating = bitmap.ColorType == SKColorType.RgbaF32;
        var pixels = (byte*)bitmap.GetPixels();
        ForRows(bitmap.Height, y =>
        {
            var row = pixels + (long)y * bitmap.RowBytes;
            for (var x = 0; x < bitmap.Width; x++)
            {
                var p = row + x * bitmap.BytesPerPixel;
                if (Alpha(p, floating) == 0) continue;
                Read(p, floating, out var r, out var g, out var b);
                Write(p, Channel(r), Channel(g), Channel(b), floating);
            }
        });
        int Channel(double value) => shadows ? (value <= 0.5 / 255 ? 0 : 1) : (value >= 254.5 / 255 ? 1 : 0);
    }

    private static void PaintClipping(SKBitmap result, bool shadows, bool highlights)
    {
        if (!shadows && !highlights || result.ColorType is not (SKColorType.Rgba8888 or SKColorType.RgbaF32)) return;
        var floating = result.ColorType == SKColorType.RgbaF32;
        var pixels = (byte*)result.GetPixels();
        ForRows(result.Height, y =>
        {
            var row = pixels + (long)y * result.RowBytes;
            for (var x = 0; x < result.Width; x++)
            {
                var p = row + x * result.BytesPerPixel;
                if (Alpha(p, floating) == 0) continue;
                Read(p, floating, out var r, out var g, out var b);
                var shadow = shadows && Math.Min(r, Math.Min(g, b)) <= 0.5 / 255;
                if (shadow) (r, g, b) = (r * 0.35, g * 0.35, b * 0.35 + 0.65);
                var highlight = highlights && Math.Max(r, Math.Max(g, b)) >= 254.5 / 255;
                if (highlight) (r, g, b) = (r * 0.35 + 0.65, g * 0.35, b * 0.35);
                if (shadow || highlight) Write(p, r, g, b, floating);
            }
        });
    }

    private static void ApplyLocal(SKBitmap result, CameraRawSettings s, double scale, uint seed, CameraRawPointColor? point,
        DraftCache? cache, bool hasPrefix, CancellationToken cancellation)
    {
        int width = result.Width, height = result.Height, stride = result.RowBytes;
        var floating = result.ColorType == SKColorType.RgbaF32;
        var pixels = (byte*)result.GetPixels();
        FloatPixelOp? calibration = s.Calibration.Adjusts ? Calibration(s.Calibration) : null;
        FloatPixelOp? basic = s.AdjustsLight || s.AdjustsColor ? LightAndColor(s, result) : null;
        FloatPixelOp? curve = s.Curve.Adjusts || s.Mixer.Adjusts || s.Grading.Adjusts || point != null
            ? CurveColor(s.Curve, s.Mixer, s.Grading, point) : null;
        // Local contrast and glow sample the graded image. Materialize that dependency only when needed.
        var spatial = s.Texture != 0 || s.Clarity != 0 || s.Glow > 0;
        if (spatial)
        {
            if (!hasPrefix && (calibration != null || basic != null || curve != null))
                RunLocal(calibration, basic, curve, null, null);
            if (cache != null && !hasPrefix) cache.Prefix = Pixels.Clone(result);
            calibration = basic = curve = null;
        }
        if (HasOnlyClarity(s))
        {
            int radius = EffectsRadius(4, scale);
            double strength = s.Clarity / 100;
            if (cache == null) ApplyClarity(pixels, width, height, stride, floating, radius, strength, cancellation);
            else ApplyCachedClarity(pixels, width, height, stride, floating, radius, strength, cache, cancellation);
            return;
        }
        using var planes = new PlanePool();
        var effects = spatial || s.Dehaze != 0 || s.VignetteAmount != 0
            ? Effects(planes, pixels, width, height, stride, floating, s.Texture, s.Clarity, s.Dehaze, s.Glow, s.GlowStyle, s.GlowRange,
                s.GlowSpread, s.GlowWarmth, s.VignetteAmount, s.VignetteMidpoint, s.VignetteRoundness, s.VignetteFeather,
                s.VignetteHighlights, s.VignetteStyle, scale, cache, cancellation) : null;
        FloatPixelOp? grain = null;
        if (s.GrainAmount > 0)
        {
            var settingsGrain = new GrainAdjustment { Amount = s.GrainAmount, Size = s.GrainKernelSize, Roughness = s.GrainRoughness, Seed = seed };
            var step = 1 / scale;
            if (step > 1.01) settingsGrain = settingsGrain with { Amount = settingsGrain.Amount * Math.Min(1, Math.Max(settingsGrain.Size, 1) / step) };
            var pattern = PreviewGrain(settingsGrain, width, height, step);
            if (floating)
                grain = HighPrecisionAdjustment.Grain(settingsGrain, pattern);
            else
            {
                var op = settingsGrain.ByteOp(pattern);
                grain = (ref double r, ref double g, ref double b, int x, int y) =>
                {
                    int red = (int)Math.Round(r * 255), green = (int)Math.Round(g * 255), blue = (int)Math.Round(b * 255);
                    op(ref red, ref green, ref blue, x, y);
                    r = red / 255d; g = green / 255d; b = blue / 255d;
                };
            }
        }
        if (calibration != null || basic != null || curve != null || effects != null || grain != null)
            RunLocal(calibration, basic, curve, effects, grain);

        void RunLocal(FloatPixelOp? first, FloatPixelOp? second, FloatPixelOp? third, FloatPixelOp? fourth, FloatPixelOp? noise)
        {
            // The RGB channels are independent only for white balance, exposure and contrast.
            // Compile the actual profile transform at all byte values once per pass. Keep
            // fractional straight colors (translucent pixels) on the original double path.
            if (!floating && (long)width * height >= 1024 && first == null && second != null &&
                third == null && fourth == null && noise == null &&
                HasIndependentTone(s))
            {
                ApplyChannelCurves(pixels, pixels, width, height, stride, stride, second, cancellation);
                return;
            }
            ForRows(height, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (int y) =>
            {
                var row = pixels + (long)y * stride;
                for (var x = 0; x < width; x++)
                {
                    var p = row + x * (floating ? 16 : 4);
                    if (Alpha(p, floating) == 0) continue;
                    Read(p, floating, out var r, out var g, out var b);
                    first?.Invoke(ref r, ref g, ref b, x, y);
                    second?.Invoke(ref r, ref g, ref b, x, y);
                    third?.Invoke(ref r, ref g, ref b, x, y);
                    fourth?.Invoke(ref r, ref g, ref b, x, y);
                    noise?.Invoke(ref r, ref g, ref b, x, y);
                    Write(p, r, g, b, floating);
                }
            }, cancellation);
        }
    }

    private static bool HasIndependentTone(CameraRawSettings s) => s.Highlights == 0 && s.Shadows == 0 &&
        s.Whites == 0 && s.Blacks == 0 && s.Vibrance == 0 && s.Saturation == 0;

    private static bool HasOnlyClarity(CameraRawSettings s) => s.Clarity != 0 && s.Texture == 0 &&
        s.Glow == 0 && s.Dehaze == 0 && s.VignetteAmount == 0 && s.GrainAmount == 0;

    private static FloatPixelOp LightAndColor(CameraRawSettings s, SKBitmap bitmap)
    {
        var gain = s.Gains;
        return Basic(gain.Red, gain.Green, gain.Blue, s.Exposure, s.Contrast, s.Highlights, s.Shadows,
            s.Whites, s.Blacks, s.Vibrance, s.Saturation, Pixels.ProfileOf(bitmap).Transfer);
    }

    private static SKBitmap ApplyIndependentTone(SKBitmap source, CameraRawSettings settings, double scale, CancellationToken cancellation)
    {
        // The grade writes every channel, including pixels with zero coverage.
        var result = new SKBitmap(source.Info);
        Pixels.RetainProfile(source, result);
        try
        {
            int width = result.Width, height = result.Height;
            var pixels = (byte*)result.GetPixels();
            var input = (byte*)source.GetPixels();
            var transform = LightAndColor(settings, source);
            int radius = EffectsRadius(4, scale);
            if (settings.Clarity != 0 && radius <= 12 && (long)width * height >= 1_000_000 &&
                AllOpaque(input, width, height, source.RowBytes, cancellation))
            {
                ApplyOpaqueToneClarity(input, pixels, width, height, source.RowBytes, result.RowBytes, radius,
                    settings.Clarity / 100, ChannelCurves(transform), cancellation);
            }
            else
            {
                ApplyChannelCurves(input, pixels, width, height, source.RowBytes, result.RowBytes, transform, cancellation);
                if (settings.Clarity != 0)
                    ApplyClarity(pixels, width, height, result.RowBytes, false, radius, settings.Clarity / 100, cancellation);
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private static (byte[] Red, byte[] Green, byte[] Blue) ChannelCurves(FloatPixelOp transform)
    {
        var red = new byte[256];
        var green = new byte[256];
        var blue = new byte[256];
        byte* sample = stackalloc byte[4];
        sample[3] = 255;
        for (int i = 0; i < 256; i++)
        {
            double r = i / 255d, g = r, b = r;
            transform(ref r, ref g, ref b, 0, 0);
            Write(sample, r, g, b, false);
            red[i] = sample[0];
            green[i] = sample[1];
            blue[i] = sample[2];
        }
        return (red, green, blue);
    }

    private static void ApplyChannelCurves(byte* source, byte* target, int width, int height, int sourceStride, int targetStride,
        FloatPixelOp transform, CancellationToken cancellation)
    {
        var (red, green, blue) = ChannelCurves(transform);
        ForRows(height, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (int y) =>
        {
            var input = source + (long)y * sourceStride;
            var output = target + (long)y * targetStride;
            for (int x = 0; x < width; x++, input += 4, output += 4)
            {
                byte alpha = input[3];
                if (alpha == 255)
                {
                    output[0] = red[input[0]];
                    output[1] = green[input[1]];
                    output[2] = blue[input[2]];
                    output[3] = alpha;
                }
                else if (alpha != 0)
                {
                    Read(input, false, out var r, out var g, out var b);
                    transform(ref r, ref g, ref b, x, y);
                    output[3] = alpha;
                    Write(output, r, g, b, false);
                }
                else if (source != target)
                {
                    output[0] = input[0];
                    output[1] = input[1];
                    output[2] = input[2];
                    output[3] = alpha;
                }
            }
        }, cancellation);
    }

    internal sealed class DraftCache
    {
        private SKBitmap? source;
        private CameraRawSettings? settings;
        private CameraRawPointColor? point;
        private float[]? luma;
        private (int Radius, float[] Plane)? fine, coarse;
        private (int Radius, float Threshold, float[] Plane)? glow;

        public SKBitmap? Prefix { get; set; }

        public void SetInput(SKBitmap input, CameraRawSettings prefix, CameraRawPointColor? range)
        {
            if (ReferenceEquals(input, source) && prefix == settings && range == point) return;
            Reset();
            source = input;
            settings = prefix;
            point = range;
        }

        public float[] Luma(Func<float[]> create) => luma ??= create();

        public float[] Blur(bool texture, int radius, Func<float[]> create)
        {
            ref var entry = ref (texture ? ref fine : ref coarse);
            if (entry is not { } cached || cached.Radius != radius) entry = (radius, create());
            return entry.Value.Plane;
        }

        public float[] Glow(int radius, float threshold, Func<float[]> create)
        {
            if (glow is not { } cached || cached.Radius != radius || cached.Threshold != threshold)
                glow = (radius, threshold, create());
            return glow.Value.Plane;
        }

        public void Reset()
        {
            Prefix?.Dispose();
            Prefix = source = null;
            settings = null;
            point = null;
            luma = null;
            fine = coarse = null;
            glow = null;
        }
    }

    private sealed record GrainPattern(int Width, int Height, double Step, double Size, double Roughness, uint Seed, float[] Samples);
    private static GrainPattern? lastGrain;

    // Camera Raw sliders often change the grade or grain amount while the photographic grain
    // stays anchored to the same coordinates. Its field is independent of document pixels.
    private static Func<int, int, float> PreviewGrain(GrainAdjustment settings, int width, int height, double step)
    {
        var field = Volatile.Read(ref lastGrain);
        if (field == null || field.Width != width || field.Height != height || field.Seed != settings.Seed ||
            field.Size != settings.Size || field.Roughness != settings.Roughness || field.Step != step)
        {
            var sample = settings.NoiseSampler();
            if ((long)width * height > 4 * 1024 * 1024)
                return (x, y) => sample((int)Math.Floor(x * step), (int)Math.Floor(y * step));
            var values = new float[checked(width * height)];
            FilterExecution.For(0, height, y =>
            {
                var row = y * width;
                var cy = (int)Math.Floor(y * step);
                for (var x = 0; x < width; x++)
                    values[row + x] = sample((int)Math.Floor(x * step), cy);
            });
            field = new(width, height, step, settings.Size, settings.Roughness, settings.Seed, values);
            Volatile.Write(ref lastGrain, field);
        }
        var samples = field.Samples;
        return (x, y) => samples[y * width + x];
    }

    /// <summary>Gray-world balance weighted by coverage. Null when there is nothing to read.</summary>
    public static (double Temperature, double Tint)? AutoBalance(SKBitmap image)
    {
        var floating = image.ColorType == SKColorType.RgbaF32;
        var pixels = (byte*)image.GetPixels();
        var transfer = Pixels.ProfileOf(image).Transfer;
        double red = 0, green = 0, blue = 0, coverage = 0;
        var step = Math.Max(1, (int)Math.Sqrt((double)image.Width * image.Height / 250_000));
        for (var y = 0; y < image.Height; y += step)
        {
            var row = pixels + (long)y * image.RowBytes;
            for (var x = 0; x < image.Width; x += step)
            {
                var p = row + x * (floating ? 16 : 4);
                double alpha = Alpha(p, floating);
                if (alpha == 0) continue;
                Read(p, floating, out var r, out var g, out var b);
                red += transfer.Decode(r, 0) * alpha; green += transfer.Decode(g, 1) * alpha; blue += transfer.Decode(b, 2) * alpha;
                coverage += alpha;
            }
        }
        return coverage == 0 ? null : CameraRawSettings.Neutralize(red / coverage, green / coverage, blue / coverage);
    }

    /// <summary>Neutralizes a sampled working-RGB color using the image's actual channel tone curves.</summary>
    public static (double Temperature, double Tint)? WhiteBalanceAt(SKBitmap image, int x, int y)
    {
        if (StraightColor(image, x, y) is not { } color) return null;
        var transfer = Pixels.ProfileOf(image).Transfer;
        return CameraRawSettings.Neutralize(transfer.Decode(color.Red, 0), transfer.Decode(color.Green, 1), transfer.Decode(color.Blue, 2));
    }

    /// <summary>The straight color of one pixel, 0…1 per channel, or null where the layer is clear.</summary>
    public static (double Red, double Green, double Blue)? StraightColor(SKBitmap image, int x, int y)
    {
        if (x < 0 || y < 0 || x >= image.Width || y >= image.Height) return null;
        var floating = image.ColorType == SKColorType.RgbaF32;
        var p = (byte*)image.GetPixels() + (long)y * image.RowBytes + x * image.BytesPerPixel;
        if (Alpha(p, floating) == 0) return null;
        double alpha = Alpha(p, floating);
        Read(p, floating, out var r, out var g, out var b);
        return (r, g, b);
    }

    // ---- Shared math --------------------------------------------------------------------------------------------

    private static double Clamp01(double value) => value < 0 ? 0 : value > 1 ? 1 : value;

    private static readonly float[] DecodeTable = Enumerable.Range(0, 65536)
        .Select(i => (float)DecodeSrgb(i / 65535d)).ToArray();
    private static readonly double EncodeToeRoot = Math.Sqrt(.0031308);
    private static readonly float[] EncodeTable = Enumerable.Range(0, 4097).Select(i =>
    {
        // Quadratic spacing resolves the sRGB toe within a fraction of one RGB16 step.
        var root = EncodeToeRoot + (1 - EncodeToeRoot) * i / 4096d;
        var linear = root * root;
        return (float)(1.055 * Math.Pow(linear, 1 / 2.4) - .055);
    }).ToArray();
    private static double DecodeSrgb(double v) => v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4);
    private static double Lookup(float[] table, double value)
    {
        var pos = value * (table.Length - 1);
        var lo = Math.Min(table.Length - 2, (int)pos);
        return table[lo] + (table[lo + 1] - table[lo]) * (pos - lo);
    }
    public static double SrgbToLinear(double encoded) => encoded == 1 ? 1 : encoded <= .04045 || !(encoded < 1) ? DecodeSrgb(encoded) : Lookup(DecodeTable, encoded);
    public static double LinearToSrgb(double linear) => linear <= 0 ? 0 : linear >= 1 ? 1 : double.IsNaN(linear) ? linear :
        linear <= .0031308 ? linear * 12.92 : Lookup(EncodeTable, (Math.Sqrt(linear) - EncodeToeRoot) / (1 - EncodeToeRoot));

    private sealed class PlanePool : IDisposable
    {
        private readonly List<float[]> rented = [];
        public float[] Rent(int length, bool clear = true)
        {
            var array = ArrayPool<float>.Shared.Rent(length);
            if (clear) Array.Clear(array, 0, length);
            rented.Add(array);
            return array;
        }
        public void Dispose()
        {
            foreach (var array in rented) ArrayPool<float>.Shared.Return(array);
        }
    }

    private static double Rec709(double r, double g, double b) => 0.2126 * r + 0.7152 * g + 0.0722 * b;

    /// <summary>Moves a color so its Rec. 709 luminance becomes <paramref name="target"/>, keeping the hue. Pure black cannot be scaled, so a lift paints neutral light.</summary>
    private static void ScaleLuminance(ref double r, ref double g, ref double b, double target) =>
        ScaleLuminance(ref r, ref g, ref b, target, Rec709(r, g, b));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScaleLuminance(ref double r, ref double g, ref double b, double target, double y)
    {
        target = Clamp01(target);
        if (Math.Abs(target - y) < 1e-8) return;
        if (y < 1e-8) { if (target > y) r = g = b = target; return; }
        var scale = target / y;
        r = Clamp01(r * scale); g = Clamp01(g * scale); b = Clamp01(b * scale);
    }

    private static double Alpha(byte* p, bool floating) => floating ? ((float*)p)[3] : p[3];

    private static void Read(byte* p, bool floating, out double r, out double g, out double b)
    {
        double alpha = Alpha(p, floating);
        if (alpha == 0) { r = g = b = 0; return; }
        if (floating) { var f = (float*)p; r = Clamp01(f[0] / alpha); g = Clamp01(f[1] / alpha); b = Clamp01(f[2] / alpha); return; }
        r = Math.Min(1, p[0] / alpha); g = Math.Min(1, p[1] / alpha); b = Math.Min(1, p[2] / alpha);
    }

    private static void Write(byte* p, double r, double g, double b, bool floating)
    {
        double alpha = Alpha(p, floating);
        if (floating) { var f = (float*)p; f[0] = (float)(Clamp01(r) * alpha); f[1] = (float)(Clamp01(g) * alpha); f[2] = (float)(Clamp01(b) * alpha); return; }
        p[0] = (byte)Math.Min(alpha, Math.Max(0, Math.Round(r * alpha)));
        p[1] = (byte)Math.Min(alpha, Math.Max(0, Math.Round(g * alpha)));
        p[2] = (byte)Math.Min(alpha, Math.Max(0, Math.Round(b * alpha)));
    }

    /// <summary>Hue in turns (0…1), saturation and lightness as HSL has them.</summary>
    private static void RgbToHsl(double r, double g, double b, out double h, out double s, out double l)
    {
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        l = (max + min) * 0.5;
        var d = max - min;
        if (d < 1e-6) { h = 0; s = 0; return; }
        s = d / (1 - Math.Abs(2 * l - 1));
        if (max == r) h = (g - b) / d;
        else if (max == g) h = (b - r) / d + 2;
        else h = (r - g) / d + 4;
        h /= 6;
        if (h < 0) h += 1;
    }

    private static double HueToRgb(double p, double q, double t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        if (t < 1.0 / 6) return p + (q - p) * 6 * t;
        if (t < 0.5) return q;
        if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
        return p;
    }

    private static void HslToRgb(double h, double s, double l, out double r, out double g, out double b)
    {
        if (s <= 1e-6) { r = g = b = l; return; }
        var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        var p = 2 * l - q;
        r = HueToRgb(p, q, h + 1.0 / 3); g = HueToRgb(p, q, h); b = HueToRgb(p, q, h - 1.0 / 3);
    }

    private static double HueDegrees(double r, double g, double b)
    {
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), chroma = max - min;
        if (chroma < 1e-6) return 0;
        var hue = max == r ? ((g - b) / chroma) % 6 : max == g ? (b - r) / chroma + 2 : (r - g) / chroma + 4;
        hue *= 60;
        return hue < 0 ? hue + 360 : hue;
    }

    private static void ForRows(int height, Action<int> row, CancellationToken cancellation = default) => FilterExecution.For(0, height, row, cancellation);

    private static int ClampedIndex(int index, int limit) => index < 0 ? 0 : index >= limit ? limit - 1 : index;

    /// <summary>Edge-clamped box blur of a float plane into another. Rows and columns run in parallel.</summary>
    private static void BoxBlur(float[] source, float[] destination, int width, int height, int radius, CancellationToken cancellation = default)
    {
        if (radius < 1) { Array.Copy(source, destination, width * height); return; }
        var window = radius * 2 + 1;
        using var scratch = new PlanePool();
        var temp = scratch.Rent(width * height, clear: false);
        ForRows(height, y => BlurLumaRow(source.AsSpan(y * width, width), temp.AsSpan(y * width, width), radius, window), cancellation);
        // Read consecutive pixels instead of walking a complete column at a time.
        // Each lane keeps the original double-precision sum and operation order.
        const int columns = 96;
        ForRows((width + columns - 1) / columns, block =>
        {
            int left = block * columns;
            int count = Math.Min(columns, width - left);
            Span<double> sums = stackalloc double[columns];
            sums.Clear();
            for (var k = -radius; k <= radius; k++)
            {
                var start = ClampedIndex(k, height) * width + left;
                for (int x = 0; x < count; x++) sums[x] += temp[start + x];
            }
            for (var y = 0; y < height; y++)
            {
                int output = y * width + left;
                int incoming = ClampedIndex(y + radius + 1, height) * width + left;
                int outgoing = ClampedIndex(y - radius, height) * width + left;
                BlurLumaColumnRow(temp.AsSpan(incoming, count), temp.AsSpan(outgoing, count), sums,
                    destination.AsSpan(output, count), window);
            }
        }, cancellation);
    }

    private static int EffectsRadius(double radius, double scale) => (int)Math.Round(Math.Clamp(radius * (scale > 0 ? scale : 1), 1, 64));

    private static float[] LumaPlane(PlanePool pool, byte* pixels, int width, int height, int stride, bool floating = false,
        bool owned = false, CancellationToken cancellation = default)
    {
        var luma = owned ? GC.AllocateUninitializedArray<float>(width * height) : pool.Rent(width * height, clear: false);
        ForRows(height, y =>
        {
            var row = pixels + (long)y * stride;
            for (var x = 0; x < width; x++)
            {
                var p = row + x * (floating ? 16 : 4);
                if (Alpha(p, floating) == 0) { luma[y * width + x] = 0; continue; }
                Read(p, floating, out var r, out var g, out var b);
                luma[y * width + x] = (float)Rec709(r, g, b);
            }
        }, cancellation);
        return luma;
    }

    // ---- Light and Color ----------------------------------------------------------------------------------------

    private static double ToneHighlights(double y, double amount)
    {
        if (y <= .5 || amount == 0) return y;
        if (y > 1) return amount < 0 ? RecoverBrightTones(y, -.22 * amount, 1 + .88 * amount) : y;
        var t = (y - .5) * 2;
        return y + amount * t * t * (amount < 0 ? .22 : 1 - y);
    }

    private static double ToneShadows(double y, double amount) => y >= .5 || amount == 0 ? y : 1 - ToneHighlights(1 - y, -amount);

    private static double ToneWhites(double y, double amount)
    {
        if (y <= .75 || amount == 0) return y;
        var slope = 1 + (amount < 0 ? .75 : 1) * amount;
        return y > 1 && amount < 0 ? RecoverBrightTones(y, -.1875 * amount, slope) : .75 + (y - .75) * slope;
    }

    private static double RecoverBrightTones(double y, double headroom, double slope)
    {
        var excess = (y - 1) * slope;
        return 1 - headroom * (headroom / (headroom + excess));
    }

    /// <summary>The bottom quarter is the black point: negative amounts crush toward 0, positive ones lift toward 0.25.</summary>
    private static double ToneBlacks(double y, double amount) => y >= 0.25 ? y : Clamp01(0.25 + (y - 0.25) * (1 - amount));

    private static void VibranceAndSaturation(ref double r, ref double g, ref double b, double vibrance, double saturation)
    {
        var lum = Rec709(r, g, b);
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), chroma = max - min;
        var sat = max <= 1e-8 ? 0 : chroma / max;
        var hue = HueDegrees(r, g, b);
        double skin = 0;
        if (hue is >= 10 and <= 50)
        {
            skin = hue <= 30 ? (hue - 10) / 20 : (50 - hue) / 20;
            skin *= Clamp01((sat - 0.15) / 0.35);
        }
        var amount = vibrance * (1 - sat);
        if (vibrance > 0) amount *= 1 - 0.7 * skin;
        var factor = 1 + amount;
        r = Clamp01(lum + (r - lum) * factor); g = Clamp01(lum + (g - lum) * factor); b = Clamp01(lum + (b - lum) * factor);
        lum = Rec709(r, g, b);
        factor = 1 + saturation;
        r = Clamp01(lum + (r - lum) * factor); g = Clamp01(lum + (g - lum) * factor); b = Clamp01(lum + (b - lum) * factor);
    }

    /// <summary>White balance, exposure in stops of linear light, contrast about mid gray, highlights, shadows, whites, blacks, vibrance, saturation.</summary>
    private static FloatPixelOp Basic(double redGain, double greenGain, double blueGain, double exposure, double contrast,
        double highlights, double shadows, double whites, double blacks, double vibrance, double saturation, ColorManagement.RgbTransfer? transfer = null)
    {
        transfer ??= ColorManagement.RgbProfile.Srgb.Transfer;
        var light = Math.Pow(2, exposure);
        var contrastScale = 1 + contrast / 100;
        double highlightAmount = highlights / 100, shadowAmount = shadows / 100, whiteAmount = whites / 100, blackAmount = blacks / 100;
        double vibranceAmount = vibrance / 100, saturationAmount = saturation / 100;
        var recover = highlightAmount < 0 || whiteAmount < 0;
        var changeTones = highlights != 0 || shadows != 0 || whites != 0 || blacks != 0;
        var changeColor = vibrance != 0 || saturation != 0;
        var changeExposure = light != 1 || redGain != 1 || greenGain != 1 || blueGain != 1 || contrastScale != 1;
        var exposureRed = changeExposure ? transfer.ExposureCurve(redGain * light, 0, recover) : null;
        var exposureGreen = changeExposure ? transfer.ExposureCurve(greenGain * light, 1, recover) : null;
        var exposureBlue = changeExposure ? transfer.ExposureCurve(blueGain * light, 2, recover) : null;
        double Contrast(double encoded)
        {
            var adjusted = .5 + (encoded - .5) * contrastScale;
            return recover ? Math.Max(0, adjusted) : Clamp01(adjusted);
        }
        return [MethodImpl(MethodImplOptions.AggressiveOptimization)] (ref double r, ref double g, ref double b, int x, int y) =>
        {
            if (exposureRed != null)
            {
                r = Contrast(exposureRed(r)); g = Contrast(exposureGreen!(g)); b = Contrast(exposureBlue!(b));
            }
            if (changeTones)
            {
                var tone = ToneHighlights(Rec709(r, g, b), highlightAmount);
                tone = ToneShadows(tone, shadowAmount);
                tone = ToneWhites(tone, whiteAmount);
                tone = ToneBlacks(tone, blackAmount);
                ScaleLuminance(ref r, ref g, ref b, tone);
            }
            if (changeColor) VibranceAndSaturation(ref r, ref g, ref b, vibranceAmount, saturationAmount);
        };
    }

    // ---- Curve, Color Mixer and Color Grading -------------------------------------------------------------------

    private static double LutAt(float[] lut, double value)
    {
        var scaled = Clamp01(value) * 255;
        var lo = (int)scaled;
        var hi = lo < 255 ? lo + 1 : 255;
        return lut[lo] + (lut[hi] - lut[lo]) * (scaled - lo);
    }

    private static double CircularDistance(double a, double b)
    {
        var d = Math.Abs(a - b);
        return d > 0.5 ? 1 - d : d;
    }

    private static readonly double[] MixerCenters = CameraRawMixer.Centers.Select(c => c / 360).ToArray();

    public static CameraRawPointColor? ColorPointAt(SKBitmap source, int x, int y)
    {
        if (StraightColor(source, x, y) is not { } color) return null;
        RgbToHsl(color.Red, color.Green, color.Blue, out var h, out var s, out var l);
        return new(h * 360, s, l);
    }

    private static FloatPixelOp CurveColor(CameraRawCurve curve, CameraRawMixer mixer, CameraRawGrading grading, CameraRawPointColor? visualize)
    {
        var luma = curve.LumaTable();
        float[] redLut = curve.ChannelTable(curve.Red), greenLut = curve.ChannelTable(curve.Green), blueLut = curve.ChannelTable(curve.Blue);
        var refine = curve.RefineSaturation / 100;
        var mix = mixer.Floats();
        var pointColors = mixer.Points.Where(p => p.Adjusts).ToArray();
        var grade = grading.Floats();
        double blending = grading.Blending / 100, balance = grading.Balance / 100;
        return [MethodImpl(MethodImplOptions.AggressiveOptimization)] (ref double r, ref double g, ref double b, int x, int y) =>
        {
            var tone = Rec709(r, g, b);
            var mapped = LutAt(luma, tone);
            ScaleLuminance(ref r, ref g, ref b, mapped);
            if (refine != 0 && tone > 1e-4)
            {
                var factor = 1 + refine * (mapped / tone - 1);
                var lum = Rec709(r, g, b);
                r = Clamp01(lum + (r - lum) * factor); g = Clamp01(lum + (g - lum) * factor); b = Clamp01(lum + (b - lum) * factor);
            }
            r = LutAt(redLut, r); g = LutAt(greenLut, g); b = LutAt(blueLut, b);
            RgbToHsl(r, g, b, out var h, out var s, out var l);
            bool outsidePoint = visualize != null && PointWeight(visualize, h, s, l) <= .05;
            double hueDelta = 0, satDelta = 0, lumDelta = 0, weightSum = 0;
            for (var i = 0; i < 8; i++)
            {
                var w = 1 - CircularDistance(h, MixerCenters[i]) / (40.0 / 360);
                if (w <= 0) continue;
                hueDelta += mix[i] * w * (30.0 / 360);
                satDelta += mix[8 + i] * w;
                lumDelta += mix[16 + i] * w * 0.25;
                weightSum += w;
            }
            if (weightSum > 1) { hueDelta /= weightSum; satDelta /= weightSum; lumDelta /= weightSum; }
            foreach (var point in pointColors)
            {
                double w = PointWeight(point, h, s, l);
                hueDelta += point.HueShift * w / 1200;
                satDelta += point.SaturationShift * w / 100;
                lumDelta += point.LuminanceShift * w / 400;
            }
            h += hueDelta;
            h -= Math.Floor(h);
            s = Clamp01(s * (1 + satDelta));
            l = Clamp01(l + lumDelta);
            HslToRgb(h, s, l, out r, out g, out b);
            // Balance moves the crossover between the shadow and highlight wheels: toward highlights it moves down,
            // so more of the picture counts as highlight and the shadow wheel loses its hold.
            var split = 0.5 - balance * 0.2;
            var reach = 0.12 + blending * 0.38;
            var lumNow = Rec709(r, g, b);
            var shadowW = Clamp01((split + reach - lumNow) / Math.Max(0.05, reach * 2));
            var highlightW = Clamp01((lumNow - (split - reach)) / Math.Max(0.05, reach * 2));
            var midW = Clamp01(1 - Math.Abs(lumNow - split) / (0.35 + reach));
            var sum = shadowW + midW + highlightW;
            if (sum > 1e-4) { shadowW /= sum; midW /= sum; highlightW /= sum; }
            Span<double> weights = [shadowW, midW, highlightW, 1];
            for (var wheel = 0; wheel < 4; wheel++)
            {
                double wh = grade[wheel * 3], ws = grade[wheel * 3 + 1], wl = grade[wheel * 3 + 2], w = weights[wheel];
                if (w <= 0 || (ws <= 0 && wl == 0)) continue;
                HslToRgb(wh, 1, 0.5, out var cr, out var cg, out var cb);
                r = Clamp01(r + (cr - 0.5) * ws * w * 0.85); g = Clamp01(g + (cg - 0.5) * ws * w * 0.85); b = Clamp01(b + (cb - 0.5) * ws * w * 0.85);
                if (wl != 0) ScaleLuminance(ref r, ref g, ref b, Clamp01(Rec709(r, g, b) + wl * 0.25 * w));
            }
            if (outsidePoint) { r *= .35; g *= .35; b *= .35; }
        };
    }

    private static double PointWeight(CameraRawPointColor point, double h, double s, double l)
    {
        return Weight(CircularDistance(h, point.Hue / 360), point.HueRange / 360)
            * Weight(Math.Abs(s - point.Saturation), point.SaturationRange)
            * Weight(Math.Abs(l - point.Luminance), point.LuminanceRange);
        static double Weight(double distance, double range)
        {
            double t = Clamp01(1 - distance / range);
            return t * t * (3 - 2 * t);
        }
    }

    // ---- Effects ------------------------------------------------------------------------------------------------

    private static void Dehaze(ref double r, ref double g, ref double b, double amount)
    {
        var d = amount / 100;
        var y = Rec709(r, g, b);
        var contrast = 1 + 0.8 * d;
        var pivot = 0.45 - 0.1 * Math.Max(0, d);
        var y2 = Clamp01(pivot + (y - 0.45) * contrast);
        y2 = d < 0 ? Clamp01(y2 + -d * (1 - y2) * 0.45) : Clamp01(y2 - d * Math.Max(0, 0.4 - y2));
        ScaleLuminance(ref r, ref g, ref b, y2);
        y2 = Rec709(r, g, b);
        var sat = 1 + 0.7 * d;
        r = Clamp01(y2 + (r - y2) * sat); g = Clamp01(y2 + (g - y2) * sat); b = Clamp01(y2 + (b - y2) * sat);
    }

    private static void EffectsVignette(ref double r, ref double g, ref double b, int x, int y, int width, int height, double amount, double midpoint,
        double roundness, double feather, double highlights, CameraRawVignetteStyle style)
    {
        if (amount == 0) return;
        var mask = ImageFilters.VignetteMaskAt(x + 0.5, y + 0.5, width, height, midpoint, roundness, feather);
        var effect = amount / 100 * mask;
        // Highlight Priority eases a darkening vignette off bright pixels; the other styles do not.
        if (effect < 0 && style == CameraRawVignetteStyle.HighlightPriority)
            effect *= 1 - highlights / 100 * Clamp01((Rec709(r, g, b) - 0.45) / 0.55);
        if (effect < 0) { var factor = 1 + effect; r *= factor; g *= factor; b *= factor; }
        else if (effect > 0) { r += (1 - r) * effect; g += (1 - g) * effect; b += (1 - b) * effect; }
        if (style == CameraRawVignetteStyle.ColorPriority && mask > 0)
        {
            var lum = Rec709(r, g, b);
            var sat = 1 - 0.75 * mask * Math.Abs(amount / 100);
            r = Clamp01(lum + (r - lum) * sat); g = Clamp01(lum + (g - lum) * sat); b = Clamp01(lum + (b - lum) * sat);
        }
    }

    private static FloatPixelOp Effects(PlanePool pool, byte* pixels, int width, int height, int stride, bool floating, double texture, double clarity, double dehaze, double glow, CameraRawGlowStyle glowStyle,
        double glowRange, double glowSpread, double glowWarmth, double vignetteAmount, double vignetteMidpoint, double vignetteRoundness, double vignetteFeather,
        double vignetteHighlights, CameraRawVignetteStyle vignetteStyle, double scale, DraftCache? cache, CancellationToken cancellation)
    {
        float[]? fine = null, coarse = null, glowPlane = null;
        if (texture != 0 || clarity != 0 || glow > 0)
        {
            float[] Luma() => LumaPlane(pool, pixels, width, height, stride, floating, cache != null, cancellation);
            var luma = cache?.Luma(Luma) ?? Luma();
            float[] Blur(float[] input, int radius)
            {
                var output = cache == null ? pool.Rent(width * height, clear: false) : GC.AllocateUninitializedArray<float>(width * height);
                BoxBlur(input, output, width, height, radius, cancellation);
                return output;
            }
            if (texture != 0)
            {
                var radius = EffectsRadius(1, scale);
                fine = cache?.Blur(true, radius, () => Blur(luma, radius)) ?? Blur(luma, radius);
            }
            if (clarity != 0)
            {
                var radius = EffectsRadius(4, scale);
                coarse = cache?.Blur(false, radius, () => Blur(luma, radius)) ?? Blur(luma, radius);
            }
            if (glow > 0)
            {
                var spread = glowSpread / 100;
                var widened = Math.Max(1, (glowStyle == CameraRawGlowStyle.Bloom ? 2.0 : 5.0) * (1 + spread));
                var threshold = (float)(0.55 + 0.4 * (glowRange / 100));
                var radius = EffectsRadius(widened, scale);
                float[] BuildGlow()
                {
                    var denominator = Math.Max(0.05f, 1 - threshold);
                    var highlights = pool.Rent(width * height);
                    for (var i = 0; i < width * height; i++) highlights[i] = Math.Clamp((luma[i] - threshold) / denominator, 0, 1);
                    return Blur(highlights, radius);
                }
                glowPlane = cache?.Glow(radius, threshold, BuildGlow) ?? BuildGlow();
            }
        }
        var warmth = glowWarmth / 100;
        double glowRed, glowGreen, glowBlue, glowGain;
        if (glowStyle == CameraRawGlowStyle.Halation)
        {
            // Halation's fringe is red. Warmth pushes it further that way, rather than toward yellow or blue.
            glowRed = 1; glowGreen = 0.35 - 0.3 * warmth; glowBlue = 0.2 - 0.2 * warmth; glowGain = 1;
        }
        else
        {
            glowRed = 0.75 + 0.25 * warmth; glowGreen = 0.6 + 0.2 * warmth; glowBlue = 0.75 - 0.6 * warmth;
            glowGain = glowStyle == CameraRawGlowStyle.Bloom ? 1.4 : 1;
        }
        return [MethodImpl(MethodImplOptions.AggressiveOptimization)] (ref double r, ref double g, ref double b, int x, int y) =>
        {
            var index = y * width + x;
            if (fine != null || coarse != null)
            {
                var tone = Rec709(r, g, b);
                double detail = 0;
                if (fine != null) detail += texture / 100 * (tone - fine[index]);
                if (coarse != null) detail += clarity / 100 * (tone - coarse[index]);
                if (detail != 0) ScaleLuminance(ref r, ref g, ref b, Clamp01(tone + detail));
            }
            if (dehaze != 0) Dehaze(ref r, ref g, ref b, dehaze);
            if (glowPlane != null)
            {
                var add = glowPlane[index] * (glow / 100) * glowGain;
                r = Clamp01(r + add * glowRed); g = Clamp01(g + add * glowGreen); b = Clamp01(b + add * glowBlue);
            }
            EffectsVignette(ref r, ref g, ref b, x, y, width, height, vignetteAmount, vignetteMidpoint, vignetteRoundness, vignetteFeather, vignetteHighlights, vignetteStyle);
        };
    }

    // ---- Optics -------------------------------------------------------------------------------------------------

    public static CameraRawOptics? DefringeAt(SKBitmap source, int x, int y, CameraRawOptics optics)
    {
        if (StraightColor(source, x, y) is not { } color) return null;
        var chroma = Math.Max(color.Red, Math.Max(color.Green, color.Blue)) - Math.Min(color.Red, Math.Min(color.Green, color.Blue));
        if (chroma < 1e-6) return null;
        var hue = HueDegrees(color.Red, color.Green, color.Blue);
        double low = Math.Max(0, hue - 25), high = Math.Min(360, hue + 25);
        return Math.Abs(hue - 290) < Math.Abs(hue - 90)
            ? optics with { PurpleHueLow = low, PurpleHueHigh = high, PurpleAmount = optics.PurpleAmount == 0 ? 50 : optics.PurpleAmount }
            : optics with { GreenHueLow = low, GreenHueHigh = high, GreenAmount = optics.GreenAmount == 0 ? 50 : optics.GreenAmount };
    }

    private static bool HueInRange(double hue, double low, double high) => low <= high ? hue >= low && hue <= high : hue >= low || hue <= high;

    private static void Defringe(ref double r, ref double g, ref double b, CameraRawOptics optics)
    {
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), chroma = max - min;
        if (chroma < 1e-6) return;
        var hue = HueDegrees(r, g, b);
        var sat = chroma / max;
        double reduce = 0;
        if (optics.PurpleAmount > 0 && HueInRange(hue, optics.PurpleHueLow, optics.PurpleHueHigh)) reduce = Math.Max(reduce, optics.PurpleAmount / 100);
        if (optics.GreenAmount > 0 && HueInRange(hue, optics.GreenHueLow, optics.GreenHueHigh)) reduce = Math.Max(reduce, optics.GreenAmount / 100);
        if (reduce <= 0) return;
        var lum = Rec709(r, g, b);
        var factor = 1 - reduce * sat;
        r = Clamp01(lum + (r - lum) * factor); g = Clamp01(lum + (g - lum) * factor); b = Clamp01(lum + (b - lum) * factor);
    }

    /// <summary>Slides the red and blue channels apart radially, opposite to how a lens fringes them.</summary>
    private static void Chromatic(SKBitmap bitmap, double strength, CancellationToken cancellation)
    {
        using var copy = Pixels.Clone(bitmap);
        int width = bitmap.Width, height = bitmap.Height, stride = bitmap.RowBytes;
        var floating = bitmap.ColorType == SKColorType.RgbaF32;
        byte* pixels = (byte*)bitmap.GetPixels(), source = (byte*)copy.GetPixels();
        double cx = width * 0.5, cy = height * 0.5, maxR = Math.Sqrt(cx * cx + cy * cy);
        ForRows(height, y =>
        {
            var row = pixels + (long)y * stride;
            var from = source + (long)y * copy.RowBytes;
            for (var x = 0; x < width; x++)
            {
                var p = row + x * (floating ? 16 : 4);
                if (Alpha(p, floating) == 0) continue;
                double dx = x + 0.5 - cx, dy = y + 0.5 - cy, radial = Math.Sqrt(dx * dx + dy * dy) / maxR;
                var shift = strength * radial * radial * 2.5;
                var bpp = floating ? 16 : 4;
                byte* pr = from + ClampedIndex((int)Math.Round(x - shift), width) * bpp, pb = from + ClampedIndex((int)Math.Round(x + shift), width) * bpp;
                Read(from + x * bpp, floating, out _, out var g, out _);
                Read(pr, floating, out var r, out _, out _);
                Read(pb, floating, out _, out _, out var b);
                Write(p, r, g, b, floating);
            }
        }, cancellation);
    }

    private static void VignetteCorrect(ref double r, ref double g, ref double b, int x, int y, int width, int height, double amount, double midpoint)
    {
        if (amount == 0) return;
        double nx = (x + 0.5) / width * 2 - 1, ny = (y + 0.5) / height * 2 - 1;
        var distance = Math.Sqrt(nx * nx + ny * ny) / Math.Sqrt(2);
        var t = Clamp01((distance - midpoint / 100 * 0.85) / 0.35);
        var lift = amount / 100 * (t * t * (3 - 2 * t));
        if (lift > 0) { r = Clamp01(r + (1 - r) * lift); g = Clamp01(g + (1 - g) * lift); b = Clamp01(b + (1 - b) * lift); }
        else { var factor = 1 + lift; r *= factor; g *= factor; b *= factor; }
    }

    internal static void Optics(SKBitmap bitmap, CameraRawOptics optics, double scale, CancellationToken cancellation = default)
    {
        if (optics.DistortionK != 0)
        {
            using var warped = ImageFilters.Distort(bitmap, optics.DistortionK);
            Pixels.CopyPixels(warped, bitmap);
        }
        if (optics.RemoveChromaticAberration) Chromatic(bitmap, 0.45, cancellation);
        var vignette = optics.VignetteAmount + (optics.EnableLensProfile ? optics.ProfileVignetting / 100 * 35 : 0);
        if (optics.PurpleAmount == 0 && optics.GreenAmount == 0 && vignette == 0) return;
        int width = bitmap.Width, height = bitmap.Height, stride = bitmap.RowBytes;
        var floating = bitmap.ColorType == SKColorType.RgbaF32;
        var pixels = (byte*)bitmap.GetPixels();
        ForRows(height, y =>
        {
            var row = pixels + (long)y * stride;
            for (var x = 0; x < width; x++)
            {
                var p = row + x * (floating ? 16 : 4);
                if (Alpha(p, floating) == 0) continue;
                Read(p, floating, out var r, out var g, out var b);
                Defringe(ref r, ref g, ref b, optics);
                VignetteCorrect(ref r, ref g, ref b, x, y, width, height, vignette, optics.VignetteMidpoint);
                Write(p, r, g, b, floating);
            }
        }, cancellation);
    }

    // ---- Detail -------------------------------------------------------------------------------------------------

    private static double DetailRadius(double slider, double scale) => Math.Clamp((0.5 + slider / 100 * 2.5) * (scale > 0 ? scale : 1), 0.5, 64);

    /// <summary>How much a pixel's brightness differs from its eight neighbours <paramref name="radius"/> away.</summary>
    private static float EdgeAt(float[] luma, int width, int height, int x, int y, int radius)
    {
        if (radius < 1) radius = 1;
        var center = luma[y * width + x];
        float sum = 0;
        var count = 0;
        for (var dy = -radius; dy <= radius; dy += radius)
        for (var dx = -radius; dx <= radius; dx += radius)
        {
            if (dx == 0 && dy == 0) continue;
            int sx = x + dx, sy = y + dy;
            if (sx < 0 || sy < 0 || sx >= width || sy >= height) continue;
            sum += Math.Abs(luma[sy * width + sx] - center);
            count++;
        }
        return count == 0 ? 0 : sum / count;
    }

    internal static void Detail(byte* pixels, int width, int height, int stride, CameraRawDetail detail, double scale,
        bool floating = false, bool sharpenMask = false, CancellationToken cancellation = default)
    {
        using var pool = new PlanePool();
        var luma = LumaPlane(pool, pixels, width, height, stride, floating, cancellation: cancellation);
        var work = pool.Rent(width * height);
        if (detail.NoiseLuminance > 0)
        {
            BoxBlur(luma, work, width, height, EffectsRadius(1 + detail.NoiseLuminance / 50, scale), cancellation);
            double strength = detail.NoiseLuminance / 100, preserve = detail.NoiseLuminanceDetail / 100, contrast = detail.NoiseLuminanceContrast / 100;
            var smoothed = pool.Rent(width * height);
            ForRows(height, y =>
            {
                var row = pixels + (long)y * stride;
                for (var x = 0; x < width; x++)
                {
                    var p = row + x * (floating ? 16 : 4);
                    if (Alpha(p, floating) == 0) continue;
                    var index = y * width + x;
                    var edge = EdgeAt(luma, width, height, x, y, 1);
                    var local = strength * (1 - preserve * Math.Min(1, edge * 6));
                    var target = (float)(luma[index] * (1 - local) + work[index] * local);
                    if (contrast != 0) target = (float)(target + contrast * 0.25 * (luma[index] - work[index]));
                    smoothed[index] = target;
                    Read(p, floating, out var r, out var g, out var b);
                    ScaleLuminance(ref r, ref g, ref b, target);
                    Write(p, r, g, b, floating);
                }
            }, cancellation);
            luma = smoothed;
        }
        if (detail.NoiseColor > 0)
        {
            var chroma = pool.Rent(width * height);
            ForRows(height, y =>
            {
                var row = pixels + (long)y * stride;
                for (var x = 0; x < width; x++)
                {
                    var p = row + x * (floating ? 16 : 4);
                    if (Alpha(p, floating) == 0) continue;
                    Read(p, floating, out var r, out var g, out var b);
                    RgbToHsl(r, g, b, out _, out var s, out _);
                    chroma[y * width + x] = (float)s;
                }
            }, cancellation);
            var chromaBlur = pool.Rent(width * height);
            BoxBlur(chroma, chromaBlur, width, height, EffectsRadius(1 + detail.NoiseColorSmoothness / 40, scale), cancellation);
            double strength = detail.NoiseColor / 100, preserve = detail.NoiseColorDetail / 100;
            ForRows(height, y =>
            {
                var row = pixels + (long)y * stride;
                for (var x = 0; x < width; x++)
                {
                    var p = row + x * (floating ? 16 : 4);
                    if (Alpha(p, floating) == 0) continue;
                    var index = y * width + x;
                    var edge = Math.Abs(chroma[index] - chromaBlur[index]);
                    var local = strength * (1 - preserve * Math.Min(1, edge * 4));
                    var sat = chroma[index] * (1 - local) + chromaBlur[index] * local;
                    Read(p, floating, out var r, out var g, out var b);
                    RgbToHsl(r, g, b, out var h, out _, out var l);
                    HslToRgb(h, sat, l, out r, out g, out b);
                    Write(p, r, g, b, floating);
                }
            }, cancellation);
        }
        if (detail.SharpenAmount > 0 || sharpenMask)
        {
            luma = LumaPlane(pool, pixels, width, height, stride, floating, cancellation: cancellation);
            var radius = EffectsRadius(DetailRadius(detail.SharpenRadius, scale), 1);
            if (!sharpenMask) BoxBlur(luma, work, width, height, radius, cancellation);
            double amount = detail.SharpenAmount / 100, detailMix = detail.SharpenDetail / 100, threshold = detail.SharpenMasking / 100 * 0.35;
            ForRows(height, y =>
            {
                var row = pixels + (long)y * stride;
                for (var x = 0; x < width; x++)
                {
                    var p = row + x * (floating ? 16 : 4);
                    if (Alpha(p, floating) == 0) continue;
                    var index = y * width + x;
                    var edge = EdgeAt(luma, width, height, x, y, radius);
                    var mask = Clamp01((edge * (0.5 + detailMix) - threshold) / Math.Max(0.04, 0.35 - threshold * 0.5));
                    if (sharpenMask) { Write(p, mask, mask, mask, floating); continue; }
                    var sharpened = Clamp01(luma[index] + (luma[index] - work[index]) * amount * mask * (0.5 + detailMix));
                    Read(p, floating, out var r, out var g, out var b);
                    ScaleLuminance(ref r, ref g, ref b, sharpened);
                    Write(p, r, g, b, floating);
                }
            }, cancellation);
        }
    }

    // ---- Calibration --------------------------------------------------------------------------------------------

    private static FloatPixelOp Calibration(CameraRawCalibration calibration)
    {
        var versionScale = calibration.Process switch { <= 1 => 0.55, 2 => 0.65, 3 => 0.75, 4 => 0.85, 5 => 0.92, _ => 1.0 };
        var tint = calibration.ShadowTint / 100 * versionScale;
        double rh = calibration.RedHue / 100 * (15.0 / 360) * versionScale, rs = calibration.RedSaturation / 100 * 0.45 * versionScale;
        double gh = calibration.GreenHue / 100 * (15.0 / 360) * versionScale, gs = calibration.GreenSaturation / 100 * 0.45 * versionScale;
        double bh = calibration.BlueHue / 100 * (15.0 / 360) * versionScale, bs = calibration.BlueSaturation / 100 * 0.45 * versionScale;
        return [MethodImpl(MethodImplOptions.AggressiveOptimization)] (ref double r, ref double g, ref double b, int x, int y) =>
        {
            if (tint == 0 && (r >= g && r >= b ? rh == 0 && rs == 0 :
                g >= b ? gh == 0 && gs == 0 : bh == 0 && bs == 0)) return;
            RgbToHsl(r, g, b, out var h, out var s, out var l);
            if (l < 0.35 && tint != 0)
            {
                h += tint * 0.06;
                if (h < 0) h += 1;
                if (h >= 1) h -= 1;
            }
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            if (max - min > 1e-5)
            {
                if (r >= g && r >= b) { h += rh; s = Clamp01(s * (1 + rs)); }
                else if (g >= r && g >= b) { h += gh; s = Clamp01(s * (1 + gs)); }
                else { h += bh; s = Clamp01(s * (1 + bs)); }
                if (h < 0) h += 1;
                if (h >= 1) h -= 1;
            }
            HslToRgb(h, s, l, out r, out g, out b);
        };
    }
}
