using Composa.Rendering;
using SkiaSharp;

namespace Composa.Filters;

public enum ScreenColors { BlackWhite, TwoColors, Original }
public enum DitherStyle { Atkinson, FloydSteinberg, Bayer2, Bayer4, Bayer8, Dots, Lines, Diamonds, Patterns, Ascii }

public sealed record DitherSettings
{
    public const string DefaultCharacters = " .:-=+*#%@";
    public DitherStyle Style { get; init; }
    public int PixelSize { get; init; } = 2;
    public bool DotPixels { get; init; }
    public int CellSize { get; init; } = 8;
    public int TextSize { get; init; } = 14;
    public double Angle { get; init; } = 45;
    public int Levels { get; init; } = 2;
    public double Diffusion { get; init; } = 100;
    public double Density { get; init; }
    public double Contrast { get; init; }
    public ScreenColors Colors { get; init; }
    public uint Dark { get; init; } = 0xFF000000;
    public uint Light { get; init; } = 0xFFFFFFFF;
    public bool LightOnDark { get; init; } = true;
    public string Characters { get; init; } = DefaultCharacters;
}

public sealed record ScanlinesSettings
{
    public int LineSpacing { get; init; } = 4;
    public double Thickness { get; init; } = 70;
    public double Glow { get; init; }
    public double Dots { get; init; }
    public double Displace { get; init; }
    public double Smoothness { get; init; } = 50;
    public double Threshold { get; init; }
    public double Wobble { get; init; }
    public double Split { get; init; }
    public double Density { get; init; }
    public double Contrast { get; init; }
    public double BlackLevel { get; init; }
    public ScreenColors Colors { get; init; }
    public uint Dark { get; init; } = 0xFF000000;
    public uint Light { get; init; } = 0xFFFFFFFF;
}

public static unsafe partial class ImageFilters
{
    private static readonly (int X, int Y, int Weight)[] AtkinsonTaps = [(1, 0, 1), (2, 0, 1), (-1, 1, 1), (0, 1, 1), (1, 1, 1), (0, 2, 1)];
    private static readonly (int X, int Y, int Weight)[] FloydTaps = [(1, 0, 7), (-1, 1, 3), (0, 1, 5), (1, 1, 1)];
    private static readonly ulong[] MacPatterns =
    [
        0x0000000000000000, 0x8000000008000000, 0x8800220088002200, 0x8040201008040201,
        0x8822882288228822, 0x00FF000000FF0000, 0x1122448811224488, 0xAA00AA00AA00AA00,
        0x8855225588552255, 0xFF808080FF080808, 0xAA55AA55AA55AA55, 0x8142241818244281,
        0x77AADDAA77AADDAA, 0xEEDDBB77EEDDBB77, 0x77FFDDFF77FFDDFF, 0x7FFFFFFFF7FFFFFF, ulong.MaxValue
    ];

    private static float ScreenTone(double value, double density, double contrast)
    {
        var gamma = Math.Pow(3, Math.Clamp(density, -100, 100) / 100);
        var gain = Math.Pow(3, Math.Clamp(contrast, -100, 100) / 100);
        return (float)Clamp01((Math.Pow(Clamp01(value), gamma) - .5) * gain + .5);
    }

    private static PixelValue ScreenColor(uint color)
    {
        var c = new SKColor(color);
        return new(c.Red / 255f, c.Green / 255f, c.Blue / 255f, 1);
    }

    private static double Bayer(int x, int y, int order)
    {
        int index = 0;
        for (var bit = 0; bit < order; bit++)
        {
            int row = (y >> bit) & 1, col = (x >> bit) & 1;
            index = index * 4 + ((row ^ col) * 2 + row);
        }
        return (index + .5) / (1 << (order * 2));
    }

    private static SKBitmap Dither(SKBitmap source, DitherSettings s)
    {
        if (s.Style == DitherStyle.Ascii) return DitherAscii(source, s);
        int block = Math.Clamp(s.PixelSize, 1, 32);
        int width = (source.Width + block - 1) / block, height = (source.Height + block - 1) / block;
        using var downsampled = block == 1 ? null : Pixels.NewLike(source, width, height);
        if (downsampled != null)
        {
            using var canvas = new SKCanvas(downsampled);
            canvas.DrawImage(Pixels.ImageOf(source), SKRect.Create(width, height), new SKSamplingOptions(SKCubicResampler.Mitchell));
        }
        var input = new PixelBuffer(downsampled ?? source);
        var original = new PixelBuffer(source);
        var result = Pixels.NewLike(source);
        var output = new PixelBuffer(result);
        var dark = ScreenColor(s.Colors == ScreenColors.TwoColors ? s.Dark : 0xFF000000);
        var light = ScreenColor(s.Colors == ScreenColors.TwoColors ? s.Light : 0xFFFFFFFF);
        var originalColors = s.Colors == ScreenColors.Original;
        int steps = Math.Clamp(s.Levels, 2, 8) - 1;
        int cell = Math.Clamp(s.CellSize, 4, 64);
        var angle = Math.Clamp(s.Angle, -90, 90) * Math.PI / 180;
        double cos = Math.Cos(angle), sin = Math.Sin(angle);
        var diffusion = s.Style is DitherStyle.Atkinson or DitherStyle.FloydSteinberg;
        var taps = s.Style == DitherStyle.Atkinson ? AtkinsonTaps : FloydTaps;
        var errors = diffusion ? new PixelValue[3 * width] : [];
        float gain = (float)Math.Clamp(s.Diffusion, 0, 100) / (s.Style == DitherStyle.Atkinson ? 800 : 1600);
        for (int y = 0; y < height; y++)
        {
            FilterExecution.Checkpoint();
            bool reverse = diffusion && (y & 1) != 0;
            for (int i = 0; i < width; i++)
            {
                int x = reverse ? width - 1 - i : i;
                var p = input.Read(x, y).Straight;
                var value = originalColors
                    ? new PixelValue(ScreenTone(p.R, s.Density, s.Contrast), ScreenTone(p.G, s.Density, s.Contrast), ScreenTone(p.B, s.Density, s.Contrast), 0)
                    : new PixelValue(ScreenTone(Rec709(p.R, p.G, p.B), s.Density, s.Contrast), 0, 0, 0);
                if (diffusion)
                {
                    int at = (y % 3) * width + x;
                    value += errors[at];
                    errors[at] = default;
                    var quantized = Quantize(value, .5);
                    if (p.A > 0)
                    {
                        var error = (value + quantized * -1) * gain;
                        foreach (var tap in taps)
                        {
                            int next = x + (reverse ? -tap.X : tap.X);
                            if ((uint)next < width) errors[((y + tap.Y) % 3) * width + next] += error * tap.Weight;
                        }
                    }
                    value = quantized;
                }
                else if (s.Style is >= DitherStyle.Bayer2 and <= DitherStyle.Bayer8)
                    value = Quantize(value, Bayer(x, y, 1 + (int)s.Style - (int)DitherStyle.Bayer2));
                else
                {
                    double u = ((x + .5) * cos - (y + .5) * sin) / cell;
                    double v = ((y + .5) * cos + (x + .5) * sin) / cell;
                    u -= Math.Floor(u) + .5;
                    v -= Math.Floor(v) + .5;
                    float Mark(float tone)
                    {
                        var ink = s.LightOnDark ? tone : 1 - tone;
                        var spot = s.Style switch
                        {
                            DitherStyle.Dots => Math.PI * (u * u + v * v),
                            DitherStyle.Lines => 2 * Math.Abs(v),
                            _ => Math.Abs(u) + Math.Abs(v)
                        };
                        bool mark = s.Style == DitherStyle.Patterns
                            ? ((MacPatterns[(int)Math.Round(ink * (MacPatterns.Length - 1))] >> (63 - ((y & 7) * 8 + (x & 7)))) & 1) != 0
                            : ink > 0 && (ink >= 1 || ink >= spot);
                        return mark == s.LightOnDark ? 1 : 0;
                    }
                    value = new(Mark(value.R), Mark(value.G), Mark(value.B), 0);
                }
                var screen = originalColors ? value : dark * (1 - value.R) + light * value.R;
                for (int iy = 0; iy < block && y * block + iy < source.Height; iy++)
                for (int ix = 0; ix < block && x * block + ix < source.Width; ix++)
                {
                    int px = x * block + ix, py = y * block + iy;
                    double rx = (ix + .5) / block - .5, ry = (iy + .5) / block - .5;
                    var color = s.DotPixels && rx * rx + ry * ry > .25 ? dark : screen;
                    output.Write(px, py, (color with { A = original.Read(px, py).A }).Premultiplied);
                }
            }
        }
        return result;

        PixelValue Quantize(PixelValue value, double threshold)
        {
            float Q(float v) => (float)(Math.Floor(Clamp01(v) * steps + threshold) / steps);
            return new(Q(value.R), Q(value.G), Q(value.B), 0);
        }
    }

    private static SKBitmap DitherAscii(SKBitmap source, DitherSettings s)
    {
        using var typeface = SKTypeface.FromFamilyName("monospace");
        int height = Math.Clamp(s.TextSize, 6, 64), width = Math.Max(1, (int)Math.Round(height * .6));
        using var font = new SKFont(typeface, height);
        using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White };
        var characters = s.Characters.Where(c => !char.IsControl(c)).Distinct().Take(64).ToArray();
        if (characters.Length == 0) characters = DitherSettings.DefaultCharacters.ToCharArray();
        var glyphs = characters.Select(character =>
        {
            using var mask = Pixels.NewMask(width, height);
            using (var canvas = new SKCanvas(mask)) canvas.DrawText(character.ToString(), width / 2f, height * .8f, SKTextAlign.Center, font, paint);
            var coverage = new float[width * height];
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++) coverage[y * width + x] = mask.GetPixel(x, y).Alpha / 255f;
            return coverage;
        }).OrderBy(glyph => glyph.Sum()).ToArray();
        var input = new PixelBuffer(source);
        var result = Pixels.NewLike(source);
        var output = new PixelBuffer(result);
        var dark = ScreenColor(s.Colors == ScreenColors.TwoColors ? s.Dark : 0xFF000000);
        var light = ScreenColor(s.Colors == ScreenColors.TwoColors ? s.Light : 0xFFFFFFFF);
        if (!s.LightOnDark) (dark, light) = (light, dark);
        for (int y = 0; y < source.Height; y += height)
        for (int x = 0; x < source.Width; x += width)
        {
            if (x == 0) FilterExecution.Checkpoint();
            var total = default(PixelValue);
            for (int iy = 0; iy < height && y + iy < source.Height; iy++)
            for (int ix = 0; ix < width && x + ix < source.Width; ix++) total += input.Read(x + ix, y + iy);
            var average = total.A > 0 ? total * (1 / total.A) : default;
            var tone = ScreenTone(Rec709(average.R, average.G, average.B), s.Density, s.Contrast);
            var glyph = glyphs[(int)Math.Round((s.LightOnDark ? tone : 1 - tone) * (glyphs.Length - 1))];
            var ink = s.Colors == ScreenColors.Original ? average : light;
            for (int iy = 0; iy < height && y + iy < source.Height; iy++)
            for (int ix = 0; ix < width && x + ix < source.Width; ix++)
            {
                var coverage = glyph[iy * width + ix];
                var color = dark * (1 - coverage) + ink * coverage;
                output.Write(x + ix, y + iy, (color with { A = input.Read(x + ix, y + iy).A }).Premultiplied);
            }
        }
        return result;
    }

    private static SKBitmap Scanlines(SKBitmap source, ScanlinesSettings s)
    {
        var result = Pixels.NewLike(source);
        var input = new PixelBuffer(source);
        var output = new PixelBuffer(result);
        int spacing = Math.Clamp(s.LineSpacing, 2, 32);
        double thickness = Math.Clamp(s.Thickness, 5, 100) / 100;
        double threshold = Math.Clamp(s.Threshold, 0, 100) / 100, dots = Math.Clamp(s.Dots, 0, 100) / 100;
        double displacement = Math.Clamp(s.Displace, -100, 100), wobble = Math.Clamp(s.Wobble, 0, 64);
        double split = Math.Clamp(s.Split, 0, 16), black = Math.Clamp(s.BlackLevel, 0, 100) / 100;
        var dark = ScreenColor(s.Colors == ScreenColors.TwoColors ? s.Dark : 0xFF000000);
        var light = ScreenColor(s.Colors == ScreenColors.TwoColors ? s.Light : 0xFFFFFFFF);
        using var softened = displacement != 0 && s.Smoothness > 0 ? BlurSameSize(source, Math.Clamp(s.Smoothness, 0, 100) * .16) : null;
        var displacementInput = softened != null ? new PixelBuffer(softened) : input;
        FilterExecution.For(0, input.Height, y =>
        {
            double sway = Math.Sin(y * .09) * wobble;
            for (int x = 0; x < input.Width; x++)
            {
                var original = input.Read(x, y);
                if (original.A <= 0) continue;
                var p = SampleScreen(input, x + sway, y, true).Straight;
                var tone = ScreenTone(Rec709(p.R, p.G, p.B), s.Density, s.Contrast);
                var height = displacementInput.Read(x, y).Straight;
                var phase = (y + .5 + displacement * Rec709(height.R, height.G, height.B)) / spacing;
                var line = Math.Abs(phase - Math.Floor(phase) - .5) * 2;
                var width = thickness * (.2 + .8 * tone);
                if (tone < dots)
                {
                    double across = (x + sway + .5) / spacing;
                    across = Math.Abs(across - Math.Floor(across) - .5) * (1 - tone / dots) * 2;
                    line = double.Hypot(line, across);
                }
                var coverage = tone < threshold ? 0 : (float)Clamp01((width - line) * spacing + .5);
                var boost = (float)(black + (1 - black) * tone);
                if (s.Colors == ScreenColors.Original)
                {
                    var red = SampleScreen(input, x + sway - split, y, true).Straight.R;
                    var blue = SampleScreen(input, x + sway + split, y, true).Straight.B;
                    var ink = new PixelValue(ScreenTone(red, s.Density, s.Contrast), ScreenTone(p.G, s.Density, s.Contrast),
                        ScreenTone(blue, s.Density, s.Contrast), 1);
                    output.Write(x, y, ((ink * ((float)(1 - black) * coverage) + light * ((float)black * coverage)) with { A = original.A }).Premultiplied);
                }
                else output.Write(x, y, ((dark * (1 - coverage * boost) + light * (coverage * boost)) with { A = original.A }).Premultiplied);
            }
        });
        if (s.Glow <= 0) return result;
        using var glow = BlurSameSize(result, spacing * 1.25);
        var halos = new PixelBuffer(glow);
        var intensity = (float)Math.Clamp(s.Glow, 0, 100) / 100;
        FilterExecution.For(0, output.Height, y =>
        {
            for (int x = 0; x < output.Width; x++)
            {
                var p = output.Read(x, y);
                output.Write(x, y, (p + halos.Read(x, y) * intensity) with { A = p.A });
            }
        });
        Pixels.Invalidate(result);
        return result;
    }

    private static SKBitmap BlurSameSize(SKBitmap source, double radius)
    {
        if (source.ColorType == SKColorType.RgbaF32)
        {
            var copy = Pixels.Clone(source);
            FloatGaussian.ApplyInPlace(copy, radius);
            return copy;
        }
        var result = Pixels.NewLike(source);
        using var blur = SKImageFilter.CreateBlur((float)radius, (float)radius, SKShaderTileMode.Clamp);
        using var paint = new SKPaint { ImageFilter = blur };
        using var canvas = new SKCanvas(result);
        canvas.DrawBitmap(source, 0, 0, paint);
        return result;
    }

    private static PixelValue SampleScreen(PixelBuffer input, double x, double y, bool clamp = false)
    {
        int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y);
        float fx = (float)(x - ix), fy = (float)(y - iy);
        PixelValue Read(int px, int py) => clamp ? input.Read(Math.Clamp(px, 0, input.Width - 1), Math.Clamp(py, 0, input.Height - 1))
            : (uint)px < input.Width && (uint)py < input.Height ? input.Read(px, py) : default;
        return (Read(ix, iy) * (1 - fx) + Read(ix + 1, iy) * fx) * (1 - fy) +
            (Read(ix, iy + 1) * (1 - fx) + Read(ix + 1, iy + 1) * fx) * fy;
    }
}
