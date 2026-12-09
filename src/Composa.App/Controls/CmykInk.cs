using SkiaSharp;

namespace Composa.App.Controls;

/// <summary>CMYK entry for working RGB colors when no printing profile is in use.</summary>
internal static class CmykInk
{
    internal static void FromRgb(SKColor color, Span<double> ink)
    {
        double max = Math.Max(color.Red, Math.Max(color.Green, color.Blue));
        ink[0] = max == 0 ? 0 : 100 * (1 - color.Red / max);
        ink[1] = max == 0 ? 0 : 100 * (1 - color.Green / max);
        ink[2] = max == 0 ? 0 : 100 * (1 - color.Blue / max);
        ink[3] = 100 * (1 - max / 255);
    }

    internal static SKColor ToRgb(double[] ink)
    {
        byte Channel(int index) => (byte)Math.Round(255 * (1 - ink[index] / 100) * (1 - ink[3] / 100));
        return new SKColor(Channel(0), Channel(1), Channel(2));
    }
}
