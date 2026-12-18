namespace Composa.Painting;

public sealed record BrushPreset(string Name, BrushSettings Settings);

public static class BrushPresets
{
    public static IReadOnlyList<BrushPreset> All { get; } = [
        new("Soft", BrushSettings.PaintDefaults with { Hardness = 0 }),
        new("Hard", BrushSettings.PaintDefaults with { Hardness = 1 })
    ];
}
