using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Composa.Model;

/// <summary>Stable value equality matters for both the renderer cache and style overrides.</summary>
public sealed class EffectStack : IEquatable<EffectStack>
{
    public ImmutableArray<LayerEffects> Items { get; }

    public EffectStack(ImmutableArray<LayerEffects> items)
    {
        if (items.IsDefaultOrEmpty || items.Length > LayerEffects.MaxInstances ||
            items.Any(item => item == null || item.Stack != null || item.Kinds.Count() != 1))
            throw new InvalidDataException("Invalid layer effect stack.");
        Items = items;
    }

    public bool Equals(EffectStack? other) => other != null && (Items == other.Items || Items.SequenceEqual(other.Items));
    public override bool Equals(object? obj) => obj is EffectStack other && Equals(other);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var item in Items) hash.Add(item);
        return hash.ToHashCode();
    }
}

public sealed partial record LayerEffects
{
    // Flat legacy records still use the fast single-pass path. A custom stack stores
    // singleton payloads in panel order (top first). First instances are projected into
    // the legacy fields so existing presence checks and scripting queries keep working.
    public const int MaxInstances = 64;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EffectStack? Stack { get; init; }

    private static readonly LayerEffectKind[] PanelOrder =
    [
        LayerEffectKind.Stroke, LayerEffectKind.InnerShadow, LayerEffectKind.InnerGlow,
        LayerEffectKind.ColorOverlay, LayerEffectKind.GradientOverlay, LayerEffectKind.OuterGlow, LayerEffectKind.DropShadow
    ];

    [JsonIgnore] public int Count => Stack?.Items.Length ?? Kinds.Count();
    [JsonIgnore] public ImmutableArray<LayerEffects> Entries => Stack?.Items ??
        [.. PanelOrder.Where(Contains).Select(kind => Empty.WithFrom(kind, this))];

    public static LayerEffects FromEntries(IEnumerable<LayerEffects> entries)
    {
        var items = entries.Where(item => !item.IsEmpty).ToImmutableArray();
        if (items.Length == 0) return Empty;
        if (items.Length == 1) return items[0];
        var stack = new EffectStack(items);
        var projection = Empty;
        foreach (var item in items.Reverse()) projection = projection.WithFrom(item.Kinds.Single(), item);
        return projection with { Stack = stack };
    }

    public LayerEffects MapEntries(Func<LayerEffects, LayerEffects> map) =>
        Stack == null ? map(this) : FromEntries(Stack.Items.Select(map));

    public LayerEffects? Instance(LayerEffectKind kind, int index)
    {
        if (index < 0) return Contains(kind) ? Empty.WithFrom(kind, this) : null;
        var entries = Entries;
        return index < entries.Length && entries[index].Contains(kind) ? entries[index] : null;
    }

    public int IndexOf(LayerEffectKind kind, int index = -1)
    {
        var entries = Entries;
        if (index >= 0) return index < entries.Length && entries[index].Contains(kind) ? index : -1;
        for (var i = 0; i < entries.Length; i++)
            if (entries[i].Contains(kind)) return i;
        return -1;
    }

    private LayerEffects ReplaceOrInsertFirst(LayerEffectKind kind, LayerEffects source)
    {
        if (!source.Contains(kind)) return RemoveInstance(kind, -1);
        return Contains(kind) ? ReplaceInstance(kind, -1, source) : InsertInstance(Empty.WithFrom(kind, source));
    }

    public LayerEffects ReplaceInstance(LayerEffectKind kind, int index, LayerEffects value)
    {
        if (Stack == null) return WithFrom(kind, value);
        index = IndexOf(kind, index);
        return index < 0 ? this : FromEntries(Stack.Items.SetItem(index, Empty.WithFrom(kind, value)));
    }

    public LayerEffects InsertInstance(LayerEffects value, int at = 0)
    {
        if (Count >= MaxInstances) throw new InvalidOperationException("This layer already has 64 effects.");
        var kind = value.Kinds.Single();
        return Stack == null && !Contains(kind) ? WithFrom(kind, value) : FromEntries(Entries.Insert(at, value));
    }

    public LayerEffects RemoveInstance(LayerEffectKind kind, int index)
    {
        if (Stack == null) return Without(kind);
        index = IndexOf(kind, index);
        return index < 0 ? this : FromEntries(Stack.Items.RemoveAt(index));
    }

    public string NumberSuffix(LayerEffectKind kind, int index)
    {
        if (Stack == null || Stack.Items.Count(item => item.Contains(kind)) < 2) return "";
        return " " + Stack.Items.Take(index + 1).Count(item => item.Contains(kind));
    }
}
