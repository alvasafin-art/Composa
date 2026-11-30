using System.Text.Json.Serialization;
using Composa.Editing;
using SkiaSharp;

namespace Composa.Model;

public sealed record ShadowControls(float Strength, float Softness, uint Color)
{
    public ShadowControls Validated() => new(Limit(Strength, .4f, 0, 1), Limit(Softness, 8, .25f, 256), Color | 0xff000000u);

    internal static float Limit(float value, float fallback, float minimum, float maximum) =>
        float.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : fallback;
}

public enum ShadowReceiver
{
    Face,
    Continuous
}

/// <summary>Projective receiver and editable manual lighting in document pixels.</summary>
public sealed record GeometryHarmonizeSettings(Guid Receiver, MockupQuad Plane, SKPoint First, SKPoint Second,
    SKPoint Light, float Length, ShadowControls Contact, ShadowControls Cast)
{
    public ShadowReceiver Coverage { get; init; } = ShadowReceiver.Face;

    [JsonIgnore] public SKPoint Anchor => Scale(First + Second, .5f);

    [JsonIgnore] public SKPoint End
    {
        get
        {
            if (!Plane.IsValid || !Plane.Matrix.TryInvert(out var inverse)) return Anchor;
            var start = inverse.MapPoint(Anchor);
            var from = inverse.MapPoint(Light);
            var direction = start - from;
            var magnitude = direction.Length;
            if (!float.IsFinite(magnitude) || magnitude < .001f) direction = new SKPoint(1, 0);
            else direction = Scale(direction, 1 / magnitude);
            return Plane.Matrix.MapPoint(start + Scale(direction, Length));
        }
    }

    public GeometryHarmonizeSettings WithEnd(SKPoint position)
    {
        if (!Plane.Matrix.TryInvert(out var inverse)) return this;
        var start = inverse.MapPoint(Anchor);
        var vector = inverse.MapPoint(position) - start;
        if (!float.IsFinite(vector.Length) || vector.Length < .001f) return this;
        var light = Plane.Matrix.MapPoint(start - Scale(vector, .32f / vector.Length));
        return this with { Light = light, Length = ShadowControls.Limit(vector.Length, Length, .015f, 2) };
    }

    public bool IsValid => Receiver != Guid.Empty && Plane.IsValid
        && Valid(First) && Valid(Second) && Valid(Light) && Contact != null && Cast != null;

    public GeometryHarmonizeSettings Validated() => this with
    {
        Length = ShadowControls.Limit(Length, .32f, .015f, 2),
        Coverage = Coverage == ShadowReceiver.Continuous ? ShadowReceiver.Continuous : ShadowReceiver.Face,
        Contact = Contact.Validated(),
        Cast = Cast.Validated()
    };

    internal static SKPoint Scale(SKPoint p, float s) => new(p.X * s, p.Y * s);

    private static bool Valid(SKPoint p) => float.IsFinite(p.X) && float.IsFinite(p.Y);
}
