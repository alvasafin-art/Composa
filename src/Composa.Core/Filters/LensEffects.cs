using Composa.Rendering;
using SkiaSharp;

namespace Composa.Filters;

public enum LensEffect { AnamorphicFlare, Starburst, Mist, Prism, Bokeh }
public enum BokehShape { Round, Hexagon, Oval, CatsEye }

public sealed record LensEffectSettings
{
    public LensEffect Effect { get; init; }
    public double Threshold { get; init; } = 90;
    public double FlareAmount { get; init; } = 50;
    public double FlareLength { get; init; } = 60;
    public double FlareBlue { get; init; } = 80;
    public double StarAmount { get; init; } = 50;
    public double StarLength { get; init; } = 12;
    public int StarPoints { get; init; } = 6;
    public double StarAngle { get; init; } = 15;
    public double MistStrength { get; init; } = 50;
    public double MistSize { get; init; } = 30;
    public double PrismAmount { get; init; } = 80;
    public int PrismCopies { get; init; } = 5;
    public double PrismOffset { get; init; } = 6;
    public double PrismAngle { get; init; } = 180;
    public bool PrismBothWays { get; init; }
    public double PrismBlur { get; init; }
    public double PrismFringe { get; init; } = 30;
    public double BokehRadius { get; init; } = 2;
    public double BokehBrightness { get; init; } = 50;
    public double BokehRing { get; init; } = 100;
    public BokehShape BokehShape { get; init; }

    public bool IsIdentity => Effect switch
    {
        LensEffect.AnamorphicFlare => FlareAmount <= 0, LensEffect.Starburst => StarAmount <= 0,
        LensEffect.Mist => MistStrength <= 0, LensEffect.Prism => PrismAmount <= 0,
        _ => false
    };
}

public static unsafe partial class ImageFilters
{
    private static SKBitmap LensEffects(SKBitmap source, LensEffectSettings s)
    {
        if (s.IsIdentity) return Pixels.Clone(source);
        int width = source.Width, height = source.Height, side = Math.Max(width, height);
        var profile = Pixels.ProfileOf(source);
        var transfer = profile.Transfer;
        using var linear = Pixels.NewWorkingColor(width, height, Model.ColorDepth.Sixteen, profile);
        var input = new PixelBuffer(source);
        var light = new PixelBuffer(linear);
        FilterExecution.For(0, height, y =>
        {
            for (int x = 0; x < width; x++)
            {
                var p = input.Read(x, y).Straight;
                light.Write(x, y, new PixelValue((float)transfer.Decode(p.R), (float)transfer.Decode(p.G),
                    (float)transfer.Decode(p.B), p.A).Premultiplied);
            }
        });

        double mistScale = side * (.2 + Percent(s.MistSize) * 1.8) / 100;
        using var near = s.Effect == LensEffect.Mist ? BlurSameSize(linear, mistScale * .6) : null;
        using var far = s.Effect == LensEffect.Mist ? BlurSameSize(linear, mistScale * 4) : null;
        var nearLight = near != null ? new PixelBuffer(near) : light;
        var farLight = far != null ? new PixelBuffer(far) : light;
        var threshold = transfer.Decode(Math.Clamp(s.Threshold, 50, 100) / 100);
        var flare = s.Effect == LensEffect.AnamorphicFlare;
        var rays = flare ? 2 : Math.Clamp(s.StarPoints, 4, 14);
        var reach = side * (flare ? Math.Clamp(s.FlareLength, 1, 100) : Math.Clamp(s.StarLength, 2, 40)) / 100;
        var baseAngle = (flare ? 0 : -s.StarAngle) * Math.PI / 180;
        var directions = Enumerable.Range(0, rays).Select(i => baseAngle + i * 2 * Math.PI / rays)
            .Select(a => new SKPoint((float)Math.Cos(a), (float)Math.Sin(a))).ToArray();
        var prismAngle = -s.PrismAngle * Math.PI / 180;
        double prismX = Math.Cos(prismAngle), prismY = Math.Sin(prismAngle);
        var radius = Math.Clamp(s.BokehRadius, .5, 6) * side / 100;
        var bokeh = Enumerable.Range(0, 64).Select(i =>
        {
            var a = i * Math.PI * (3 - Math.Sqrt(5));
            var r = Math.Sqrt((i + .5) / 64);
            if (s.BokehShape == BokehShape.Hexagon) r *= Math.Cos(Math.PI / 6) / Math.Cos(Math.IEEERemainder(a, Math.PI / 3));
            return new SKPoint((float)(Math.Cos(a) * r), (float)(Math.Sin(a) * r));
        }).ToArray();
        var result = Pixels.NewLike(source);
        var output = new PixelBuffer(result);
        FilterExecution.For(0, height, y =>
        {
            for (int x = 0; x < width; x++)
            {
                var current = light.Read(x, y);
                var value = s.Effect switch
                {
                    LensEffect.Mist => Mist(current, x, y),
                    LensEffect.Prism => Prism(current, x, y),
                    LensEffect.Bokeh => Aperture(x, y),
                    _ => Flare(current, x, y)
                };
                var straight = value.Straight;
                output.Write(x, y, new PixelValue((float)transfer.Encode(straight.R), (float)transfer.Encode(straight.G),
                    (float)transfer.Encode(straight.B), value.A).Premultiplied);
            }
        });
        return result;

        PixelValue Mist(PixelValue current, int x, int y)
        {
            var scatter = (float)Percent(s.MistStrength) * .4f;
            var spread = nearLight.Read(x, y) * .6f + farLight.Read(x, y) * .4f;
            var glow = Highlight(spread, .6);
            return current * (1 - scatter) + spread * scatter + (glow with { A = 0 }) * scatter;
        }
        PixelValue Prism(PixelValue value, int x, int y)
        {
            var copies = Math.Clamp(s.PrismCopies, 1, 8);
            double spacing = side * Math.Clamp(s.PrismOffset, 0, 50) / 100;
            double fringe = side * Percent(s.PrismFringe) / 100;
            for (var copy = copies; copy > 0; copy--)
            for (int way = 1; way >= (s.PrismBothWays ? -1 : 1); way -= 2)
            {
                double offset = copy * spacing;
                PixelValue Sample(double shift)
                {
                    double px = x - (offset + shift) * prismX * way, py = y - (offset + shift) * prismY * way;
                    var center = SampleScreen(light, px, py);
                    double soft = side * Percent(s.PrismBlur) * copy / 100;
                    return soft <= .5 ? center : (center * 2 + SampleScreen(light, px - soft, py) +
                        SampleScreen(light, px + soft, py) + SampleScreen(light, px, py - soft) + SampleScreen(light, px, py + soft)) * (1f / 6);
                }
                var r = Sample(fringe);
                var g = Sample(0);
                var b = Sample(-fringe);
                var strength = (float)(Percent(s.PrismAmount) * Math.Pow(.78, copy - 1));
                value = new(Math.Max(value.R, r.R * strength), Math.Max(value.G, g.G * strength), Math.Max(value.B, b.B * strength),
                    Math.Max(value.A, Math.Max(r.A, Math.Max(g.A, b.A)) * strength));
            }
            return value;
        }
        PixelValue Flare(PixelValue current, int x, int y)
        {
            var total = default(PixelValue);
            foreach (var axis in directions)
            for (int i = 0; i < 14; i++)
            {
                double t = (i + .5) / 14;
                var streak = Highlight(SampleScreen(light, x - axis.X * reach * t * t, y - axis.Y * reach * t * t), threshold);
                float coating = flare ? (float)(Percent(s.FlareBlue) * t) : 0;
                total += new PixelValue(streak.R * (1 - coating * .8f), streak.G * (1 - coating * .45f),
                    streak.B * (1 - coating) + Math.Max(streak.G, streak.B) * coating * 1.5f, streak.A) * (float)(1 - t);
            }
            var gain = (float)((flare ? Percent(s.FlareAmount) : Percent(s.StarAmount)) / Math.Sqrt(rays) / 3);
            total *= gain;
            return (current + total) with { A = Math.Max(current.A, total.A) };
        }
        PixelValue Aperture(int x, int y)
        {
            var sum = default(PixelValue);
            float weights = 0;
            double radialX = (x + .5 - width / 2.0) / (side / 2.0), radialY = (y + .5 - height / 2.0) / (side / 2.0);
            double angle = Math.Atan2(radialY, radialX), cos = Math.Cos(angle), sin = Math.Sin(angle);
            double squeeze = 1 - .65 * Math.Min(1, double.Hypot(radialX, radialY));
            foreach (var p in bokeh)
            {
                double dx = p.X, dy = p.Y;
                if (s.BokehShape == BokehShape.Oval) dx *= .48;
                if (s.BokehShape == BokehShape.CatsEye) (dx, dy) = (dx * squeeze * cos - dy * sin, dx * squeeze * sin + dy * cos);
                var sample = SampleScreen(light, x + dx * radius, y + dy * radius, clamp: true);
                float weight = (float)(1 + Percent(s.BokehRing) * Math.Max(0, double.Hypot(p.X, p.Y) - .65) * 5);
                var highlight = Highlight(sample, .65) * (float)(.35 + Percent(s.BokehBrightness) * 2);
                sum += ((sample + highlight) with { A = sample.A }) * weight;
                weights += weight;
            }
            return sum * (1 / weights);
        }
        static double Percent(double v) => Math.Clamp(v, 0, 100) / 100;
        static PixelValue Highlight(PixelValue p, double threshold)
        {
            var color = p.Straight;
            double peak = Math.Max(color.R, Math.Max(color.G, color.B));
            return p * (float)Clamp01((peak - threshold) / Math.Max(.0001, 1 - threshold));
        }
    }
}
