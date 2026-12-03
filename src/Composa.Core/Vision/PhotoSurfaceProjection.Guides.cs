using System.Numerics;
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

    // A repeated textile pattern need not project to two rectangular borders.
    // Measure the direction of a material stripe crossing the anchor and require
    // sustained contrast on both sides of it. Suppress fine weave by area sampling.
    private float? MaterialHeading(byte[] rgb, SKPoint center, float expected, float width)
    {
        var area = map.Width * map.Height;
        var reach = Math.Clamp(width * .85f, 16, 96);
        Vector3 Sample(SKPoint p)
        {
            var x = (int)p.X; var y = (int)p.Y;
            if (x < 2 || y < 2 || x >= map.Width - 2 || y >= map.Height - 2) return default;
            var sum = Vector3.Zero;
            for (var j = -2; j <= 2; j += 2)
                for (var i = -2; i <= 2; i += 2)
                {
                    var k = 8 + (y + j) * map.Width + x + i;
                    sum += new Vector3(rgb[k], rgb[k + area], rgb[k + 2 * area]);
                }
            return sum / 9;
        }
        float best = 0; float heading = expected;
        for (var deg = -35; deg <= 35; deg++)
        {
            var angle = expected + deg * MathF.PI / 180;
            var d = new SKPoint(MathF.Cos(angle), MathF.Sin(angle));
            var n = new SKPoint(-d.Y, d.X);
            float left = 0, right = 0;
            for (var j = -24; j <= 24; j++)
            {
                var p = center + new SKPoint(d.X * j * reach / 24, d.Y * j * reach / 24);
                var off = new SKPoint(n.X * 3, n.Y * 3);
                var contrast = Math.Min(120, Vector3.Distance(Sample(p + off), Sample(p - off)));
                if (j < 0) left += contrast; else if (j > 0) right += contrast;
            }
            var score = Math.Min(left, right) / 24;
            if (score > best) { best = score; heading = angle; }
        }
        return best >= 32 ? heading : null;
    }

    // A Sobel gradient supplies colour-edge candidates. Paired, extended borders
    // on both families are needed to correct the geometric axes. A lone printed
    // stroke or specular streak cannot rotate the artwork.
    private GuideAxes? GuideFrame(byte[] rgb, SKPoint center, float horizontal, float vertical, float w, float h)
    {
        var size = map.Width * map.Height;
        if (rgb.Length != 8 + size * 3) return null;
        var reach = MathF.Sqrt(w * w + h * h) * 1.65f;
        if (!Measure(center, out var origin, out var normal)) return null;
        var component = new bool[size];
        var seed = (int)center.Y * map.Width + (int)center.X;
        var queue = new Queue<int>();
        component[seed] = true;
        queue.Enqueue(seed);
        while (queue.TryDequeue(out var index))
        {
            var x = index % map.Width;
            var y = index / map.Width;
            Visit(x - 1, y); Visit(x + 1, y); Visit(x, y - 1); Visit(x, y + 1);
        }
        void Visit(int x, int y)
        {
            if ((uint)x >= map.Width || (uint)y >= map.Height ||
                Math.Abs(x - center.X) > reach + 4 || Math.Abs(y - center.Y) > reach + 4) return;
            var i = y * map.Width + x;
            if (component[i] || map.Depth[i] <= 0 || Vector3.Dot(Normal(i), normal) < .92f ||
                Math.Abs(Vector3.Dot(Ray(new SKPoint(x + .5f, y + .5f)) * map.Depth[i] - origin, normal)) > .025f * origin.Z) return;
            component[i] = true;
            queue.Enqueue(i);
        }
        Vector3 Lift(float angle)
        {
            var ray = Ray(center);
            var d = new Vector3(MathF.Cos(angle), MathF.Sin(angle), 0);
            return Normalize(d - ray * (Vector3.Dot(d, normal) / Vector3.Dot(ray, normal)));
        }
        var events = new List<(float X, float Y, float Angle, float Strength)>();
        for (var y = Math.Max(1, (int)(center.Y - reach)); y < Math.Min(map.Height - 1, center.Y + reach); y++)
            for (var x = Math.Max(1, (int)(center.X - reach)); x < Math.Min(map.Width - 1, center.X + reach); x++)
            {
                var at = y * map.Width + x;
                if (!component[at] && !component[at - 1] && !component[at + 1] && !component[at - map.Width] && !component[at + map.Width]) continue;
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
        GuideAxes? axes = null;
        float best = 0;
        foreach (var a in across)
            foreach (var b in along)
            {
                var skew = Math.Abs(Vector3.Dot(Lift(a.Pair.Angle), Lift(b.Pair.Angle)));
                if (skew >= .08f) continue;
                var strength = MathF.Sqrt(a.Score * b.Score) / (1 + .5f * skew);
                if (strength <= best) continue;
                best = strength;
                axes = new(a.Pair, b.Pair);
            }
        return axes;

        List<(GuidePair Pair, float Score)> Detect(float expected, float length, float separation)
        {
            const float degrees = MathF.PI / 180;
            const int angleRadius = 35;
            var offsets = Math.Max(8, (int)MathF.Ceiling(reach * .58f));
            var stride = offsets * 2 + 1;
            var bins = 2 * angleRadius + 1;
            var votes = new float[bins * stride];
            var occupied = new ulong[votes.Length];
            var low = Enumerable.Repeat(float.PositiveInfinity, votes.Length).ToArray();
            var high = Enumerable.Repeat(float.NegativeInfinity, votes.Length).ToArray();
            for (var bin = 0; bin < bins; bin++)
            {
                var angle = expected + (bin - angleRadius) * degrees;
                var dx = MathF.Cos(angle);
                var dy = MathF.Sin(angle);
                foreach (var sample in events)
                {
                    if (MathF.Abs(MathF.Sin(sample.Angle - angle)) > .26f) continue;
                    var along = sample.X * dx + sample.Y * dy;
                    if (MathF.Abs(along) >= reach) continue;
                    var offset = (int)MathF.Round((-sample.X * dy + sample.Y * dx) * .58f) + offsets;
                    if ((uint)offset >= stride) continue;
                    var index = bin * stride + offset;
                    votes[index] += Math.Min(260, sample.Strength);
                    occupied[index] |= 1UL << (int)((along / reach + 1) * 31.5f);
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
                    if (span < length * .35f || low[index] > length * .3f || high[index] < -length * .3f) continue;
                    var offset = (at - offsets) / .58f;
                    if (MathF.Abs(offset) < separation * .12f || MathF.Abs(offset) > reach) continue;
                    var binsUsed = occupied[index];
                    var continuous = 0;
                    for (var bits = binsUsed; bits != 0; bits &= bits << 1) continuous++;
                    var support = continuous * reach / 31.5f;
                    if (support < length * .24f) continue;
                    var score = (votes[index] + .26f * (votes[index - 1] + votes[index + 1])) *
                        support * MathF.Sqrt(BitOperations.PopCount(binsUsed));
                    candidates.Add(new(expected + (bin - angleRadius) * degrees, offset, score));
                }

            var negatives = candidates.Where(c => c.Offset < 0).OrderByDescending(c => c.Strength).Take(48).ToArray();
            var positives = candidates.Where(c => c.Offset > 0).OrderByDescending(c => c.Strength).Take(48).ToArray();
            var result = new List<(GuidePair Pair, float Score)>();
            foreach (var first in negatives)
                foreach (var second in positives)
                {
                    var size = (second.Offset - first.Offset) / separation;
                    if (size is < .35f or > 3.5f) continue;
                    var difference = MathF.Abs(first.Angle - second.Angle);
                    if (difference > 15 * degrees) continue;
                    var balance = MathF.Min(first.Strength, second.Strength) / MathF.Max(first.Strength, second.Strength);
                    if (balance < .21f) continue;
                    var quality = MathF.Sqrt(first.Strength * second.Strength) *
                        (1 + .05f * Math.Min(size, 2)) * (1 - .15f * difference / (15 * degrees));
                    result.Add((new(first, second), quality));
                }
            return result.OrderByDescending(c => c.Score).Take(64).ToList();
        }
    }
}
