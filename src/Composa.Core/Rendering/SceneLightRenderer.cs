using System.Numerics;
using System.Runtime.CompilerServices;
using Composa.ColorManagement;
using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

internal static class SceneLightRenderer
{
    private static readonly ConditionalWeakTable<SceneDepthEffect, Lazy<(SceneLightControls Light, LightField Field)[]>> Fields = new();
    private static readonly ConditionalWeakTable<RgbProfile, TransferTables> Transfers = new();

    internal static void Prepare(SceneDepthEffect effect)
    {
        if (effect.Controls.LightCount != 0 && effect.Controls.Light?.Directional != true) _ = GetFields(effect);
    }

    private static (SceneLightControls Light, LightField Field)[] GetFields(SceneDepthEffect effect) =>
        Fields.GetValue(effect, item => new(() => Enumerable.Range(0, item.Controls.LightCount)
            .Select(item.Controls.LightAt).Where(light => light.Intensity > .001f)
            .Select(light => (light, new LightField(item, light))).ToArray())).Value;

    internal static void Apply(SceneDepthEffect effect, SKBitmap source, SKBitmap destination,
        double originX, double originY, double step, bool parallel)
    {
        if (effect.Controls.Light is { Directional: true } light)
        {
            ApplyDirectional(effect, light, source, destination, originX, originY, step, parallel);
            return;
        }
        var fields = GetFields(effect);
        if (fields.Length == 0) return;
        var profile = Pixels.ProfileOf(source);
        var transfer = Transfers.GetValue(profile, space => new(space.Transfer));
        using var converter = new RgbColorConverter(RgbProfile.Srgb, profile);
        var lamps = fields.Select(item =>
        {
            var color = new SKColor(converter.Convert(item.Light.Color));
            return (item.Field, Tint: new Vector3(transfer.Decode(color.Red / 255f, 0),
                transfer.Decode(color.Green / 255f, 1), transfer.Decode(color.Blue / 255f, 2)));
        }).ToArray();
        var input = new PixelBuffer(source);
        var output = new PixelBuffer(destination);
        var startX = (float)(originX + step * .5);
        var startY = (float)(originY + step * .5);
        var stride = (float)step;
        if (parallel && input.Height >= 32) Parallel.For(0, input.Height, Row);
        else for (var y = 0; y < input.Height; y++) Row(y);

        void Row(int y)
        {
            var docY = startY + y * stride;
            for (var x = 0; x < input.Width; x++)
            {
                var diffuse = Vector3.Zero;
                var scattering = Vector3.Zero;
                foreach (var (field, tint) in lamps)
                {
                    var sample = field.Evaluate(startX + x * stride, docY);
                    diffuse += tint * sample.X;
                    scattering += tint * sample.Y;
                }
                if (diffuse.LengthSquared() + scattering.LengthSquared() < 1e-10f) continue;
                var value = input.Read(x, y);
                if (value.A <= 0) continue;
                var original = value.Straight;
                output.Write(x, y, new PixelValue(Channel(original.R, 0, diffuse.X, scattering.X),
                    Channel(original.G, 1, diffuse.Y, scattering.Y), Channel(original.B, 2, diffuse.Z, scattering.Z), value.A).Premultiplied);
            }
        }

        float Channel(float encoded, int index, float gain, float rays)
        {
            var linear = transfer.Decode(encoded, index);
            // Bound diffuse gain in highlights; add beam scattering before converting back to working RGB.
            var lit = Math.Min(1, linear + gain * linear * (1 - linear));
            lit += Math.Min(1, rays) * (1 - lit);
            return transfer.Encode(lit, index);
        }
    }

    private static void ApplyDirectional(SceneDepthEffect effect, SceneLightControls light, SKBitmap source,
        SKBitmap destination, double originX, double originY, double step, bool parallel)
    {
        if (light.Intensity <= 0) return;
        var xy = new Vector2(light.Direction.X, light.Direction.Y);
        var direction = new Vector3(xy, -MathF.Sqrt(Math.Max(0, 1 - xy.LengthSquared())));
        var exponent = 1 + 35 * MathF.Pow(light.Concentration, 1.7f);
        using var converter = new RgbColorConverter(RgbProfile.Srgb, Pixels.ProfileOf(source));
        var color = new SKColor(converter.Convert(light.Color));
        var tint = new Vector3(color.Red / 255f, color.Green / 255f, color.Blue / 255f) * light.Intensity;
        var sampler = effect.Sampler();
        var input = new PixelBuffer(source);
        var output = new PixelBuffer(destination);
        var map = effect.Map;
        var textureRadius = Math.Max(1, (int)Math.Round(3 / step));
        if (parallel && input.Height >= 32) Parallel.For(0, input.Height, Row);
        else for (var y = 0; y < input.Height; y++) Row(y);

        void Row(int y)
        {
            var docY = (float)(originY + (y + .5) * step);
            for (var x = 0; x < input.Width; x++)
            {
                var original = input.Read(x, y);
                if (original.A <= 0) continue;
                var docX = (float)(originX + (x + .5) * step);
                var mapPoint = sampler.MapPoint(new SKPoint(docX, docY));
                if (!(mapPoint.X >= 0 && mapPoint.X < map.Width && mapPoint.Y >= 0 && mapPoint.Y < map.Height)) continue;
                var normal = NormalAt(mapPoint);
                var length = normal.Length();
                if (length < .35f) continue;
                var reach = MathF.Pow(Math.Max(Vector3.Dot(normal / length, direction), 0), exponent);
                if (effect.Brush != null) reach *= sampler.WithBrush(docX, docY, 0);
                if (reach <= 0) continue;
                var value = original.Straight;
                if (light.SurfaceTexture > 0)
                {
                    var center = Luma(x, y);
                    var nearby = (Luma(x - textureRadius, y) + Luma(x + textureRadius, y) +
                        Luma(x, y - textureRadius) + Luma(x, y + textureRadius)) * .25f;
                    var detail = Math.Clamp(MathF.Log((center + .05f) / (nearby + .05f)), -1, 1);
                    reach *= MathF.Exp(light.SurfaceTexture * detail);
                }
                var rgb = new Vector3(value.R, value.G, value.B);
                var curve = new Vector3(SoftLight(rgb.X), SoftLight(rgb.Y), SoftLight(rgb.Z));
                var lit = Vector3.Clamp(rgb + (curve - rgb) * tint * reach, Vector3.Zero, Vector3.One);
                output.Write(x, y, new PixelValue(lit.X, lit.Y, lit.Z, value.A).Premultiplied);
            }
        }

        float Luma(int x, int y)
        {
            var p = input.Read(Math.Clamp(x, 0, input.Width - 1), Math.Clamp(y, 0, input.Height - 1)).Straight;
            return p.R * .2126f + p.G * .7152f + p.B * .0722f;
        }

        Vector3 NormalAt(SKPoint point)
        {
            var x = Math.Clamp(point.X - .5f, 0, map.Width - 1);
            var y = Math.Clamp(point.Y - .5f, 0, map.Height - 1);
            var x0 = (int)x;
            var y0 = (int)y;
            var x1 = Math.Min(x0 + 1, map.Width - 1);
            var y1 = Math.Min(y0 + 1, map.Height - 1);
            return Vector3.Lerp(Vector3.Lerp(Normal(x0, y0), Normal(x1, y0), x - x0),
                Vector3.Lerp(Normal(x0, y1), Normal(x1, y1), x - x0), y - y0);
        }

        Vector3 Normal(int x, int y)
        {
            var i = (y * map.Width + x) * 3;
            return new(map.Normal[i], map.Normal[i + 1], map.Normal[i + 2]);
        }

        static float SoftLight(float value) => value < .25f
            ? ((16 * value - 12) * value + 4) * value : MathF.Sqrt(value);
    }

    private sealed class TransferTables
    {
        private const int Size = 8192;
        private readonly float[][] decode = new float[3][];
        private readonly float[][] encode = new float[3][];

        public TransferTables(RgbTransfer transfer)
        {
            for (var c = 0; c < 3; c++)
            {
                decode[c] = new float[Size + 1];
                encode[c] = new float[Size + 1];
                for (var i = 0; i <= Size; i++)
                {
                    var value = i / (double)Size;
                    decode[c][i] = (float)transfer.Decode(value, c);
                    encode[c][i] = (float)transfer.Encode(value, c);
                }
            }
        }

        public float Decode(float value, int channel) => Interpolate(decode[channel], value);
        public float Encode(float value, int channel) => Interpolate(encode[channel], value);

        private static float Interpolate(float[] samples, float value)
        {
            var offset = Math.Clamp(value, 0, 1) * Size;
            var left = Math.Min((int)offset, Size - 1);
            return samples[left] + (samples[left + 1] - samples[left]) * (offset - left);
        }
    }

    /// <summary>The light transport is cached on its sampled field; document pixels are read at native resolution.</summary>
    private sealed class LightField
    {
        private readonly int cols, rows;
        private readonly float sx, sy;
        private readonly Vector2[] field;

        public LightField(SceneDepthEffect effect, SceneLightControls light)
        {
            var docWidth = effect.Registration.CanvasWidth;
            var docHeight = effect.Registration.CanvasHeight;
            var longest = effect.InteractiveLight ? 172 : 560;
            var scale = Math.Min(1f, longest / (float)Math.Max(docWidth, docHeight));
            cols = Math.Max(2, (int)MathF.Ceiling(docWidth * scale) + 1);
            rows = Math.Max(2, (int)MathF.Ceiling(docHeight * scale) + 1);
            sx = (cols - 1f) / docWidth;
            sy = (rows - 1f) / docHeight;
            field = new Vector2[cols * rows];

            var sampler = effect.Sampler();
            var position = new SKPoint(light.Position.X * docWidth, light.Position.Y * docHeight);
            var aim = new Vector2(light.Aim.X * docWidth - position.X, light.Aim.Y * docHeight - position.Y);
            aim = aim.LengthSquared() > 1 ? Vector2.Normalize(aim) : Vector2.Zero;
            var map = effect.Map;
            var depthSpan = effect.Registration.FarMetres - effect.Registration.NearMetres;
            var lampDepth = Math.Max(.03f, effect.Registration.NearMetres + depthSpan * light.Depth);
            var lampPixel = sampler.MapPoint(position);
            var lamp = CameraPoint(lampPixel, lampDepth);
            var radiusPx = MathF.Sqrt((float)docWidth * docWidth + (float)docHeight * docHeight) * light.Area;
            var distanceRef = Math.Max(.04f, .34f * effect.Registration.NearMetres + depthSpan * (.12f + .45f * light.Area));
            var blockers = light.Rays > .001f && effect.Brush != null ? new BeamOcclusion(sampler, position, radiusPx, scale, effect.InteractiveLight ? 224 : 512) : null;
            var spread = .21f + light.Softness * .30f;
            var core = MathF.Cos(spread);
            var edge = MathF.Cos(spread + .04f + light.Softness * .18f);

            Parallel.For(0, rows, y =>
            {
                for (var x = 0; x < cols; x++)
                {
                    var doc = new SKPoint(x / sx, y / sy);
                    var dr = new Vector2(doc.X - position.X, doc.Y - position.Y);
                    var radius = dr.Length();
                    if (radius >= radiusPx) continue;
                    var area = 1 - SceneDepthSampler.Smooth(radiusPx * (1 - .72f * light.Softness), radiusPx, radius);
                    var coord = sampler.MapPoint(doc);
                    var sample = sampler.Surface(coord);
                    var gain = 0f;
                    if (float.IsFinite(sample.Depth) && sample.Depth > 0 && float.IsFinite(sample.Normal.LengthSquared()) &&
                        sample.Normal.LengthSquared() > .16f)
                    {
                        var fromPoint = lamp - CameraPoint(coord, sample.Depth);
                        var distance = Math.Max(.001f, fromPoint.Length());
                        var cosine = Vector3.Dot(Vector3.Normalize(sample.Normal), fromPoint / distance);
                        var softness = light.Softness * .18f;
                        var diffuse = Math.Max(0, (cosine + softness) / (1 + softness));
                        var falloff = 1 / (1 + distance * distance / (distanceRef * distanceRef));
                        gain = 1 - MathF.Exp(-light.Intensity * diffuse * falloff * area * 2);
                    }
                    var ray = 0f;
                    if (light.Rays > .001f && aim != Vector2.Zero && radius > 0)
                    {
                        var unit = dr / radius;
                        var angleWeight = SceneDepthSampler.Smooth(edge, core, Vector2.Dot(unit, aim));
                        if (angleWeight > 0)
                        {
                            var visible = blockers?.Visible(dr, radius) ?? 1;
                            var launch = SceneDepthSampler.Smooth(0, radiusPx * .025f, radius);
                            var distanceFade = 1 - SceneDepthSampler.Smooth(.05f * radiusPx, radiusPx, radius);
                            ray = light.Rays * Math.Min(.5f, light.Intensity * .22f) * angleWeight * launch * distanceFade * visible;
                        }
                    }
                    field[y * cols + x] = new(gain, ray);
                }
            });

            Vector3 CameraPoint(SKPoint at, float z) =>
                new((at.X - map.Width * .5f) * z / map.Focal, (at.Y - map.Height * .5f) * z / map.Focal, z);
        }

        public Vector2 Evaluate(float x, float y)
        {
            var u = Math.Clamp(x * sx, 0, cols - 1f);
            var v = Math.Clamp(y * sy, 0, rows - 1f);
            var left = Math.Min((int)u, cols - 2);
            var top = Math.Min((int)v, rows - 2);
            var i = top * cols + left;
            return Vector2.Lerp(Vector2.Lerp(field[i], field[i + 1], u - left),
                Vector2.Lerp(field[i + cols], field[i + cols + 1], u - left), v - top);
        }
    }

    private sealed class BeamOcclusion
    {
        private readonly int directions;
        private readonly int length;
        private readonly float radialScale;
        private readonly float[] shadow;

        public BeamOcclusion(SceneDepthSampler sampler, SKPoint source, float distance, float resolution, int directions)
        {
            this.directions = directions;
            length = Math.Clamp((int)Math.Ceiling(distance * resolution * 1.5f), 16, 1024);
            radialScale = (length - 1f) / distance;
            shadow = new float[directions * length];
            Parallel.For(0, directions, angle =>
            {
                var theta = angle * (MathF.Tau / directions);
                var dx = MathF.Cos(theta) / radialScale;
                var dy = MathF.Sin(theta) / radialScale;
                var blocked = 0f;
                for (var i = 1; i < length; i++)
                {
                    blocked = Math.Max(blocked, sampler.WithBrush(source.X + dx * i, source.Y + dy * i, 0));
                    shadow[angle * length + i] = blocked;
                }
            });
        }

        public float Visible(Vector2 offset, float distance)
        {
            var angle = MathF.Atan2(offset.Y, offset.X) * (directions / MathF.Tau) + directions;
            var i = (int)angle;
            var range = Math.Min((int)(distance * radialScale), length - 1);
            var a = shadow[(i % directions) * length + range];
            var b = shadow[((i + 1) % directions) * length + range];
            return 1 - a - (b - a) * (angle - i);
        }
    }
}
