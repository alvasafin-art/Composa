using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Composa.ColorManagement;
using Composa.IO;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed partial class LayersPanel
{
    // The collection contains filtered display order, including off-screen items. Only realized
    // entries own controls. Undo restores new Layer objects with the same document IDs.
    private abstract class ListEntry
    {
        internal long Seen;
        internal bool InList;
        internal RowHost? Host;
    }

    private sealed class Entry(Layer layer, Guid? boardId) : ListEntry
    {
        internal Layer Layer = layer;
        internal readonly Guid? BoardId = boardId;
        internal int Depth;
        internal bool ParentVisible;
    }

    private sealed class ArtboardEntry(Artboard board) : ListEntry
    {
        internal Artboard Board = board;
    }

    private sealed class RowHost : Decorator
    {
        internal bool Compact;
        internal (string Name, bool Expanded, bool Active, bool Selected)? ArtboardState;
        internal ArtboardHeader? Header;
        internal Border? Main;
        internal Appearance? Shown;
        internal FilterPreview? Preview;
        internal Button? Eye;
        internal Control? Contents;
        internal Border? ActiveMarker;
        internal TextBlock? LayerCaption;
        internal Border? PixelThumb;
        internal Border? MaskThumb;
        internal Border? FilterMaskThumb;
    }

    private sealed record FilterPreview(object Pixels, object Source, object Mask, int PadX, int PadY,
        double X, double Y, byte Outside, SKMatrix MaskMatrix, SKMatrix Frame, RgbProfile Profile, Bitmap Image);

    private readonly record struct Appearance(Composa.Editing.EditorSession Session, Layer? CommandOwner, LayerKind Kind, string Name, string? Tags, LayerColorLabel ColorLabel, LayerLocks Locks, int Depth,
        bool ParentVisible, bool Visible, bool Collapsed, bool FilteredGroup, bool Clipped, bool Live, bool VectorMask, bool Gradient,
        bool ActiveBoard, bool Selected, bool ActivePixels, bool ActiveMask, bool ActiveFilterMask, bool Renaming,
        bool HasPixels, bool HasMask, Bitmap? Pixels, Bitmap? Mask, bool MaskEnabled, bool MaskLinked, bool SmartObject, SmartObjectLink? Link,
        LinkedSourceStatus? LinkStatus, LayerEffects? Effects, int? SelectedEffect, SmartFilter[] Filters,
        bool HasFilterMask, Bitmap? FilterMask, bool FilterMaskEnabled, Guid? SelectedFilter = null,
        bool Active = false, bool Text = false, bool Vector = false);

    private readonly AvaloniaList<ListEntry> entries = [];
    private readonly Dictionary<(Guid? Board, Guid Layer), Entry> entriesById = [];
    private readonly Dictionary<Guid, ArtboardEntry> artboardEntries = [];
    private readonly List<ListEntry> desired = [];
    private readonly HashSet<ListEntry> realized = [];
    private long listVersion;

    // A short search or scroll often brings back the same raster rows. Keep a bounded
    // set of detached presenters and revalidate each one against its layer on a model change.
    private const int RecentRowLimit = 32;
    private sealed record RecentRow(Layer Layer, Entry Entry, RowHost Host);
    private readonly Dictionary<Layer, LinkedListNode<RecentRow>> recentRows = [];
    private readonly LinkedList<RecentRow> recentOrder = new();

    private void ForgetRecentRows()
    {
        recentRows.Clear();
        recentOrder.Clear();
    }

    private void RememberRow(Entry entry, RowHost host)
    {
        var layer = entry.Layer;
        if (host.Compact || session == null || host.Shown is not { Renaming: false } state || state.Session != session ||
            layer.Kind != LayerKind.Raster || layer.IsLive || layer.Mask != null || layer.Effects != null ||
            host.Main == null || host.Main.ContextFlyout is MenuFlyout { IsOpen: true } || !ReferenceEquals(host.Child, host.Main) ||
            TopLevel.GetTopLevel(this) == null || !ReferenceEquals(session.Document.Find(layer.Id), layer)) return;
        if (recentRows.Remove(layer, out var previous)) recentOrder.Remove(previous);
        recentRows.Add(layer, recentOrder.AddLast(new RecentRow(layer, entry, host)));
        if (recentOrder.Count <= RecentRowLimit) return;
        var oldest = recentOrder.First!;
        recentRows.Remove(oldest.Value.Layer);
        recentOrder.RemoveFirst();
    }

    private void RestoreRow(Entry entry, RowHost host)
    {
        if (!recentRows.Remove(entry.Layer, out var cached)) return;
        recentOrder.Remove(cached);
        var old = cached.Value.Host;
        if (cached.Value.Entry != entry || old == host || old.Main == null) return;
        old.Child = null;
        host.Shown = old.Shown;
        host.Child = host.Main = old.Main;
        host.Eye = old.Eye;
        host.Contents = old.Contents;
        host.ActiveMarker = old.ActiveMarker;
        host.LayerCaption = old.LayerCaption;
        host.PixelThumb = old.PixelThumb;
        old.Main = null;
        old.Shown = null;
        old.Eye = null;
        old.Contents = null;
        old.ActiveMarker = null;
        old.LayerCaption = null;
        old.PixelThumb = null;
    }

    private void InitializeRows()
    {
        DetachedFromVisualTree += (_, _) => ForgetRecentRows();
        rows.ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel { CacheLength = 0.25 });
        rows.ItemTemplate = new FuncDataTemplate<ListEntry>((item, _) =>
        {
            if (item == null) return null;
            var host = new RowHost();
            host.AttachedToVisualTree += (_, _) =>
            {
                item.Host = host;
                realized.Add(item);
                if (item is Entry entry && IsActiveBoard(entry.BoardId)) RestoreRow(entry, host);
                RefreshEntry(item, host);
                if (item is Entry active && IsActiveBoard(active.BoardId) && host.Main != null) rowFor[active.Layer.Id] = host.Main;
            };
            host.DetachedFromVisualTree += (_, _) =>
            {
                if (item.Host != host) return;
                item.Host = null;
                realized.Remove(item);
                if (item is not Entry entry) return;
                if (IsActiveBoard(entry.BoardId)) RememberRow(entry, host);
                if (rowFor.GetValueOrDefault(entry.Layer.Id) == host.Main) rowFor.Remove(entry.Layer.Id);
            };
            return host;
        });
        rows.ItemsSource = entries;
    }

    private void RefreshRows()
    {
        PrepareFilter();
        UpdateCompactFilter();
        desired.Clear();
        listVersion++;
        if (session?.ActiveArtboard is { } active)
        {
            foreach (var surface in session.Pasteboards.Reverse())
                Collect(surface.Contents.Layers, surface.Id, 0, true);
            if (!active.IsPasteboard) ArtboardExpansion.TryAdd(active.Id, true);
            foreach (var board in session.Pasteboards.Where(b => b.Contents.Layers.Count == 0).Concat(session.Artboards))
            {
                if (!artboardEntries.TryGetValue(board.Id, out var header))
                    artboardEntries.Add(board.Id, header = new(board));
                header.Board = board;
                header.Seen = listVersion;
                desired.Add(header);
                if (ArtboardIsExpanded(board.Id)) Collect(board.Contents.Layers, board.Id, 0, true);
            }
        }
        else if (session != null) Collect(session.Document.Layers, null, 0, true);

        // Remove contiguous hidden/deleted ranges before moving survivors. A plain edit or
        // selection change leaves the items collection and scroll position alone.
        if (entries.Count != desired.Count || !entries.SequenceEqual(desired))
        {
            for (var end = entries.Count; end > 0;)
            {
                var start = end;
                while (start > 0 && entries[start - 1].Seen != listVersion)
                {
                    var removed = entries[--start];
                    removed.InList = false;
                    if (removed is Entry layer) entriesById.Remove((layer.BoardId, layer.Layer.Id));
                    else if (removed is ArtboardEntry header) artboardEntries.Remove(header.Board.Id);
                }
                if (start < end) entries.RemoveRange(start, end - start);
                end = start - 1;
            }
            for (var i = 0; i < desired.Count; i++)
            {
                if (i < entries.Count && entries[i] == desired[i]) continue;
                if (!desired[i].InList)
                {
                    var end = i + 1;
                    while (end < desired.Count && !desired[end].InList) end++;
                    entries.InsertRange(i, desired.GetRange(i, end - i));
                    for (var added = i; added < end; added++) desired[added].InList = true;
                    i = end - 1;
                }
                else
                {
                    var from = entries.IndexOf(desired[i]);
                    var count = 1;
                    while (from + count < entries.Count && i + count < desired.Count && entries[from + count] == desired[i + count]) count++;
                    entries.MoveRange(from, count, i);
                    i += count - 1;
                }
            }
        }
        foreach (var entry in desired)
            if (entry.Host is { } host) RefreshEntry(entry, host);
    }

    private void RefreshEntry(ListEntry entry, RowHost host)
    {
        if (host.Compact != compactList)
        {
            host.Compact = compactList;
            host.Shown = null;
            host.Header = null;
            host.Eye = null;
            host.Contents = null;
        }
        if (entry is ArtboardEntry board) RefreshArtboardHeader(board, host);
        else if (entry is Entry layer) RefreshHost(layer, host);
    }

    private Appearance WithSelection(Entry entry, Appearance state)
    {
        var current = session!;
        var layer = entry.Layer;
        var active = state.ActiveBoard && layer.Id == current.Document.ActiveLayerId;
        var selected = state.ActiveBoard && current.Document.SelectedLayerIds.Contains(layer.Id);
        var mask = active && current.IsEditingMask;
        var filterMask = active && current.IsEditingSmartFilterMask;
        return state with
        {
            Selected = selected,
            Active = active,
            ActivePixels = layer.IsAdjustment ? selected && !current.IsEditingMask : active && !mask,
            ActiveMask = mask && !filterMask,
            ActiveFilterMask = filterMask,
            SelectedFilter = active ? current.SelectedFilterBlending?.FilterId : null,
            SelectedEffect = state.ActiveBoard && current.SelectedEffect is { } effect && effect.LayerId == layer.Id ? layer.Effects?.IndexOf(effect.Kind, current.SelectedEffectIndex) : null
        };
    }

    private void RefreshRowSelection()
    {
        RefreshFilterStatus();
        if (session == null) return;
        foreach (var item in realized)
        {
            var host = item.Host!;
            if (item is ArtboardEntry board) RefreshArtboardHeader(board, host);
            else if (item is Entry entry && host.Shown is { ActiveBoard: true } shown)
            {
                var state = WithSelection(entry, shown);
                if (shown != state) ApplySelection(host, shown, state);
            }
        }
    }

    private static void ApplySelection(RowHost host, Appearance previous, Appearance state)
    {
        host.Shown = state;
        if (previous.Selected != state.Selected) DockRow.Select(host.Main!, state.Selected);
        if (host.LayerCaption != null && (previous.Active != state.Active || previous.Selected != state.Selected))
            StyleCaption(host.LayerCaption, state);
        if (previous.Active != state.Active && host.ActiveMarker != null) host.ActiveMarker.IsVisible = state.Active;
        if (previous.ActivePixels != state.ActivePixels && host.PixelThumb is { } pixels) SetThumbnailHighlight(pixels, state.ActivePixels);
        if (previous.ActiveMask != state.ActiveMask && host.MaskThumb is { } mask) SetThumbnailHighlight(mask, state.ActiveMask, mask: true);
        if (previous.ActiveFilterMask != state.ActiveFilterMask && host.FilterMaskThumb is { } filterMask)
            SetThumbnailHighlight(filterMask, state.ActiveFilterMask, mask: true);
        if (previous.SelectedEffect != state.SelectedEffect && host.Child is StackPanel subRows)
            foreach (var child in subRows.Children)
                if (child is Border { Tag: ValueTuple<Layer, LayerEffectKind>, DataContext: int index } row)
                    SelectLayerDetail(row, index == state.SelectedEffect);
        if (previous.SelectedFilter != state.SelectedFilter && host.Child is StackPanel filters)
            foreach (var child in filters.Children)
                if (child is Border { Tag: ValueTuple<Layer, SmartFilter> pair } filter)
                    SelectLayerDetail(filter, pair.Item2.Id == state.SelectedFilter);
    }

    private void Collect(List<Layer> layers, Guid? boardId, int depth, bool parentVisible)
    {
        for (var i = layers.Count - 1; i >= 0; i--)
        {
            var layer = layers[i];
            var key = (boardId, layer.Id);
            if (filterRows != null && !filterRows.Contains(key)) continue;
            if (!entriesById.TryGetValue(key, out var entry))
            {
                entry = recentRows.TryGetValue(layer, out var cached) && cached.Value.Entry.BoardId == boardId
                    ? cached.Value.Entry : new(layer, boardId);
                entriesById.Add(key, entry);
            }
            entry.Layer = layer;
            entry.Depth = depth;
            entry.ParentVisible = parentVisible;
            entry.Seen = listVersion;
            desired.Add(entry);
            if (layer.IsGroup && (!layer.Collapsed || IsFiltering))
                Collect(layer.Children, boardId, depth + 1, parentVisible && layer.Visible);
        }
    }

    private void RefreshHost(Entry entry, RowHost host)
    {
        if (session == null) return;
        var layer = entry.Layer;
        var activeBoard = IsActiveBoard(entry.BoardId);
        var preview = activeBoard ? PreviewImage(layer, host) : layer.Pixels is { } pixels ? Thumbnail(pixels) : null;
        var tags = layer.Tags.Count == 0 ? null : string.Join(", ", layer.Tags.Order(StringComparer.OrdinalIgnoreCase));
        // The base row resolves commands through its stable entry. Effect/filter children
        // and an open rename editor capture the layer they were created for.
        var owner = layer.Effects is { IsEmpty: false } || layer.SmartFilters.Length > 0 || renaming == layer.Id ? layer : null;
        var state = WithSelection(entry, new Appearance(session, owner, layer.Kind, layer.Name, tags, layer.ColorLabel, layer.Locks, entry.Depth, entry.ParentVisible, layer.Visible,
            layer.Collapsed, layer.IsGroup && IsFiltering, layer.Clipped, layer.IsLive, layer.VectorMask != null, layer.PlacedGradient != null, activeBoard,
            false, false, false, false, activeBoard && renaming == layer.Id, layer.Pixels != null, layer.Mask != null,
            preview, layer.Mask is {} mask ? Thumbnail(mask) : null, layer.MaskEnabled,
            layer.MaskLinked, layer.IsSmartObject, layer.SmartObject?.Link, layer.SmartObject?.Link != null ? LinkedSourceStatus?.Invoke(layer) : null,
            layer.Effects, null, layer.SmartFilters, layer.SmartFilterMask != null,
            layer.SmartFilterMask is {} filterMask ? Thumbnail(filterMask) : null, layer.SmartFilterMaskEnabled,
            Text: layer.Text != null, Vector: layer.Shape != null));
        if (host.Main is {} existing && !ReferenceEquals(existing.Tag, layer))
        {
            if (existing.ContextFlyout is MenuFlyout { IsOpen: true } menu) menu.Hide();
            existing.Tag = layer;
        }
        if (host.Shown == state) return;
        var previous = host.Shown;
        if (!compactList && previous is { } thumbnails && state.ActiveBoard && !state.Renaming && thumbnails with
            { Pixels = state.Pixels, Mask = state.Mask, FilterMask = state.FilterMask } == state)
        {
            if (host.PixelThumb?.Child is Image pixelImage) pixelImage.Source = state.Pixels;
            if (host.MaskThumb?.Child is Border { Child: Image maskImage }) maskImage.Source = state.Mask;
            if (host.FilterMaskThumb?.Child is Border { Child: Image filterImage }) filterImage.Source = state.FilterMask;
            host.Shown = state;
            return;
        }
        if (previous is { } selection && state.ActiveBoard && selection with
            {
                Selected = state.Selected, Active = state.Active, ActivePixels = state.ActivePixels, ActiveMask = state.ActiveMask,
                ActiveFilterMask = state.ActiveFilterMask, SelectedEffect = state.SelectedEffect, SelectedFilter = state.SelectedFilter
            } == state)
        {
            ApplySelection(host, selection, state);
            return;
        }
        host.Shown = state;
        if (previous is { } shown && !state.Renaming && host.Main is { } row &&
            host.Eye is { } eye && host.Contents is { } content &&
            shown with { Visible = state.Visible, ParentVisible = state.ParentVisible } == state)
        {
            if (row.ContextFlyout is MenuFlyout { IsOpen: true } menu) menu.Hide();
            var visible = state.Visible && state.ParentVisible;
            if ((shown.Visible && shown.ParentVisible) != visible) eye.Content = EyeIcon(visible);
            eye.IsVisible = !state.Visible || row.IsPointerOver || eye.IsKeyboardFocusWithin;
            var opacity = visible ? 1 : 0.45;
            content.Opacity = opacity;
            if (host.LayerCaption != null) StyleCaption(host.LayerCaption, state);
            if (host.Child is StackPanel subRows)
                foreach (var child in subRows.Children)
                    if (child is Border { Tag: ValueTuple<Layer, LayerEffectKind> or ValueTuple<Layer, SmartFilter>, Child: { } effectContent })
                        effectContent.Opacity = opacity;
            return;
        }
        if (!activeBoard && rowFor.GetValueOrDefault(layer.Id) == host.Main) rowFor.Remove(layer.Id);
        host.PixelThumb = host.MaskThumb = host.FilterMaskThumb = null;
        host.ActiveMarker = null;
        host.LayerCaption = null;
        var main = compactList ? BuildCompactRow(entry, state, host) : BuildRow(entry, state, host);
        host.Main = main;
        if (activeBoard) rowFor[layer.Id] = main;
        if (compactList || !activeBoard || layer.Effects is not { IsEmpty: false } && layer.SmartFilters.Length == 0)
        {
            host.Child = main;
            return;
        }
        var group = new StackPanel { Children = { main } };
        if (layer.Effects is { } effects)
        {
            var entries = effects.Entries;
            for (int i = 0; i < entries.Length; i++)
                group.Children.Add(BuildEffectRow(layer, entries[i].Kinds.Single(), i, entry.Depth, entry.ParentVisible && layer.Visible));
        }
        for (var i = layer.SmartFilters.Length - 1; i >= 0; i--)
            group.Children.Add(BuildSmartFilterRow(layer, i, entry, host));
        host.Child = group;
    }

    private Bitmap? PreviewImage(Layer layer, RowHost host)
    {
        if (layer.Pixels == null) { host.Preview = null; return null; }
        if (layer.HasWarp) return WarpThumbnail(layer, host);
        var appearance = layer;
        if (!appearance.HasSmartFilterMask) { host.Preview = null; return Thumbnail(appearance.Pixels!); }

        // In-place dabs replace the thumbnail generation in Pixels.Invalidated. Use its
        // identity here too, including both source planes and the editable filter mask.
        object Generation(SKBitmap bitmap) => Thumbnails.GetValue(bitmap, static _ => new());
        var pixels = Generation(appearance.Pixels!);
        var source = Generation(appearance.FilterSource!);
        var mask = Generation(appearance.SmartFilterMask!);
        var maskMatrix = layer.HasWarp ? layer.SmartFilterMaskMatrix : SKMatrix.Identity;
        var frame = layer.HasWarp ? appearance.Matrix : SKMatrix.Identity;
        if (host.Preview is {} cached && cached.Pixels == pixels && cached.Source == source && cached.Mask == mask
            && cached.X == appearance.SmartFilterMaskX && cached.Y == appearance.SmartFilterMaskY
            && cached.PadX == appearance.FilterPaddingX && cached.PadY == appearance.FilterPaddingY
            && cached.Outside == appearance.SmartFilterMaskDefault && cached.MaskMatrix == maskMatrix && cached.Frame == frame
            && cached.Profile.Equals(displayProfile)) return cached.Image;
        using var small = appearance.RenderFilterPreview(68);
        var image = Ui.ToAvaloniaBitmap(small, 68, displayProfile);
        host.Preview = new(pixels, source, mask, appearance.FilterPaddingX, appearance.FilterPaddingY,
            appearance.SmartFilterMaskX, appearance.SmartFilterMaskY, appearance.SmartFilterMaskDefault, maskMatrix, frame, displayProfile, image);
        return image;
    }

    private Border? LayerRowAt(double y)
    {
        foreach (var row in rowFor.Values)
            if (row.TranslatePoint(default, rows) is {} top && y >= top.Y && y < top.Y + row.Bounds.Height) return row;
        return null;
    }
}
