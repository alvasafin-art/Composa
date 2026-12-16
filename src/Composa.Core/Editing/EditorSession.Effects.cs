using Composa.Model;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    /// <summary>The effect row highlighted in the Layers panel, if any. Cleared whenever the layer selection changes.</summary>
    private (Guid LayerId, LayerEffectKind Kind)? selectedEffect;
    public (Guid LayerId, LayerEffectKind Kind)? SelectedEffect
    {
        get => selectedEffect;
        set { selectedEffect = value; SelectedEffectIndex = -1; }
    }

    public int SelectedEffectIndex { get; private set; } = -1;

    public void SelectEffect(Layer layer, LayerEffectKind kind, int index = -1)
    {
        if (document.Find(layer.Id) != layer || layer.Effects?.Instance(kind, index) == null) return;
        SelectedFilterBlending = null;
        SelectedEffect = (layer.Id, kind);
        SelectedEffectIndex = layer.Effects.Stack == null ? -1 : layer.Effects.IndexOf(kind, index);
    }

    public (Guid LayerId, Guid FilterId)? SelectedFilterBlending { get; set; }

    public void ClearLayerDetail()
    {
        SelectedEffect = null;
        SelectedFilterBlending = null;
    }

    // Only consecutive samples from the same control gesture may share a step.
    private void ApplyPropertyChange(string name, Action change, long? previousSample)
    {
        var merge = previousSample == History.CurrentId && previousSample != savedState && !IsInteracting;
        Apply(name, change);
        if (merge) FoldLastStep(name);
    }

    public void ChangeEffect(Layer layer, LayerEffectKind kind, LayerEffects value, long? previousSample = null, int index = -1)
    {
        if (document.Find(layer.Id) != layer || IsLocked(layer) || layer.Effects is not { } current ||
            !current.Contains(kind) || !value.Contains(kind)) return;
        var next = current.ReplaceInstance(kind, index, value).Clamped();
        if (next == current) return;
        ApplyPropertyChange("Edit " + LayerEffects.DisplayName(kind), () => SetEffects(layer, next), previousSample);
        LayersChanged?.Invoke();
    }

    /// <summary>Effects sit on pixel layers (including live shapes and text); folders and adjustments have nothing to draw them around.</summary>
    public static bool CanHaveEffects(Layer layer) => layer.Pixels != null;
    public bool CanAddEffect => CanEditEffects && (ActiveLayer?.Effects?.Count ?? 0) < LayerEffects.MaxInstances;
    public bool CanEditEffects => ActiveLayer is { Pixels: not null } layer && !IsLocked(layer) &&
        document.SelectedLayerIds.Count == 1 && !IsEditingMask && !IsEditingChannel;

    /// <summary>
    /// Adds an effect with its default settings and selects it. A new stroke or overlay takes the background color:
    /// the foreground is usually what the layer is painted in. Glows start white, as Photoshop's do. Leaves the edit open when <paramref name="commit"/> is false.
    /// </summary>
    public bool AddEffect(Layer layer, LayerEffectKind kind, bool commit = true)
    {
        if (document.Find(layer.Id) != layer || IsLocked(layer) || !CanHaveEffects(layer)) return false;
        var effects = layer.Effects ?? LayerEffects.Empty;
        if (effects.Count >= LayerEffects.MaxInstances) return false;
        effects = effects.InsertInstance(AddDefaultStyleEffect(LayerEffects.Empty, kind, (uint)Foreground, (uint)Background | 0xFF000000));
        Begin("Add " + LayerEffects.DisplayName(kind));
        SetEffects(layer, effects);
        if (commit) Commit();
        SelectEffect(layer, kind);
        LayersChanged?.Invoke();
        return true;
    }

    public static LayerEffects AddDefaultStyleEffect(LayerEffects effects, LayerEffectKind kind, uint foreground, uint background) =>
        effects.Count > 0 ? effects.InsertInstance(AddDefaultStyleEffect(LayerEffects.Empty, kind, foreground, background)) : kind switch
        {
            LayerEffectKind.Stroke => effects with { Stroke = new StrokeEffect { Color = background } },
            LayerEffectKind.DropShadow => effects with { Shadow = new ShadowEffect() },
            LayerEffectKind.GradientOverlay => effects with { GradientOverlay = new GradientOverlayEffect { StartColor = foreground, EndColor = background } },
            LayerEffectKind.ColorOverlay => effects with { ColorOverlay = new ColorOverlayEffect { Color = background } },
            LayerEffectKind.OuterGlow => effects with { OuterGlow = new OuterGlowEffect() },
            LayerEffectKind.InnerGlow => effects with { InnerGlow = new InnerGlowEffect() },
            _ => effects with { InnerShadow = new ShadowEffect { Distance = 10, Blur = 10 } }
        };

    /// <summary>Changes a layer's effects live; wrap a dialog's slider drags in Begin/Commit so they undo as one step.</summary>
    public void SetEffects(Layer layer, LayerEffects? effects)
    {
        if (IsLocked(layer) || !CanHaveEffects(layer)) return;
        var next = effects == null || effects.IsEmpty ? null : effects.Clamped();
        if (layer.Effects == next) return;
        var before = AffectedArea(layer);
        layer.Effects = next;
        Invalidate(Geometry.Union(before, AffectedArea(layer)));
    }

    public void ToggleEffect(Layer layer, LayerEffectKind kind, int index = -1)
    {
        if (document.Find(layer.Id) != layer || IsLocked(layer) || layer.Effects is not { } effects || !effects.Contains(kind)) return;
        if (effects.Instance(kind, index) is not { } item) return;
        var enabled = item.IsEnabled(kind);
        Apply((enabled ? "Hide " : "Show ") + LayerEffects.DisplayName(kind), () => SetEffects(layer, effects.ReplaceInstance(kind, index, item.WithEnabled(kind, !enabled))));
        LayersChanged?.Invoke();
    }

    public void RemoveEffect(Layer layer, LayerEffectKind kind, int index = -1)
    {
        if (document.Find(layer.Id) != layer || IsLocked(layer) || layer.Effects is not { } effects || !effects.Contains(kind)) return;
        var removed = effects.IndexOf(kind, index);
        if (removed < 0) return;
        var selected = SelectedEffect;
        var active = selected?.LayerId == layer.Id ? effects.IndexOf(selected.Value.Kind, SelectedEffectIndex) : -1;
        Apply("Remove " + LayerEffects.DisplayName(kind), () => SetEffects(layer, effects.RemoveInstance(kind, removed)));
        if (active == removed) SelectedEffect = null;
        else if (active >= 0) SelectEffect(layer, selected!.Value.Kind, active > removed ? active - 1 : active);
        LayersChanged?.Invoke();
    }

    /// <summary>Delete with an effect row highlighted removes that effect. Returns false when none is highlighted.</summary>
    public bool RemoveSelectedEffect()
    {
        if (SelectedEffect is not { } selected || document.Find(selected.LayerId) is not { } layer) { SelectedEffect = null; return false; }
        RemoveEffect(layer, selected.Kind, SelectedEffectIndex);
        return true;
    }

    public bool CanCopyEffect(LayerEffectKind kind, Layer from, Layer to) =>
        document.Find(from.Id) == from && document.Find(to.Id) == to && (to.Effects?.Count ?? 0) < LayerEffects.MaxInstances &&
        from.Id != to.Id && !IsLocked(to) && from.Effects?.Contains(kind) == true && CanHaveEffects(to);

    /// <summary>Alt-dragging an effect row onto another layer gives that layer a copy of the effect.</summary>
    public void CopyEffect(LayerEffectKind kind, Layer from, Layer to, int index = -1)
    {
        if (!CanCopyEffect(kind, from, to) || from.Effects!.Instance(kind, index) is not { } item) return;
        Apply("Copy " + LayerEffects.DisplayName(kind), () => SetEffects(to, (to.Effects ?? LayerEffects.Empty).InsertInstance(item)));
        SelectEffect(to, kind);
        LayersChanged?.Invoke();
    }

    public void DuplicateEffect(Layer layer, LayerEffectKind kind, int index)
    {
        if (document.Find(layer.Id) != layer || IsLocked(layer) || layer.Effects is not { Count: < LayerEffects.MaxInstances } effects ||
            effects.Instance(kind, index) is not { } item) return;
        index = effects.IndexOf(kind, index);
        Apply("Copy " + LayerEffects.DisplayName(kind), () => SetEffects(layer, effects.InsertInstance(item, index)));
        SelectEffect(layer, kind, index);
        LayersChanged?.Invoke();
    }

    public void MoveEffect(Layer layer, LayerEffectKind kind, int index, int direction)
    {
        if (document.Find(layer.Id) != layer || IsLocked(layer) || layer.Effects is not { } effects || direction == 0) return;
        index = effects.IndexOf(kind, index);
        var next = index + Math.Sign(direction);
        if (index < 0 || next < 0 || next >= effects.Count) return;
        var entries = effects.Entries;
        var moved = LayerEffects.FromEntries(entries.RemoveAt(index).Insert(next, entries[index]));
        if (effects != moved) Apply("Reorder Layer Effects", () => SetEffects(layer, moved));
        SelectEffect(layer, kind, next);
        LayersChanged?.Invoke();
    }
}
