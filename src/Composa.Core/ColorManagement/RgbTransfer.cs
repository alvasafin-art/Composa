using Composa.Filters;
using SkiaSharp;

namespace Composa.ColorManagement;

/// <summary>Channel TRCs in the working RGB, including profiles with separate sampled curves.
/// Tables come from the same CMM as document conversion, with no gamut or byte intermediate.</summary>
internal sealed class RgbTransfer
{
    private readonly float[][]? decode, encode;
    private readonly float[]? curve;
    internal RgbTransfer(RgbProfile profile)
    {
        if (RgbProfile.SameSpace(profile.Space, RgbProfile.Srgb.Space)) return;
        if (profile.Space.GetNumericalTransferFunction(out var function) && function.G > 0 && function.A > 0)
        { curve = function.Values; return; }
        using var linear = profile.Space.ToLinearGamma();
        decode = Tables(profile.Space, linear); encode = Tables(linear, profile.Space);
    }

    private static unsafe float[][] Tables(SKColorSpace from, SKColorSpace to)
    {
        const int side = 256;
        using var source = new SKBitmap(new SKImageInfo(side, side, SKColorType.RgbaF32, SKAlphaType.Premul, from));
        using var target = new SKBitmap(source.Info.WithColorSpace(to));
        var input = (float*)source.GetPixels();
        for (var i = 0; i <= ushort.MaxValue; i++) { input[i * 4] = input[i * 4 + 1] = input[i * 4 + 2] = i / 65535f; input[i * 4 + 3] = 1; }
        using var pixmap = source.PeekPixels();
        if (!pixmap.ReadPixels(target.Info, target.GetPixels(), target.RowBytes)) throw new InvalidOperationException("The RGB profile's tone curves could not be evaluated.");
        var output = (float*)target.GetPixels(); var values = new[] { new float[65536], new float[65536], new float[65536] };
        for (var c = 0; c < 3; c++) for (var i = 0; i <= ushort.MaxValue; i++) values[c][i] = Math.Clamp(output[i * 4 + c], 0, 1);
        return values;
    }

    private static double Sample(float[] table, double value)
    {
        var at = Math.Clamp(value, 0, 1) * ushort.MaxValue; var i = (int)at;
        return i == ushort.MaxValue ? table[i] : table[i] + (table[i + 1] - table[i]) * (at - i);
    }
    internal double Decode(double value, int channel = 0)
    {
        if (curve is { } c) return value < c[4] ? c[3] * value + c[6] : Math.Pow(c[1] * value + c[2], c[0]) + c[5];
        return decode == null ? CameraRawPixels.SrgbToLinear(value) : Sample(decode[channel], value);
    }
    internal double Encode(double value, int channel = 0)
    {
        value = Math.Clamp(value, 0, 1);
        if (curve is { } c) return value < c[3] * c[4] + c[6] && c[3] != 0
            ? (value - c[6]) / c[3] : (Math.Pow(Math.Max(0, value - c[5]), 1d / c[0]) - c[2]) / c[1];
        return encode == null ? CameraRawPixels.LinearToSrgb(value) : Sample(encode[channel], value);
    }

    // Temporary headroom for tone recovery. Extend the working curve past white before writing bounded pixels.
    internal double EncodeWithHeadroom(double value, int channel)
    {
        if (value <= 1) return Encode(value, channel);
        if (curve is { } c) return (Math.Pow(value - c[5], 1d / c[0]) - c[2]) / c[1];
        if (encode == null) return 1.055 * Math.Pow(value, 1 / 2.4) - 0.055;
        const double step = 1d / 256;
        var white = Sample(encode[channel], 1);
        var slope = Math.Max(.01, (white - Sample(encode[channel], 1 - step)) / step);
        return white + (value - 1) * slope;
    }

    internal Func<double, double> ExposureCurve(double gain, int channel, bool headroom)
    {
        double Convert(double encoded)
        {
            var linear = Decode(encoded, channel) * gain;
            return headroom ? EncodeWithHeadroom(linear, channel) : Encode(linear, channel);
        }

        // On the power-law part of a numerical transfer curve, its inverse cancels the input exponent.
        // Keep exact evaluation at the toe, on offset curves, and on sampled custom profiles.
        if (decode != null || curve is { } parameters && parameters[5] != 0) return Convert;
        var gamma = curve?[0] ?? 2.4;
        var a = curve?[1] ?? (1 / 1.055);
        var b = curve?[2] ?? (.055 / 1.055);
        var encodedToe = curve?[4] ?? .04045;
        var linearToe = curve is { } c ? c[3] * (double)c[4] + c[6] : .0031308;
        var minimum = Math.Max(encodedToe, (Math.Pow(Math.Max(0, linearToe / gain), 1 / gamma) - b) / a);
        var scale = Math.Pow(gain, 1 / gamma);
        var offset = b / a;
        var ceiling = headroom ? double.PositiveInfinity : Encode(1, channel);
        return encoded => encoded >= minimum ? Math.Min(ceiling, (encoded + offset) * scale - offset) : Convert(encoded);
    }
}
