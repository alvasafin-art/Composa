using Composa.Model;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    public static bool SupportsStyle(Layer layer, LayerStyleKind kind) => kind switch
    {
        LayerStyleKind.Text => layer.Text != null,
        LayerStyleKind.Fill => layer.Text != null || layer.Shape is { Kind: not ShapeKind.Line },
        LayerStyleKind.Stroke => layer.Shape != null,
        _ => !layer.IsAdjustment && (layer.Pixels != null || layer.IsGroup)
    };

    public LayerStyleDefinition? LinkedStyle(Layer layer, LayerStyleKind kind) =>
        layer.StyleBinding(kind) is { } binding && document.Styles.TryGetValue(binding.Id, out var style)
        && style.Kind == kind && SupportsStyle(layer, kind) ? style : null;

    public int StyleLinkCount(LayerStyleDefinition style) => document.AllLayers().Count(layer => IsStyleLink(layer, style));
    private static bool IsStyleLink(Layer layer, LayerStyleDefinition style) =>
        SupportsStyle(layer, style.Kind) && layer.StyleBinding(style.Kind)?.Id == style.Id;

    public StyleFields StyleOverrides(Layer layer, LayerStyleKind kind)
    {
        if (LinkedStyle(layer, kind) is not { } style) return StyleFields.None;
        var differences = style.Paint is { } paint ? paint.Differences(layer) : style.Text is { } text ? text.Differences(layer.Text!)
            : style.Appearance!.Differences(AppearanceStyleDefinition.From(layer));
        return (differences | layer.StyleBinding(kind)!.Overrides) & ApplicableFields(layer, style);
    }

    private static StyleFields ApplicableFields(Layer layer, LayerStyleDefinition style) => style.Paint != null ? style.Fields : style.Kind == LayerStyleKind.Text
        ? StyleFields.Text : style.Fields & AppearanceStyleDefinition.From(layer).Fields;

    public bool IsStyleNameAvailable(LayerStyleKind kind, string? name, Guid? editing = null) =>
        LayerStyleDefinition.NormalizeName(name) is { } normalized && !document.Styles.Values.Any(style =>
            style.Id != editing && style.Kind == kind && string.Equals(style.Name, normalized, StringComparison.OrdinalIgnoreCase));

    public bool CanEditLayerStyle(Layer layer, LayerStyleKind kind) => SupportsStyle(layer, kind) &&
        (kind != LayerStyleKind.Appearance ? !PixelsLocked(layer) : !IsLocked(layer) && (layer.Shape == null || !PixelsLocked(layer)));

    public bool CanUpdateLayerStyle(LayerStyleDefinition style) =>
        document.AllLayers().Where(layer => IsStyleLink(layer, style)).All(layer => CanEditLayerStyle(layer, style.Kind));

    public LayerStyleDefinition? CreateLayerStyle(Layer layer, LayerStyleKind kind, string name)
    {
        FinishInteraction();
        if (document.Find(layer.Id) is not { } live || !CanEditLayerStyle(live, kind)
            || !IsStyleNameAvailable(kind, name) || document.Styles.Count >= DocumentLimits.MaxLayerStyles) return null;
        layer = live;
        var definition = kind is LayerStyleKind.Fill or LayerStyleKind.Stroke
            ? new LayerStyleDefinition(Guid.NewGuid(), name) { Paint = PaintStyleDefinition.From(layer, kind == LayerStyleKind.Stroke) }
            : kind == LayerStyleKind.Text
            ? new LayerStyleDefinition(Guid.NewGuid(), name, Text: TextStyleDefinition.From(layer.Text!))
            : new LayerStyleDefinition(Guid.NewGuid(), name, Appearance: AppearanceStyleDefinition.From(layer));
        var style = definition.Normalized()!;
        Apply("Save Layer Style", () =>
        {
            document.Styles.Add(style.Id, style);
            layer.SetStyleBinding(kind, new(style.Id));
        });
        LayersChanged?.Invoke();
        return style;
    }

    public bool ApplyLayerStyle(Layer layer, Guid id, bool selectedPaint = false)
    {
        FinishInteraction();
        if (document.Find(layer.Id) is not { } live || !document.Styles.TryGetValue(id, out var style)
            || !CanEditLayerStyle(live, style.Kind)) return false;
        List<Layer> targets = selectedPaint && style.Paint != null && live == ActiveLayer ? SelectedRoots() : [live];
        targets.RemoveAll(item => !CanEditLayerStyle(item, style.Kind) || LinkedStyle(item, style.Kind)?.Id == id);
        if (targets.Count == 0) return false;
        Apply("Apply Layer Style", () =>
        {
            foreach (var item in targets)
            {
                item.SetStyleBinding(style.Kind, new(style.Id));
                if (style.Paint != null && item.Shape is { } shape)
                    item.Shape = style.Paint.Stroke ? shape with { StrokeEnabled = true } : shape with { FillEnabled = true };
                if (ApplyStyleFields(item, style, ApplicableFields(item, style))) ReflowLayoutAncestors(item);
            }
        });
        LayersChanged?.Invoke();
        return true;
    }

    public bool UnlinkLayerStyle(Layer layer, LayerStyleKind kind)
    {
        FinishInteraction();
        if (document.Find(layer.Id) is not { } live || LinkedStyle(live, kind) == null || !CanEditLayerStyle(live, kind)) return false;
        layer = live;
        Apply("Unlink Layer Style", () => layer.SetStyleBinding(kind, null));
        LayersChanged?.Invoke();
        return true;
    }

    public bool DeleteLayerStyle(Guid id)
    {
        FinishInteraction();
        if (!document.Styles.TryGetValue(id, out var style)) return false;
        Apply("Delete Layer Style", () =>
        {
            foreach (var layer in document.AllLayers())
                if (layer.StyleBinding(style.Kind)?.Id == id) layer.SetStyleBinding(style.Kind, null);
            document.Styles.Remove(id);
        });
        LayersChanged?.Invoke();
        return true;
    }

    // A legal style and a legal set of local overrides can exceed the limit when
    // combined. Preflight every link before touching the first layer or the style.
    private bool FitsStyleEffects(Layer layer, LayerStyleDefinition style, StyleFields fields)
    {
        if ((fields & StyleFields.Effects) == 0 || fields.HasFlag(StyleFields.Effects) ||
            style.Appearance?.Effects is not { } source || layer.Effects is not { } current ||
            source.Count + current.Count <= LayerEffects.MaxInstances) return true;
        bool Linked(LayerEffects effect) => fields.HasFlag(AppearanceStyleDefinition.EffectField(effect.Kinds.Single()));
        if (source.Entries.Count(Linked) + current.Entries.Count(effect => !Linked(effect)) <= LayerEffects.MaxInstances)
            return true;
        Problem?.Invoke("This style would exceed the limit of 64 effects on a linked layer.");
        return false;
    }

    public bool ResetStyleFields(Layer layer, LayerStyleKind kind, StyleFields fields)
    {
        FinishInteraction();
        if (document.Find(layer.Id) is not { } live || LinkedStyle(live, kind) is not { } style || !CanEditLayerStyle(live, kind)) return false;
        layer = live;
        var overrides = StyleOverrides(layer, kind);
        fields &= overrides;
        if (fields == StyleFields.None || !FitsStyleEffects(layer, style, fields)) return false;
        Apply("Reset Style Override", () =>
        {
            layer.SetStyleBinding(kind, new(style.Id, overrides & ~fields));
            if (ApplyStyleFields(layer, style, fields)) ReflowLayoutAncestors(layer);
        });
        LayersChanged?.Invoke();
        return true;
    }

    /// <summary>Only an explicit promotion from a linked layer can adopt its matching overrides.
    /// A regular edit preserves independent overrides even when the values temporarily coincide.</summary>
    public bool UpdateLayerStyle(LayerStyleDefinition definition, Guid? promotedFrom = null)
    {
        FinishInteraction();
        return UpdateLayerStyle(definition, preview: false, promotedFrom);
    }

    /// <summary>Previews a shared-style change within an open editor transaction.</summary>
    public bool PreviewLayerStyle(LayerStyleDefinition definition, Guid? promotedFrom = null) =>
        IsInteracting && UpdateLayerStyle(definition, preview: true, promotedFrom);

    private bool UpdateLayerStyle(LayerStyleDefinition definition, bool preview, Guid? promotedFrom)
    {
        if (definition.Normalized() is not { } next || !document.Styles.TryGetValue(next.Id, out var old)
            || old.Kind != next.Kind || old.Fields != next.Fields || next == old
            || !IsStyleNameAvailable(next.Kind, next.Name, next.Id)) return false;
        var links = document.AllLayers().Where(layer => IsStyleLink(layer, old)).ToArray();
        if (links.Any(layer => !CanEditLayerStyle(layer, next.Kind)))
        {
            Problem?.Invoke("Unlock the linked layers before editing their style.");
            return false;
        }
        var changes = new Dictionary<Layer, StyleFields>();
        foreach (var layer in links)
        {
            var overrides = StyleOverrides(layer, next.Kind);
            if (layer.Id == promotedFrom && overrides != StyleFields.None)
                overrides &= next.Paint is { } paint ? paint.Differences(layer) : next.Text is { } text ? text.Differences(layer.Text!)
                    : next.Appearance!.Differences(AppearanceStyleDefinition.From(layer));
            if (!FitsStyleEffects(layer, next, ApplicableFields(layer, next) & ~overrides)) return false;
            changes.Add(layer, overrides);
        }
        void Replace()
        {
            document.Styles[next.Id] = next;
            if (next.Text == old.Text && next.Appearance == old.Appearance && next.Paint == old.Paint) return;
            var groups = new HashSet<Layer>();
            foreach (var (layer, overrides) in changes)
            {
                layer.SetStyleBinding(next.Kind, new(next.Id, overrides));
                if (!ApplyStyleFields(layer, next, ApplicableFields(layer, next) & ~overrides)) continue;
                for (var group = document.ParentOf(layer.Id); group != null; group = document.ParentOf(group.Id))
                    if (group.AutoLayout != null) groups.Add(group);
            }
            // Descendants are visited first, so enclosing groups see the final size of their nested groups.
            if (groups.Count > 0)
                foreach (var layer in document.AllLayers())
                    if (groups.Contains(layer)) ReflowAutoLayout(layer);
        }
        if (preview) Replace();
        else Apply("Edit Shared Style", Replace);
        LayersChanged?.Invoke();
        return true;
    }

    /// <returns>Whether the layer's geometry changed and its enclosing layout needs to reflow.</returns>
    private bool ApplyStyleFields(Layer layer, LayerStyleDefinition definition, StyleFields fields)
    {
        if (fields == StyleFields.None) return false;
        if (definition.Paint is { } channel)
        {
            if (layer.Text is { } originalText)
            {
                var before = layer.ControlBounds;
                SetTextCore(layer, originalText.WithPaint(channel.Color, channel.Gradient, 0, 0), preservePlacement: true);
                return before != layer.ControlBounds;
            }
            if (layer.Shape is not { } source || layer.Pixels is not { } image) return false;
            var next = channel.Stroke && source.Kind != ShapeKind.Line
                ? source with { Stroke = channel.Color, StrokeGradient = channel.Gradient }
                : source with { Fill = channel.Color, FillGradient = channel.Gradient };
            var bounds = AffectedArea(layer);
            layer.Pixels = RenderWorkingShape(next, image.Width, image.Height);
            layer.Shape = next;
            Invalidate(Geometry.Union(bounds, AffectedArea(layer)));
            return false;
        }
        if (definition.Text is { } text && layer.Text is { } current)
        {
            var style = text.Apply(current, fields);
            if (style == current) return false;
            var before = layer.ControlBounds;
            SetTextCore(layer, style, preservePlacement: true);
            return before != layer.ControlBounds;
        }
        if (definition.Appearance is not { } appearance) return false;
        if (fields.HasFlag(StyleFields.Opacity) && layer.Opacity != appearance.Opacity) SetOpacity(layer, appearance.Opacity);
        if ((fields & StyleFields.Shape) != 0 && appearance.Paint is { } paint && layer.Shape is { } original && layer.Pixels is { } pixels)
        {
            var shape = paint.Apply(original, fields);
            if (shape != original)
            {
                var area = AffectedArea(layer);
                layer.Pixels = RenderWorkingShape(shape, pixels.Width, pixels.Height);
                layer.Shape = shape;
                Invalidate(Geometry.Union(area, AffectedArea(layer)));
            }
        }
        if ((fields & StyleFields.Effects) != 0)
        {
            var old = layer.Effects ?? LayerEffects.Empty;
            var effects = appearance.ApplyEffects(old, fields);
            if (effects != old) SetEffects(layer, effects);
        }
        return false;
    }
}
