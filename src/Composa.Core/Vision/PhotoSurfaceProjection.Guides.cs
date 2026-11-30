using SkiaSharp;

namespace Composa.Vision;

internal sealed partial class PhotoSurfaceProjection
{
    private readonly record struct LineGuide(float Angle, float Offset, float Strength);
    private readonly record struct GuidePair(LineGuide Negative, LineGuide Positive)
    {
        public float Angle => (Negative.Angle * Positive.Offset - Positive.Angle * Negative.Offset) /
            (Positive.Offset - Negative.Offset);
    }
    private readonly record struct GuideAxes(GuidePair Horizontal, GuidePair Vertical);

    // A Sobel gradient supplies colour-edge candidates. Paired, extended borders
    // on both families are needed to correct the geometric axes. A lone printed
    // stroke or specular streak cannot rotate the artwork.
    private GuideAxes? GuideFrame(byte[] rgb, SKPoint center, float horizontal, float vertical, float w, float h)
    {
        var size = map.Width * map.Height;
        if (rgb.Length != 8 + size * 3) return null;
        var reach = MathF.Sqrt(w * w + h * h) * .92f;
        var events = new List<(float X, float Y, float Angle, float Strength)>();
        for (var y = Math.Max(1, (int)(center.Y - reach)); y < Math.Min(map.Height - 1, center.Y + reach); y++)
        for (var x = Math.Max(1, (int)(center.X - reach)); x < Math.Min(map.Width - 1, center.X + reach); x++)
        {
            var at = y * map.Width + x;
            float gx = 0, gy = 0, magnitude = 0;
            for (var channel = 0; channel < 3; channel++)
            {
                int At(int dx, int dy) => rgb[8 + channel * size + at + dx + dy * map.Width];
                var dx = At(1, -1) + At(1, 0) * 2 + At(1, 1) - At(-1, -1) - At(-1, 0) * 2 - At(-1, 1);
                var dy = At(-1, 1) + At(0, 1) * 2 + At(1, 1) - At(-1, -1) - At(0, -1) * 2 - At(1, -1);
                var m = dx * dx + dy * dy;
                if (m <= magnitude) continue;
                magnitude = m;
                gx = dx;
                gy = dy;
            }
            if (magnitude < 82 * 82) continue;
            events.Add((x + .5f - center.X, y + .5f - center.Y, MathF.Atan2(-gx, gy), MathF.Min(370, MathF.Sqrt(magnitude))));
        }

        var across = Detect(horizontal, w, h);
        var along = Detect(vertical, h, w);
        if (across == null || along == null ||
            MathF.Abs(MathF.Sin(across.Value.Angle - along.Value.Angle)) < .72f) return null;
        return new(across.Value, along.Value);

        GuidePair? Detect(float expected, float length, float separation)
        {
            const float degrees = MathF.PI / 180;
            const int angleRadius = 18;
            var offsets = Math.Max(8, (int)MathF.Ceiling(separation * .66f));
            var stride = offsets * 2 + 1;
            var bins = 2 * angleRadius + 1;
            var votes = new float[bins * stride];
            var low = Enumerable.Repeat(float.PositiveInfinity, votes.Length).ToArray();
            var high = Enumerable.Repeat(float.NegativeInfinity, votes.Length).ToArray();
            for (var bin = 0; bin < bins; bin++)
            {
                var angle = expected + (bin - angleRadius) * degrees;
                var dx = MathF.Cos(angle);
                var dy = MathF.Sin(angle);
                foreach (var sample in events)
                {
                    if (MathF.Abs(MathF.Sin(sample.Angle - angle)) > .38f) continue;
                    var along = sample.X * dx + sample.Y * dy;
                    if (MathF.Abs(along) > length * .60f) continue;
                    var offset = (int)MathF.Round((-sample.X * dy + sample.Y * dx) * .58f) + offsets;
                    if ((uint)offset >= stride) continue;
                    var index = bin * stride + offset;
                    votes[index] += sample.Strength;
                    low[index] = MathF.Min(low[index], along);
                    high[index] = MathF.Max(high[index], along);
                }
            }

            var candidates = new List<LineGuide>();
            for (var bin = 0; bin < bins; bin++)
            for (var at = 1; at < stride - 1; at++)
            {
                var index = bin * stride + at;
                if (votes[index] < 800 || votes[index] < votes[index - 1] || votes[index] < votes[index + 1]) continue;
                var span = high[index] - low[index];
                if (span < length * .33f || low[index] > length * .19f || high[index] < -length * .19f) continue;
                var offset = (at - offsets) / .58f;
                if (MathF.Abs(offset) < separation * .21f || MathF.Abs(offset) > separation * .94f) continue;
                var score = (votes[index] + .26f * (votes[index - 1] + votes[index + 1])) *
                    MathF.Min(1, span / (length * .78f)) * (1 - .13f * MathF.Abs(bin - angleRadius) / angleRadius);
                candidates.Add(new(expected + (bin - angleRadius) * degrees, offset, score));
            }

            var negatives = candidates.Where(c => c.Offset < 0).OrderByDescending(c => c.Strength).Take(16).ToArray();
            var positives = candidates.Where(c => c.Offset > 0).OrderByDescending(c => c.Strength).Take(16).ToArray();
            float scoreBest = 0;
            GuidePair? result = null;
            foreach (var first in negatives)
            foreach (var second in positives)
            {
                var size = (second.Offset - first.Offset) / separation;
                if (size is < .55f or > 1.65f) continue;
                var difference = MathF.Abs(first.Angle - second.Angle);
                if (difference > 15 * degrees) continue;
                var balance = MathF.Min(first.Strength, second.Strength) / MathF.Max(first.Strength, second.Strength);
                if (balance < .21f) continue;
                var quality = MathF.Sqrt(first.Strength * second.Strength) *
                    (1 - .24f * MathF.Abs(size - 1)) * (1 - .15f * difference / (15 * degrees));
                if (quality <= scoreBest) continue;
                scoreBest = quality;
                result = new(first, second);
            }
            return result;
        }
    }
}
