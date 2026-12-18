using System.Text.Json.Serialization;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Model;

public enum SceneDepthKind { RangeMask, FocusBlur, Fog, SceneLight }

/// <summary>Control values on the analysis depth scale, near=0 and far=1. Distances are estimated from one image.</summary>
public sealed record SceneDepthControls
{
    internal const float DefaultEdgeSmoothing = .86f;

    public double Near { get; init; } = .30;
    public double Far { get; init; } = .88;
    public double Feather { get; init; } = .10;
    public double EdgeSmoothing { get; init; } = DefaultEdgeSmoothing;
    public double Focus { get; init; } = .30;
    public double FocusRange { get; init; } = .10;
    public double Radius { get; init; } = 22;
    public double FogStart { get; init; } = .30;
    public double Density { get; init; } = 1.45;
    public uint FogColor { get; init; } = 0xffb5c9df;
    public uint? SampledAirColor { get; init; }
    public bool AutoFogColor { get; init; }
    public double FogFalloff { get; init; } = 1;
    public double FogDesaturation { get; init; } = .30;
    public double BlurHighlights { get; init; } = .20;
    public double BlurHighlightThreshold { get; init; } = .75;
    public const int MaxLights = 8;
    public SceneLightControls? Light { get; init; }
    public IReadOnlyList<SceneLightControls> AdditionalLights { get; init; } = [];

    [JsonIgnore] public int LightCount => Light == null ? 0 : 1 + AdditionalLights.Count;
    public SceneLightControls LightAt(int index) => index == 0 ? Light! : AdditionalLights[index - 1];

    public SceneDepthControls WithLight(int index, SceneLightControls light)
    {
        if (index == 0) return Light == light ? this : this with { Light = light };
        if (AdditionalLights[index - 1] == light) return this;
        var lights = AdditionalLights.ToArray();
        lights[index - 1] = light;
        return this with { AdditionalLights = lights };
    }

    internal SceneDepthControls Validated()
    {
        static double Limit(double value, double fallback, double min = 0, double max = 1) =>
            double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
        var min = Limit(Near, .3);
        var lights = (AdditionalLights ?? []).Take(MaxLights - 1).Where(light => light != null)
            .Select(light => light.Validated()).ToArray();
        return this with
        {
            Near = min, Far = Math.Max(min, Limit(Far, .88)), Feather = Limit(Feather, .1),
            EdgeSmoothing = Limit(EdgeSmoothing, DefaultEdgeSmoothing),
            Focus = Limit(Focus, .3), FocusRange = Limit(FocusRange, .1),
            Radius = Limit(Radius, 22, 0, 96), FogStart = Limit(FogStart, .3), Density = Limit(Density, 1.45, 0, 5),
            FogFalloff = Limit(FogFalloff, 1, .3, 3), FogDesaturation = Limit(FogDesaturation, .3),
            BlurHighlights = Limit(BlurHighlights, .2), BlurHighlightThreshold = Limit(BlurHighlightThreshold, .75, .5),
            FogColor = FogColor | 0xff000000, Light = Light?.Validated(),
            AdditionalLights = Light == null || lights.Length == 0 ? [] :
                AdditionalLights != null && lights.SequenceEqual(AdditionalLights) ? AdditionalLights : lights
        };
    }
}

/// <summary>Registration of the map's pixel grid, with the analyzed source and capture geometry.</summary>
public sealed record SceneDepthRegistration(Guid? SourceLayer, int SourceWidth, int SourceHeight,
    int CanvasWidth, int CanvasHeight, int Revision, LayerTransform MapPlacement, float NearMetres, float FarMetres)
{
    [JsonIgnore] public bool IsValid => SourceWidth > 0 && SourceHeight > 0 && CanvasWidth > 0 && CanvasHeight > 0 &&
        float.IsFinite(NearMetres) && float.IsFinite(FarMetres) && NearMetres > 0 && FarMetres > NearMetres;
}

public sealed record SceneDepthEffect(SceneDepthKind Kind, SceneDepthControls Controls, SceneDepthRegistration Registration,
    MoGeMap Map, SKBitmap? Brush = null, LayerTransform? BrushPlacement = null)
{
    [JsonIgnore] internal bool InteractiveLight { get; init; }
    [JsonIgnore] public SceneDepthCoverage? Coverage { get; init; }
    public double SamplingMargin => Kind == SceneDepthKind.FocusBlur ? Math.Clamp(Controls.Radius, 0, 96) + 2 :
        Kind == SceneDepthKind.SceneLight && Controls.Light?.Directional == true &&
        (Controls.Light.SurfaceTexture > 0 || Controls.AdditionalLights.Any(light => light.SurfaceTexture > 0))
        ? 12 * Math.Max(1d, Math.Max(Registration.CanvasWidth, Registration.CanvasHeight) / 960d) : 0;
    public string Label => Kind switch
    {
        SceneDepthKind.RangeMask => "Depth Range Mask",
        SceneDepthKind.FocusBlur => "Focus Blur by Depth",
        SceneDepthKind.SceneLight => "Add Scene Light",
        _ => "Distance Fog"
    };

    public static SceneDepthEffect Capture(SceneDepthKind kind, SceneDepthControls controls, MoGeMap map,
        Guid? source, int sourceWidth, int sourceHeight, int canvasWidth, int canvasHeight, int revision, SKMatrix sourceToDocument)
    {
        var (low, high) = RelativeSceneDepth.DetailOf(map).HasValue ? (1f, 2f) : DepthBounds(map);
        var matrix = SKMatrix.CreateScale((float)sourceWidth / map.Width, (float)sourceHeight / map.Height).PostConcat(sourceToDocument);
        var registration = new SceneDepthRegistration(source, sourceWidth, sourceHeight, canvasWidth, canvasHeight, revision,
            LayerTransform.FromMatrix(matrix, map.Width, map.Height), low, high);
        return new(kind, controls.Validated(), registration, map);
    }

    internal static (float Near, float Far) DepthBounds(MoGeMap map)
    {
        var depths = map.Depth.Where(value => float.IsFinite(value) && value > 0).Order().ToArray();
        if (depths.Length < 4) throw new InvalidDataException("The analysis did not find a usable depth range.");
        var low = depths[depths.Length / 50];
        return (low, Math.Max(depths[depths.Length * 49 / 50], low + .001f));
    }

    public bool MatchesGeometry(Document document)
    {
        if (Registration.CanvasWidth != document.Width || Registration.CanvasHeight != document.Height) return false;
        if (Registration.SourceLayer is not { } id) return true;
        if (document.Find(id) is not { Pixels: { } image } layer || image.Width != Registration.SourceWidth ||
            image.Height != Registration.SourceHeight) return false;
        var matrix = Registration.MapPlacement.Matrix(Map.Width, Map.Height);
        return SKPoint.Distance(matrix.MapPoint(0, 0), layer.Matrix.MapPoint(0, 0)) < .05f &&
            SKPoint.Distance(matrix.MapPoint(Map.Width, 0), layer.Matrix.MapPoint(image.Width, 0)) < .05f &&
            SKPoint.Distance(matrix.MapPoint(0, Map.Height), layer.Matrix.MapPoint(0, image.Height)) < .05f &&
            SKPoint.Distance(matrix.MapPoint(Map.Width, Map.Height), layer.Matrix.MapPoint(image.Width, image.Height)) < .05f;
    }

    public float Sample(SKPoint documentPoint) => Sampler().Depth(documentPoint.X, documentPoint.Y);

    public SceneDepthEffect Paint(SKPoint start, SKPoint end, float radius, bool reveal, float hardness = 1)
    {
        var width = Registration.CanvasWidth;
        var height = Registration.CanvasHeight;
        var scale = Math.Min(1d, 1536d / Math.Max(width, height));
        var brush = Brush == null ? Pixels.NewColor(Math.Max(1, (int)Math.Ceiling(width * scale)), Math.Max(1, (int)Math.Ceiling(height * scale)))
            : Pixels.Clone(Brush);
        var placement = BrushPlacement ?? new LayerTransform { Width = width, Height = height };
        if (!placement.Matrix(brush.Width, brush.Height).TryInvert(out var inverse)) { brush.Dispose(); return this; }
        using (var canvas = new SKCanvas(brush))
        using (var paint = new SKPaint { IsAntialias = true, Color = reveal ? SKColors.White : SKColors.Black,
            StrokeWidth = Math.Max(1, radius * 2), StrokeCap = SKStrokeCap.Round })
        {
            if (Brush == null) canvas.Clear(Kind == SceneDepthKind.SceneLight && Controls.Light?.Directional == true
                ? reveal ? SKColors.Black : SKColors.White : SKColors.Transparent);
            if (hardness >= 1)
            {
                canvas.SetMatrix(inverse);
                if (start == end) canvas.DrawCircle(start, radius, paint);
                else canvas.DrawLine(start, end, paint);
            }
            canvas.Flush();
        }
        if (hardness < 1 && inverse.TryInvert(out var toDocument))
        {
            var area = SKRect.Create(Math.Min(start.X, end.X) - radius, Math.Min(start.Y, end.Y) - radius,
                Math.Abs(end.X - start.X) + radius * 2, Math.Abs(end.Y - start.Y) + radius * 2);
            var bounds = SKRectI.Intersect(SKRectI.Ceiling(inverse.MapRect(area)), brush.Info.Rect);
            if (bounds.IsEmpty) { brush.Dispose(); return this; }
            var delta = end - start;
            var lengthSquared = delta.X * delta.X + delta.Y * delta.Y;
            var inner = radius * Math.Clamp(hardness, 0, 1);
            var color = reveal ? 1f : 0f;
            var pixels = new PixelBuffer(brush);
            for (int y = bounds.Top; y < bounds.Bottom; y++)
            for (int x = bounds.Left; x < bounds.Right; x++)
            {
                var point = toDocument.MapPoint(new SKPoint(x + .5f, y + .5f)) - start;
                var t = lengthSquared == 0 ? 0 : Math.Clamp((point.X * delta.X + point.Y * delta.Y) / lengthSquared, 0, 1);
                var distance = SKPoint.Distance(point, new SKPoint(delta.X * t, delta.Y * t));
                if (distance >= radius) continue;
                var coverage = 1 - SceneDepthSampler.Smooth(inner, radius, distance);
                var previous = pixels.Read(x, y);
                pixels.Write(x, y, new(previous.R * (1 - coverage) + color * coverage,
                    previous.G * (1 - coverage) + color * coverage, previous.B * (1 - coverage) + color * coverage,
                    previous.A * (1 - coverage) + coverage));
            }
            Pixels.Invalidate(brush);
        }
        return this with { Brush = brush, BrushPlacement = placement };
    }

    public SceneDepthEffect ForLight(int index) => index == 0 ? this :
        this with { Brush = Controls.LightAt(index).Mask, BrushPlacement = Controls.LightAt(index).MaskPlacement };

    internal SceneDepthSampler Sampler() => new(this);
}

internal readonly struct SceneDepthSampler
{
    private readonly SceneDepthEffect effect;
    private readonly SKMatrix toMap;
    private readonly SKMatrix toCoverage;
    public bool HasCoverage { get; }
    private readonly SKMatrix toBrush;
    private readonly PixelBuffer brush;
    private readonly bool mapValid, brushValid;

    public SceneDepthSampler(SceneDepthEffect effect)
    {
        this.effect = effect;
        var placementMatrix = effect.Registration.MapPlacement.Matrix(effect.Map.Width, effect.Map.Height);
        mapValid = placementMatrix.TryInvert(out toMap);
        HasCoverage = false;
        toCoverage = default;
        if (effect.Coverage is { } coverage)
            HasCoverage = SKMatrix.CreateScale((float)effect.Map.Width / coverage.Width, (float)effect.Map.Height / coverage.Height)
                .PostConcat(placementMatrix).TryInvert(out toCoverage);
        brush = default;
        toBrush = default;
        brushValid = false;
        if (effect.Brush is { } image && effect.BrushPlacement is { } placement &&
            placement.Matrix(image.Width, image.Height).TryInvert(out toBrush))
        {
            brush = new PixelBuffer(image);
            brushValid = true;
        }
    }

    public SceneDepthCoverage.EffectSample EvaluateCoverage(float x, float y, Func<float, float> response, bool interpolate,
        bool splitColor, (float Upper, float Lower)? skyFog = null)
    {
        var pixel = toCoverage.MapPoint(x, y);
        var coverage = effect.Coverage!;
        float? skyOpacity = null;
        if (skyFog is { } haze)
        {
            // Keep the gradient registered to the source, independently of zoom and canvas placement.
            var height = Smooth(0, .58f, pixel.Y / coverage.Height);
            skyOpacity = haze.Upper + (haze.Lower - haze.Upper) * height;
        }
        return coverage.Evaluate(pixel.X, pixel.Y, response, (float)effect.Controls.EdgeSmoothing, interpolate, splitColor, skyOpacity);
    }

    public float RangeGesture(float x, float y, float offset, float[] response)
    {
        var coverage = effect.Coverage!;
        var smoothing = (float)effect.Controls.EdgeSmoothing;
        return .25f * (Read(x - offset, y - offset, coverage, toCoverage, response, smoothing) +
            Read(x + offset, y - offset, coverage, toCoverage, response, smoothing) +
            Read(x - offset, y + offset, coverage, toCoverage, response, smoothing) +
            Read(x + offset, y + offset, coverage, toCoverage, response, smoothing));

        static float Read(float x, float y, SceneDepthCoverage coverage, SKMatrix transform, float[] response, float smoothing)
        {
            var p = transform.MapPoint(x, y);
            return coverage.RangeAt(p.X, p.Y, response, smoothing);
        }
    }

    public SceneDepthCoverage.Sample Layers(float x, float y)
    {
        if (HasCoverage && effect.Coverage is { } coverage)
        {
            var p = toCoverage.MapPoint(x, y);
            return coverage.At(p.X, p.Y);
        }
        var d = Depth(x, y);
        return new(d, d, 1);
    }

    public float Depth(float x, float y)
    {
        if (HasCoverage)
        {
            var dominant = Layers(x, y).Dominant;
            return effect.Kind == SceneDepthKind.FocusBlur && float.IsPositiveInfinity(dominant) ? 1 : dominant;
        }
        if (!mapValid) return float.NaN;
        var pixel = toMap.MapPoint(x, y);
        var map = effect.Map;
        if (pixel.X < 0 || pixel.Y < 0 || pixel.X >= map.Width || pixel.Y >= map.Height) return float.NaN;
        var px = pixel.X - .5f; var py = pixel.Y - .5f;
        if (RelativeSceneDepth.DetailOf(map).HasValue)
            return Math.Clamp(RelativeSceneDepth.Bilinear(map.Depth, map.Width, map.Height, px, py) - 1, 0, 1);
        var left = Math.Clamp((int)MathF.Floor(px), 0, map.Width - 1);
        var top = Math.Clamp((int)MathF.Floor(py), 0, map.Height - 1);
        var right = Math.Min(left + 1, map.Width - 1);
        var bottom = Math.Min(top + 1, map.Height - 1);
        var source = map.Depth[(int)pixel.Y * map.Width + (int)pixel.X];
        if (float.IsPositiveInfinity(source) && effect.Kind == SceneDepthKind.FocusBlur) return 1;
        if (source <= 0 || !float.IsFinite(source)) return float.NaN;
        var a = map.Depth[top * map.Width + left];
        var b = map.Depth[top * map.Width + right];
        var c = map.Depth[bottom * map.Width + left];
        var d = map.Depth[bottom * map.Width + right];
        // Keep discontinuities sharp rather than interpolating a fictitious depth across a silhouette.
        var span = effect.Registration.FarMetres - effect.Registration.NearMetres;
        if (Math.Min(Math.Min(a, b), Math.Min(c, d)) > 0 &&
            Math.Max(Math.Max(a, b), Math.Max(c, d)) - Math.Min(Math.Min(a, b), Math.Min(c, d)) < .11f * span)
        {
            var dx = Math.Clamp(px - left, 0, 1);
            var dy = Math.Clamp(py - top, 0, 1);
            source = (a + (b - a) * dx) * (1 - dy) + (c + (d - c) * dx) * dy;
        }
        return Math.Clamp((source - effect.Registration.NearMetres) / span, 0, 1);
    }

    public SKPoint MapPoint(SKPoint documentPoint) => mapValid ? toMap.MapPoint(documentPoint) : new(float.NaN, float.NaN);

    public (float Depth, System.Numerics.Vector3 Normal) Surface(SKPoint pixel)
    {
        var map = effect.Map;
        if (!mapValid || !float.IsFinite(pixel.X) || !float.IsFinite(pixel.Y) ||
            pixel.X < 0 || pixel.Y < 0 || pixel.X >= map.Width || pixel.Y >= map.Height) return default;
        var index = (int)pixel.Y * map.Width + (int)pixel.X;
        return (map.Depth[index], new(map.Normal[index * 3], map.Normal[index * 3 + 1], map.Normal[index * 3 + 2]));
    }

    public float WithBrush(float x, float y, float value)
    {
        if (!brushValid) return value;
        var point = toBrush.MapPoint(x, y);
        if (point.X < 0 || point.Y < 0 || point.X >= brush.Width || point.Y >= brush.Height) return value;
        var v = brush.Read((int)point.X, (int)point.Y);
        return value * (1 - v.A) + v.R;
    }

    public static float Smooth(float min, float max, float value)
    {
        if (max <= min) return value >= max ? 1 : 0;
        var t = Math.Clamp((value - min) / (max - min), 0, 1);
        return t * t * (3 - 2 * t);
    }

    public static float Range(float d, SceneDepthControls controls)
    {
        if (!float.IsFinite(d)) return 0;
        var lo = (float)controls.Near;
        var hi = (float)controls.Far;
        var f = (float)controls.Feather;
        if (f <= 0) return d >= lo && d <= hi ? 1 : 0;
        return (lo <= 0 ? 1 : Smooth(lo - f, lo, d)) * (hi >= 1 ? 1 : 1 - Smooth(hi, hi + f, d));
    }
}
