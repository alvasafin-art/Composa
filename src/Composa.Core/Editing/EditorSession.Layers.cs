using Composa.Filters;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Editing;

public enum LayerChangeKind { General, Selection, Stroke, Opacity }

public sealed partial class EditorSession
{
    public LayerLocks EffectiveLocks(Layer layer) => EffectiveLocks(document, layer);

    private static LayerLocks EffectiveLocks(Document owner, Layer layer)
    {
        var locks = layer.Locks;
        for (var parent = owner.ParentOf(layer.Id); parent != null; parent = owner.ParentOf(parent.Id)) locks |= parent.Locks;
        return locks;
    }
    public bool IsLocked(Layer layer) => EffectiveLocks(layer) == LayerLocks.All;
    public bool PixelsLocked(Layer layer) => EffectiveLocks(layer).HasFlag(LayerLocks.Pixels);
    public bool PositionLocked(Layer layer) => EffectiveLocks(layer).HasFlag(LayerLocks.Position);
    public void SetLayerLocks(Layer layer, LayerLocks locks)
    {
        FinishText();
        if (layer.Locks == locks) return;
        Apply("Layer Locks", () => layer.Locks = locks & LayerLocks.All);
        LayersChanged?.Invoke();
    }

    public bool UpdatingLayerSelection { get; private set; }
    /// <summary>Describes the current LayersChanged notification. Selection-only changes leave group expansion alone.</summary>
    public LayerChangeKind LayerChange { get; private set; }
    public bool IsLayerSelectionOnly => LayerChange == LayerChangeKind.Selection;
    public Layer? FinishedStrokeLayer { get; private set; }

    public void SelectLayer(Guid id, bool extend = false, bool range = false, IReadOnlyList<Guid>? rangeOrder = null)
    {
        if (WarpEdit != null) CommitWarp();
        if (document.Find(id) == null) return;
        if (channelTransform != null) CommitTransform();
        var wasEffect = SelectedEffect != null;
        ClearLayerDetail();
        if (TextEdit != null && textLayer?.Id != id) FinishText();
        if (range && document.ActiveLayerId is { } anchor)
        {
            var order = rangeOrder == null ? document.AllLayers().Select(l => l.Id).ToList()
                : rangeOrder.Where(candidate => document.Find(candidate) != null).Distinct().ToList();
            int from = order.IndexOf(anchor), to = order.IndexOf(id);
            if (from < 0 || to < 0) document.SetActive(id);
            else
            {
                if (from > to) (from, to) = (to, from);
                for (var i = from; i <= to; i++) document.SelectedLayerIds.Add(order[i]);
                for (var i = from; i <= to; i++) if (!document.SelectionOrder.Contains(order[i])) document.SelectionOrder.Add(order[i]);
                document.ActiveLayerId = id;
            }
        }
        else if (extend)
        {
            if (!document.SelectedLayerIds.Add(id) && document.SelectedLayerIds.Count > 1)
            {
                document.SelectedLayerIds.Remove(id);
                if (document.ActiveLayerId == id) document.ActiveLayerId = document.SelectedLayerIds.First();
            }
            else document.ActiveLayerId = id;
            if (document.SelectedLayerIds.Contains(id) && !document.SelectionOrder.Contains(id)) document.SelectionOrder.Add(id);
        }
        else document.SetActive(id);
        if (!extend && !range || alignmentAnchor is { } anchorId && !document.SelectedLayerIds.Contains(anchorId))
            alignmentAnchor = null;
        document.SelectionOrder.RemoveAll(selected => !document.SelectedLayerIds.Contains(selected));
        if (document.SelectionAnchorId is not { } first || !document.SelectedLayerIds.Contains(first))
            document.SelectionAnchorId = document.ActiveLayerId;
        var expanded = ExpandActiveLayerParents();
        if (ActiveLayer?.Mask == null) EditingMask = false;
        NotifyLayerSelection(selectionOnly: !expanded, reveal: !wasEffect);
    }

    public void RevealActiveLayer()
    {
        if (!ExpandActiveLayerParents()) return;
        NotifyLayerSelection(selectionOnly: false, reveal: true);
    }

    private bool ExpandActiveLayerParents()
    {
        var changed = false;
        for (var parent = document.ActiveLayerId is { } active ? document.ParentOf(active) : null;
            parent != null; parent = document.ParentOf(parent.Id))
        {
            changed |= parent.Collapsed;
            parent.Collapsed = false;
        }
        return changed;
    }

    /// <summary>Clears the layer selection after a click on empty canvas space.</summary>
    public void ClearLayerSelection()
    {
        if (WarpEdit != null) CommitWarp();
        if (channelTransform != null) CommitTransform();
        FinishText();
        document.SetActive(null);
        alignmentAnchor = null;
        ClearLayerDetail();
        EditingMask = false;
        NotifyLayerSelection(selectionOnly: true, reveal: false);
    }

    private void NotifyLayerSelection(bool selectionOnly, bool reveal)
        => NotifyLayerChange(selectionOnly ? LayerChangeKind.Selection : LayerChangeKind.General, reveal: reveal);

    private void NotifyLayerChange(LayerChangeKind change, Layer? strokeLayer = null, bool reveal = false)
    {
        var previousChange = LayerChange;
        var previousStroke = FinishedStrokeLayer;
        var previousUpdatingSelection = UpdatingLayerSelection;
        LayerChange = change;
        FinishedStrokeLayer = strokeLayer;
        UpdatingLayerSelection = reveal;
        try { LayersChanged?.Invoke(); }
        finally
        {
            UpdatingLayerSelection = previousUpdatingSelection;
            FinishedStrokeLayer = previousStroke;
            LayerChange = previousChange;
        }
    }

    /// <summary>The selected layers without any whose ancestor is also selected, bottom to top.</summary>
    public List<Layer> SelectedRoots()
    {
        var roots = new List<Layer>();
        Collect(document.Layers);
        return roots;

        void Collect(List<Layer> siblings)
        {
            foreach (var layer in siblings)
            {
                if (document.SelectedLayerIds.Contains(layer.Id)) roots.Add(layer);
                else if (layer.Children.Count > 0) Collect(layer.Children);
            }
        }
    }

    public Layer AddBlankLayer() => AddBlankLayer(DocumentLimits.DocumentPixelBudget);

    internal Layer AddBlankLayer(long rasterBudget)
    {
        var units = (long)document.Width * document.Height * (document.WorkingDepth == ColorDepth.Sixteen ? 4 : 1);
        var (_, used) = ProjectRasterUsage();
        if (used + units > rasterBudget)
            throw new InvalidOperationException("The new layer exceeds the project raster memory budget.");
        var layer = Layer.Raster(document.UniqueName("Layer"), Pixels.NewLayerColor(document.Width, document.Height, document.WorkingDepth, document.Profile));
        Apply("New Layer", () => InsertAndReflow(layer));
        LayersChanged?.Invoke();
        return layer;
    }

    /// <summary>
    /// Adds decoded image pixels as a new layer, centered (or at a drop point) and scaled down to fit the canvas.
    /// <paramref name="scale"/> then multiplies that size: a half-size logo is 0.5.
    /// </summary>
    public Layer AddImageLayer(string name, SKBitmap pixels, SKPoint? center = null, bool fit = true, double scale = 1) =>
        AddImageLayer(name, pixels, center, fit, scale, id: null);

    /// <summary>Imports a raster using a caller-provided identity, for repeatable scripted imports.</summary>
    public Layer AddImageLayerWithId(string name, SKBitmap pixels, Guid id)
    {
        if (id == Guid.Empty || document.Find(id) != null) throw new ArgumentException("Choose an unused layer ID.", nameof(id));
        return AddImageLayer(name, pixels, center: null, fit: true, scale: 1, id: id);
    }

    private Layer AddImageLayer(string name, SKBitmap pixels, SKPoint? center, bool fit, double scale, Guid? id)
    {
        var converted = pixels.ColorType is not (SKColorType.Rgba8888 or SKColorType.RgbaF32) || !Pixels.ProfileOf(pixels).Equals(document.Profile);
        if (converted) pixels = Pixels.ConvertWorking(pixels, Pixels.DepthOf(pixels), document.Profile);
        var (existing, used) = ProjectRasterUsage(pixels);
        if (!existing && used + ((long)pixels.ByteCount + 3) / 4 > DocumentLimits.DocumentPixelBudget)
        {
            if (converted) pixels.Dispose();
            throw new InvalidOperationException("The imported layer exceeds the document raster memory budget.");
        }
        var layer = Layer.Raster(name, pixels, x: 0, y: 0, id: id);
        if (fit) scale *= Math.Min(1, Math.Min((double)document.Width / pixels.Width, (double)document.Height / pixels.Height));
        double w = pixels.Width * scale, h = pixels.Height * scale;
        var c = center ?? new SKPoint(document.Width / 2f, document.Height / 2f);
        layer.Transform = new LayerTransform { Width = w, Height = h, X = Math.Round(c.X - w / 2), Y = Math.Round(c.Y - h / 2) };
        Apply("Add Image", () => InsertAndReflow(layer));
        Invalidate(AffectedArea(layer));
        LayersChanged?.Invoke();
        return layer;
    }

    /// <param name="commit">False leaves the edit open, so a settings dialog can still <see cref="Cancel"/> the whole layer.</param>
    public Layer AddAdjustmentLayer(Adjustment adjustment, bool commit = true)
    {
        CheckLookupBudget(adjustment);
        var layer = Layer.ForAdjustment(adjustment);
        layer.Name = document.UniqueName(adjustment.DisplayName);
        Begin("New Adjustment Layer");
        document.InsertAboveActive(layer);
        if (document.Selection != null) layer.Mask = Pixels.Clone(document.Selection);
        if (commit) Commit();
        InvalidateAll();
        LayersChanged?.Invoke();
        return layer;
    }

    /// <summary>Changes a live adjustment; wrap a slider drag in Begin/Commit so it undoes as one step.</summary>
    public void SetAdjustment(Layer layer, Adjustment adjustment)
    {
        if (PixelsLocked(layer)) return;
        CheckLookupBudget(adjustment, layer);
        layer.Adjustment = adjustment;
        InvalidateAll();
    }

    private void CheckLookupBudget(Adjustment adjustment, Layer? replaced = null)
    {
        if (adjustment is not ColorLookupAdjustment { Table: { } candidate }) return;
        var tables = new Dictionary<string, CubeLut> { [candidate.Fingerprint] = candidate }; var visited = new HashSet<SmartObjectSource>();
        void Collect(Document value)
        {
            foreach (var layer in value.AllLayers())
            {
                if (!ReferenceEquals(layer, replaced) && layer.Adjustment is ColorLookupAdjustment { Table: { } table }) tables.TryAdd(table.Fingerprint, table);
                if (layer.SmartObject is { } source && visited.Add(source)) Collect(source.OpenDocument());
            }
        }
        Collect(document);
        if (tables.Values.Sum(t => (long)t.AssetBytes) > DocumentLimits.MaxDocumentLutBytes) throw new InvalidOperationException($"The document lookup tables exceed {DocumentLimits.MaxDocumentLutBytes / 1024 / 1024} MB. Remove an unused table first.");
    }

    public void DeleteSelectedLayers()
    {
        var roots = SelectedRoots().Where(l => !IsLocked(l)).ToList();
        if (roots.Count == 0) return;
        Apply(roots.Count > 1 ? "Delete Layers" : "Delete Layer", () =>
        {
            Guid? next = null;
            foreach (var layer in roots)
            {
                var parent = document.ParentOf(layer.Id);
                var siblings = document.SiblingsOf(layer.Id)!;
                var index = siblings.IndexOf(layer);
                siblings.RemoveAt(index);
                // Layers clipped to a deleted base are released.
                if (!layer.Clipped) for (var i = index; i < siblings.Count && siblings[i].Clipped; i++) siblings[i].Clipped = false;
                next = siblings.Count > 0 ? siblings[Math.Clamp(index - 1, 0, siblings.Count - 1)].Id : parent?.Id;
                ReflowLayoutParents(parent);
            }
            document.SetActive(next ?? document.Layers.LastOrDefault()?.Id);
        });
        EditingMask = false;
        InvalidateAll();
        LayersChanged?.Invoke();
    }

    /// <summary>
    /// Duplicate Layer, Ctrl+J without a selection and Paste of layers copied whole: a copy of every selected layer
    /// (a folder with all it holds), as one undo step. One copy sits just above its original; several stack together,
    /// in their order, above the topmost original, as Photoshop's do. The copies end up selected, the copy of the
    /// active layer active.
    /// </summary>
    public void DuplicateSelectedLayers(string name = "Duplicate Layer") => DuplicateLayers(SelectedRoots(), name);

    private void DuplicateLayers(List<Layer> roots, string name)
    {
        if (roots.Count == 0) return;
        Apply(roots.Count > 1 && name == "Duplicate Layer" ? "Duplicate Layers" : name, () =>
        {
            InsertLayerCopies(roots);
        });
        InvalidateAll();
        LayersChanged?.Invoke();
    }

    private void InsertLayerCopies(List<Layer> roots)
    {
        var copies = roots.Select(layer =>
        {
            var copy = layer.Clone(newIds: true);
            copy.Name = layer.Name + " copy";
            return (Original: layer, Copy: copy);
        }).ToList();
        if (copies.Count == 1)
        {
            var siblings = document.SiblingsOf(roots[0].Id)!;
            siblings.Insert(siblings.IndexOf(roots[0]) + 1, copies[0].Copy);
        }
        else
        {
            // Above the topmost original, keeping the copies in the originals' order.
            var top = roots[^1];
            var siblings = document.SiblingsOf(top.Id)!;
            siblings.InsertRange(siblings.IndexOf(top) + 1, copies.Select(c => c.Copy));
        }
        var active = copies.FirstOrDefault(c => c.Original.Id == document.ActiveLayerId).Copy ?? copies[^1].Copy;
        var orderedCopies = document.SelectionOrder.Select(id => copies.FirstOrDefault(c => Document.Flatten([c.Original]).Any(l => l.Id == id)).Copy)
            .OfType<Layer>().Concat(copies.Select(c => c.Copy)).Distinct().Select(c => c.Id).ToList();
        document.SetActive(active.Id);
        foreach (var (_, copy) in copies) document.SelectedLayerIds.Add(copy.Id);
        ReflowLayoutAncestors(active);
        document.SelectionOrder.Clear(); document.SelectionOrder.AddRange(orderedCopies);
        document.SelectionAnchorId = orderedCopies[0];
    }

    public void SetVisible(Layer layer, bool visible, bool undoable = true)
    {
        if (layer.Visible == visible) return;
        var parent = document.ParentOf(layer.Id);
        var changesLayout = !layer.Clipped && parent?.AutoLayout != null;
        void Change()
        {
            layer.Visible = visible;
            if (changesLayout) ReflowLayoutParents(parent);
        }
        var variantGroup = changesLayout ? null : layer.Tags.Contains("ai-variants") ? layer
            : parent?.Tags.Contains("ai-variants") == true ? parent : null;
        if (undoable) Apply(visible ? "Show Layer" : "Hide Layer", Change, variantGroup?.Id);
        else Change();
        InvalidateAll(!changesLayout && ViewportInvalidated != null && CanUseRegularViewport && ReferenceEquals(document.Find(layer.Id), layer)
            ? new VisibilityChange(layer.Id, visible, DocumentRenderer.VisibilityBounds(document, layer)) : null);
        LayersChanged?.Invoke();
    }

    /// <summary>Each pointer move is immediately visible and safe to save. Fold only consecutive
    /// steps of this gesture, never a command that intervened or a saved state.</summary>
    public long SwipeVisibility(Layer layer, bool visible, long? previous)
    {
        var fold = previous == History.CurrentId && IsModified && !IsInteracting;
        if (layer.Visible == visible) return History.CurrentId;
        SetVisible(layer, visible);
        if (fold) FoldLastStep(visible ? "Show Layer" : "Hide Layer");
        return History.CurrentId;
    }

    public void ChangeSelectedOpacity(double opacity)
    {
        opacity = Math.Clamp(opacity, 0, 1);
        var targets = SelectedRoots();
        if (targets.Any(IsLocked) || targets.All(layer => layer.Opacity == opacity)) return;
        Apply("Opacity", () => SetOpacity(targets, opacity));
        NotifyLayerChange(LayerChangeKind.Opacity);
    }

    public void CommitOpacityDrag()
    {
        Commit();
        NotifyLayerChange(LayerChangeKind.Opacity);
    }

    public void SetSelectedBlend(BlendMode blend)
    {
        var targets = SelectedRoots();
        if (targets.Any(layer => IsLocked(layer) || blend == BlendMode.PassThrough && !layer.IsGroup) ||
            targets.All(layer => layer.Blend == blend)) return;
        Apply("Blend Mode", () =>
        {
            foreach (var layer in targets) layer.Blend = blend;
        });
        InvalidateAll();
        LayersChanged?.Invoke();
    }

    public void SetOpacity(Layer layer, double opacity)
    {
        if (IsLocked(layer)) return;
        layer.Opacity = Math.Clamp(opacity, 0, 1);
        Invalidate(AffectedArea(layer));
    }

    public void SetOpacity(IReadOnlyList<Layer> layers, double opacity)
    {
        opacity = Math.Clamp(opacity, 0, 1);
        SKRectI? damage = null;
        foreach (var layer in layers)
            if (layer.Opacity != opacity && !IsLocked(layer))
            {
                layer.Opacity = opacity;
                var area = AffectedArea(layer);
                damage = damage is { } previous ? Geometry.Union(previous, area) : area;
            }
        if (damage is { } bounds) Invalidate(bounds);
    }

    public void SetBlend(Layer layer, BlendMode blend)
    {
        if (IsLocked(layer) || layer.Blend == blend || blend == BlendMode.PassThrough && !layer.IsGroup) return;
        Apply("Blend Mode", () => layer.Blend = blend);
        Invalidate(AffectedArea(layer));
        LayersChanged?.Invoke();
    }

    public void SetSelectedLayerColor(LayerColorLabel color)
    {
        if (!Enum.IsDefined(color)) throw new ArgumentOutOfRangeException(nameof(color));
        var changed = SelectedRoots().Where(layer => layer.ColorLabel != color).ToArray();
        if (changed.Length == 0) return;
        Apply("Layer Color", () =>
        {
            foreach (var layer in changed) layer.ColorLabel = color;
        });
        LayersChanged?.Invoke();
    }

    public void Rename(Layer layer, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name == layer.Name) return;
        Apply("Rename Layer", () => layer.Name = name);
        LayersChanged?.Invoke();
    }

    public bool CanClip(Layer layer)
    {
        var siblings = document.SiblingsOf(layer.Id);
        return siblings != null && (layer.Clipped || siblings.IndexOf(layer) > 0);
    }

    public void ToggleClippingMask(Layer layer)
    {
        if (IsLocked(layer) || !CanClip(layer)) return;
        Apply(layer.Clipped ? "Release Clipping Mask" : "Create Clipping Mask", () => layer.Clipped = !layer.Clipped);
        InvalidateAll();
        LayersChanged?.Invoke();
    }

    private bool FitsLayerDepth(IReadOnlyList<Layer> roots, Layer? parent, int extraGroups = 0)
    {
        var nesting = extraGroups;
        for (; parent != null; parent = document.ParentOf(parent.Id)) nesting++;
        if (nesting + roots.Max(Document.SubtreeHeight) <= IO.ProjectFile.MaxLayerDepth) return true;
        Problem?.Invoke($"Groups can be nested at most {IO.ProjectFile.MaxLayerDepth} levels.");
        return false;
    }

    public void GroupSelectedLayers()
    {
        var roots = SelectedRoots();
        if (roots.Count == 0 || !FitsLayerDepth(roots, document.ParentOf(roots[^1].Id), extraGroups: 1)) return;
        Apply("Group Layers", () =>
        {
            var top = roots[^1];
            var siblings = document.SiblingsOf(top.Id)!;
            var group = Layer.Group(document.UniqueName("Folder"));
            siblings.Insert(siblings.IndexOf(top) + 1, group);
            foreach (var layer in roots)
            {
                document.SiblingsOf(layer.Id)!.Remove(layer);
                group.Children.Add(layer);
            }
            // A clipped layer needs its base beneath it. Grouped away from the base, the folder takes over the clipping.
            if (group.Children[0].Clipped)
            {
                foreach (var child in group.Children.TakeWhile(c => c.Clipped).ToList()) child.Clipped = false;
                group.Clipped = siblings.IndexOf(group) > 0;
            }
            foreach (var list in document.AllLayers().Select(l => l.Children).Append(document.Layers))
                if (list.Count > 0 && list[0].Clipped) list[0].Clipped = false;
            document.SetActive(group.Id);
            ReflowLayoutAncestors(group);
        });
        InvalidateAll();
        LayersChanged?.Invoke();
    }

    public void Ungroup(Layer group)
    {
        if (!group.IsGroup) return;
        Apply("Ungroup Layers", () =>
        {
            var parent = document.ParentOf(group.Id);
            var siblings = document.SiblingsOf(group.Id)!;
            var index = siblings.IndexOf(group);
            siblings.RemoveAt(index);
            siblings.InsertRange(index, group.Children);
            if (group.AutoLayout != null)
                foreach (var child in group.Children) child.AutoLayoutItem = null;
            document.SetActive(group.Children.LastOrDefault()?.Id ?? siblings.LastOrDefault()?.Id);
            ReflowLayoutParents(parent);
        });
        InvalidateAll();
        LayersChanged?.Invoke();
    }

    /// <summary>Takes a layer out of its folder and puts it just above that folder.</summary>
    public void MoveOutOfFolder(Layer layer)
    {
        if (document.ParentOf(layer.Id) is not { } parent) return;
        MoveLayers([layer], parent, LayerDrop.Above);
    }

    /// <summary>Moves layers next to <paramref name="target"/>: above it, below it, or into it when it is a folder.</summary>
    public void MoveLayers(IReadOnlyList<Layer> layers, Layer? target, LayerDrop drop)
    {
        layers = layers.Where(l => !IsLocked(l) && (target == null || (l.Id != target.Id && !Document.Flatten(l.Children).Any(c => c.Id == target.Id)))).ToList();
        if (layers.Count == 0) return;
        var oldParents = layers.ToDictionary(layer => layer, layer => document.ParentOf(layer.Id));
        var newParent = target == null ? null : drop == LayerDrop.Into && target.IsGroup ? target : document.ParentOf(target.Id);
        if (newParent != null && !FitsLayerDepth(layers, newParent)) return;
        if (newParent?.AutoLayout != null || oldParents.Values.Any(parent => parent?.AutoLayout != null))
        {
            var selected = layers.ToHashSet();
            foreach (var layer in layers)
            {
                var units = LayoutUnits(document.SiblingsOf(layer.Id)!);
                if (units.Any(unit => (unit.Layer == layer || unit.Companions.Contains(layer)) &&
                    (!selected.Contains(unit.Layer) || unit.Companions.Any(companion => !selected.Contains(companion)))))
                {
                    Problem?.Invoke("Select each clipping base together with all layers clipped to it.");
                    return;
                }
            }
            if (target != null && newParent?.AutoLayout != null && target != newParent)
            {
                var unit = LayoutUnits(newParent.Children).First(candidate => candidate.Layer == target || candidate.Companions.Contains(target));
                if (selected.Contains(unit.Layer) || unit.Companions.Any(selected.Contains)) return;
                target = drop == LayerDrop.Above ? unit.Companions.LastOrDefault() ?? unit.Layer : unit.Layer;
            }
        }
        Apply("Reorder Layers", () =>
        {
            foreach (var layer in layers) document.SiblingsOf(layer.Id)!.Remove(layer);
            if (target == null) document.Layers.AddRange(layers);
            else if (drop == LayerDrop.Into && target.IsGroup) target.Children.AddRange(layers);
            else
            {
                var siblings = document.SiblingsOf(target.Id)!;
                var index = siblings.IndexOf(target) + (drop == LayerDrop.Above ? 1 : 0);
                siblings.InsertRange(index, layers);
            }
            // A clipped layer needs a base beneath it.
            foreach (var list in document.AllLayers().Select(l => l.Children).Append(document.Layers))
                if (list.Count > 0 && list[0].Clipped) list[0].Clipped = false;
            foreach (var (layer, parent) in oldParents)
                if (parent?.AutoLayout != null && parent != newParent) layer.AutoLayoutItem = null;
            foreach (var parent in oldParents.Values.Append(newParent).Distinct()) ReflowLayoutParents(parent);
        });
        InvalidateAll();
        LayersChanged?.Invoke();
    }

    /// <summary>Moves the active layer one step up (+1) or down (-1) among its siblings.</summary>
    public void MoveActiveLayer(int direction)
    {
        if (ActiveLayer is not { } layer || IsLocked(layer)) return;
        if (AutoLayoutParent(layer) is { } group)
        {
            var units = LayoutElements(group).ToList();
            var indexInLayout = units.FindIndex(unit => unit.Layer == layer || unit.Companions.Contains(layer));
            if (indexInLayout >= 0) ReorderAutoLayout(group, units[indexInLayout].Layer.Id, indexInLayout - direction);
            return;
        }
        var siblings = document.SiblingsOf(layer.Id)!;
        var index = siblings.IndexOf(layer);
        var target = index + direction;
        if (target < 0 || target >= siblings.Count) return;
        Apply("Reorder Layers", () =>
        {
            siblings.RemoveAt(index);
            siblings.Insert(target, layer);
            if (siblings[0].Clipped) siblings[0].Clipped = false;
        });
        InvalidateAll();
        LayersChanged?.Invoke();
    }

    public string MergeTitle
    {
        get
        {
            var roots = SelectedRoots();
            if (roots.Count > 1) return "Merge Layers";
            return roots.Count == 1 && roots[0].IsGroup ? "Merge Group" : "Merge Down";
        }
    }

    public bool CanMerge
    {
        get
        {
            var roots = SelectedRoots();
            return roots.Count == 1 ? CanMergeLayer(roots[0])
                : roots.Count > 1 && !roots.SelectMany(r => Document.Flatten([r])).Any(PixelsLocked);
        }
    }

    public bool CanMergeLayer(Layer layer)
    {
        if (Document.Flatten([layer]).Any(PixelsLocked)) return false;
        if (document.SiblingsOf(layer.Id) is not { } siblings) return false;
        if (layer.IsGroup) return layer.Children.Count > 0;
        var index = siblings.IndexOf(layer);
        // Merging into a hidden layer would silently throw that layer's pixels away.
        return index > 0 && !PixelsLocked(siblings[index - 1]) && !siblings[index - 1].IsAdjustment && siblings[index - 1].Visible && layer.Visible;
    }

    /// <summary>Ctrl+E: merges the selected layers, the active folder, or the active layer into the one below.</summary>
    public void MergeLayers()
    {
        if (!CanMerge) return;
        var roots = SelectedRoots();
        var title = MergeTitle;
        if (roots.Count == 1 && !roots[0].IsGroup)
        {
            var siblings = document.SiblingsOf(roots[0].Id)!;
            roots.Insert(0, siblings[siblings.IndexOf(roots[0]) - 1]);
        }
        Merge(title, roots);
    }

    /// <summary>The visible layers at the top of the stack, bottom to top, when there is more than one to merge or a folder to merge on its own.</summary>
    private List<Layer>? VisibleRoots()
    {
        var visible = document.Layers.Where(l => l.Visible).ToList();
        if (visible.SelectMany(r => Document.Flatten([r])).Any(PixelsLocked)) return null;
        return visible.Count > 1 || visible is [{ IsGroup: true, Children.Count: > 0 }] ? visible : null;
    }

    public bool CanMergeVisible => VisibleRoots() != null;

    /// <summary>
    /// Merges every visible layer into one, as Photoshop's Merge Visible, and leaves the hidden ones as they are. A
    /// folder counts as one layer and merges as it looks, so a hidden layer inside a visible folder goes with it, as
    /// in Merge Group.
    /// </summary>
    public void MergeVisible()
    {
        if (VisibleRoots() is { } roots) Merge("Merge Visible", roots);
    }

    /// <summary>
    /// A new layer on top holding the picture as it looks, every other layer left as it is, as Photoshop's Stamp
    /// Visible. On top of the stack it changes nothing about how the picture looks.
    /// </summary>
    public void StampVisible()
    {
        Apply("Stamp Visible", () =>
        {
            var stamp = Layer.Raster(document.UniqueName("Merged Layer"), DocumentRenderer.Flatten(document));
            document.Layers.Add(stamp);
            document.SetActive(stamp.Id);
            TrimToContent(stamp);
        });
        EditingMask = false;
        InvalidateAll();
        LayersChanged?.Invoke();
    }

    /// <summary>Merges sibling-or-root layers, bottom to top, into one raster layer that takes the bottom layer's blend mode and opacity.</summary>
    private void Merge(string title, List<Layer> roots)
    {
        Apply(title, () =>
        {
            var bottom = roots[0];
            var area = document.Bounds;
            foreach (var layer in roots.SelectMany(r => Document.Flatten([r])).Where(l => l.Pixels != null))
                area = Geometry.Union(area, Geometry.RoundOut(layer.VisibleBounds));
            area = Geometry.Intersect(area, new SKRectI(-Document.MaxSide, -Document.MaxSide, 2 * Document.MaxSide, 2 * Document.MaxSide));
            // Layers that sprawl far beyond the canvas would need a bitmap the size of a wall; the merge then keeps
            // only what lies within the canvas.
            if ((long)area.Width * area.Height > DocumentLimits.MaxSurfacePixels) area = document.Bounds;

            // The merged layer keeps the bottom layer's blend mode and opacity, so those are left out of the render.
            var single = roots.Count == 1;
            var rendered = roots.Select((layer, i) =>
            {
                var copy = layer.Clone();
                copy.Visible = true;
                if (i == 0 || single) { copy.Blend = BlendMode.Normal; copy.Opacity = 1; copy.Clipped = false; }
                // When the bottom layer is itself clipped, its real base lies outside the merge: the layers above it
                // were clipped to that base too, not to each other.
                if (bottom.Clipped) copy.Clipped = false;
                return copy;
            }).Where((copy, i) => roots[i].Visible).ToList();
            var pixels = DocumentRenderer.RenderLayers(document, rendered, area);

            var merged = Layer.Raster(roots[^1].IsGroup || roots.Count > 2 ? roots[^1].Name : bottom.Name, pixels, area.Left, area.Top);
            merged.Blend = bottom.Blend;
            merged.Opacity = bottom.Opacity;
            merged.Clipped = bottom.Clipped;
            merged.Visible = true;
            var target = document.SiblingsOf(roots[^1].Id)!;
            target.Insert(target.IndexOf(roots[^1]) + 1, merged);
            foreach (var layer in roots) document.SiblingsOf(layer.Id)!.Remove(layer);
            document.SetActive(merged.Id);
            TrimToContent(merged);
        });
        EditingMask = false;
        InvalidateAll();
        LayersChanged?.Invoke();
    }

    /// <summary>Flattens everything into a single layer.</summary>
    public void FlattenImage()
    {
        Apply("Flatten Image", () =>
        {
            var merged = Layer.Raster("Background", DocumentRenderer.Flatten(document));
            document.Layers.Clear();
            document.Layers.Add(merged);
            document.SetActive(merged.Id);
        });
        EditingMask = false;
        InvalidateAll();
        LayersChanged?.Invoke();
    }

    /// <summary>Crops a pure-translation layer's bitmap to its non-transparent pixels, so merges don't hoard memory.</summary>
    private static unsafe void TrimToContent(Layer layer)
    {
        if (layer.Pixels is not { } pixels || !layer.Transform.IsPureTranslation(pixels.Width, pixels.Height)) return;
        if (pixels.ColorType == SKColorType.RgbaF32)
        {
            var content = Pixels.ContentBounds(pixels);
            if (content.IsEmpty || content == new SKRectI(0, 0, pixels.Width, pixels.Height)) return;
            var cropped = Pixels.NewLike(pixels, content.Width, content.Height);
            using (var canvas = new SKCanvas(cropped)) canvas.DrawBitmap(pixels, -content.Left, -content.Top);
            layer.Pixels = cropped;
            layer.Transform = LayerTransform.Identity(content.Width, content.Height) with { X = layer.Transform.X + content.Left, Y = layer.Transform.Y + content.Top };
            return;
        }
        int left = pixels.Width, top = pixels.Height, right = -1, bottom = -1;
        var data = (byte*)pixels.GetPixels();
        for (var y = 0; y < pixels.Height; y++)
        {
            var row = data + (long)y * pixels.RowBytes;
            int first = -1, last = -1;
            for (var x = 0; x < pixels.Width; x++) if (row[x * 4 + 3] != 0) { if (first < 0) first = x; last = x; }
            if (first < 0) continue;
            left = Math.Min(left, first); right = Math.Max(right, last);
            if (top > y) top = y;
            bottom = y;
        }
        if (right < 0 || (left == 0 && top == 0 && right == pixels.Width - 1 && bottom == pixels.Height - 1)) return;
        var trimmed = Pixels.NewLike(pixels, right - left + 1, bottom - top + 1);
        using (var canvas = new SKCanvas(trimmed)) canvas.DrawBitmap(pixels, -left, -top);
        layer.Pixels = trimmed;
        layer.Transform = LayerTransform.Identity(trimmed.Width, trimmed.Height) with { X = layer.Transform.X + left, Y = layer.Transform.Y + top };
    }

    // ---- Layer masks --------------------------------------------------------------------------------------------

    public bool CanAddMask(Layer layer, bool hideAll = false) =>
        layer.Mask == null && !PixelsLocked(layer) &&
        (hideAll || document.Selection == null || layer.Pixels == null || layer.Matrix.TryInvert(out _));

    /// <summary>A black mask leaves the selection intact. An ordinary mask consumes it as coverage.</summary>
    public void AddMask(Layer layer, bool hideAll = false, bool activateLayer = true)
    {
        if (!CanAddMask(layer, hideAll)) return;
        var usesSelection = !hideAll && document.Selection != null;
        Apply("Add Layer Mask", () =>
        {
            if (layer.Pixels == null)
                layer.Mask = usesSelection ? Pixels.Clone(document.Selection!) : Pixels.NewLayerMask(document.Width, document.Height, hideAll ? (byte)0 : (byte)255);
            else
                layer.Mask = (usesSelection ? SelectionInLayerSpace(layer) : null) ?? Pixels.NewLayerMask(layer.Pixels.Width, layer.Pixels.Height, hideAll ? (byte)0 : (byte)255);
            layer.MaskEnabled = true;
            layer.MaskDensity = 1; layer.MaskFeather = 0;
            layer.MaskLinked = true; layer.MaskFollowsWarp = !layer.HasWarp; layer.MaskTransform = null; layer.MaskDefault = 0;
            if (usesSelection)
            {
                document.Selection = null;
                if (activateLayer && ActiveLayer != layer) document.SetActive(layer.Id);
            }
        });
        if (!usesSelection || ActiveLayer == layer) EditingMask = true;
        Invalidate(AffectedArea(layer));
        LayersChanged?.Invoke();
        if (usesSelection) SelectionChanged?.Invoke();
    }

    public void DeleteMask(Layer layer)
    {
        if (PixelsLocked(layer) || layer.Mask == null) return;
        Apply("Delete Layer Mask", () => layer.Mask = null);
        EditingMask = false;
        Invalidate(AffectedArea(layer));
        LayersChanged?.Invoke();
    }

    /// <summary>Burns the mask into the layer's alpha and removes it.</summary>
    public void ApplyMask(Layer layer)
    {
        if (PixelsLocked(layer) || EffectiveLocks(layer).HasFlag(LayerLocks.Transparency) || layer.Mask == null || layer.Pixels == null) return;
        if (layer.IsSmartObject) throw new InvalidOperationException("Rasterize the smart object before applying its mask. Keep the mask editable otherwise.");
        if (layer.FilterSource != null || layer.Shape != null || layer.Text != null) throw new InvalidOperationException("Rasterize the live layer before applying its mask. Keep the mask editable otherwise.");
        Apply("Apply Layer Mask", () =>
        {
            var pixels = Pixels.Clone(layer.Pixels);
            using (var canvas = new SKCanvas(pixels))
            using (var paint = new SKPaint { BlendMode = SKBlendMode.DstIn })
                canvas.DrawBitmap(layer.AlignedRasterMask(ignoreDisabled: true)!, new SKRect(0, 0, pixels.Width, pixels.Height), paint);
            layer.Pixels = pixels;
            layer.Mask = null;
        });
        EditingMask = false;
        Invalidate(AffectedArea(layer));
        LayersChanged?.Invoke();
    }

    public void SetMaskEnabled(Layer layer, bool enabled)
    {
        if (IsLocked(layer) || layer.Mask == null || layer.MaskEnabled == enabled) return;
        Apply(enabled ? "Enable Layer Mask" : "Disable Layer Mask", () => layer.MaskEnabled = enabled);
        Invalidate(AffectedArea(layer));
        LayersChanged?.Invoke();
    }

    public void SetMaskLinked(Layer layer, bool linked)
    {
        if (IsLocked(layer) || layer.Mask == null || layer.MaskLinked == linked) return;
        var matrix = layer.MaskMatrix;
        if (linked && layer.Pixels != null && !layer.Transform.Matrix(1, 1).TryInvert(out _)) return;
        Apply(linked ? "Link Layer Mask" : "Unlink Layer Mask", () =>
        {
            layer.MaskLinked = linked;
            layer.PlaceMask(matrix);
        });
        Invalidate(AffectedArea(layer));
        LayersChanged?.Invoke();
    }

    /// <summary>The document selection resampled into a layer's own pixel grid.</summary>
    public SKBitmap? SelectionInLayerSpace(Layer layer)
    {
        if (document.Selection == null || layer.Pixels == null) return null;
        var mask = Pixels.NewMask(layer.Pixels.Width, layer.Pixels.Height);
        if (!layer.Matrix.TryInvert(out var inverse)) return mask;
        using var canvas = new SKCanvas(mask);
        canvas.SetMatrix(in inverse);
        canvas.DrawImage(Pixels.ImageOf(document.Selection), 0, 0, DocumentRenderer.SamplingFor(inverse));
        return mask;
    }
}

public enum LayerDrop { Above, Below, Into }
