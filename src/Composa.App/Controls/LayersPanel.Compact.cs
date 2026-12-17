using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.Model;

namespace Composa.App.Controls;

public sealed partial class LayersPanel
{
    private readonly Control panelHeader, panelFooter;
    private readonly Button compactFilter;
    private bool compactList;
    internal Action? RequestFullList { get; set; }

    // Retain the virtualized list, document-specific search, row identities and drag/drop implementation.
    internal void UseCompactList(bool compact)
    {
        if (compactList == compact) return;
        finishRename?.Invoke(true);
        compactList = compact;
        ForgetRecentRows();
        panelHeader.IsVisible = panelFooter.IsVisible = !compact;
        RefreshRows();
    }

    private void UpdateCompactFilter()
    {
        compactFilter.IsVisible = compactList && IsFiltering;
        if (compactList) resetEmptyFilter.IsVisible = false;
    }

    private static readonly Icons.Icon CompactLock = new("M5,10 H19 V21 H5 Z M8,10 V7 A4,4 0 0 1 16,7 V10 M12,14 V17");
    private static readonly Icons.Icon EmbeddedObject = new("M12,2 L22,12 L12,22 L2,12 Z");

    private Border BuildCompactRow(Entry entry, Appearance state, RowHost host)
    {
        var layer = entry.Layer;
        bool hidden = !state.Visible || !state.ParentVisible;
        var grid = new Grid();
        var row = new Border
        {
            Name = "CompactLayerRow", Tag = layer, Focusable = true, Height = 46, Child = grid,
            Margin = new Thickness(2, 1),
            Background = state.Selected ? Palette.Selected : Brushes.Transparent
        };
        DockRow.EnableHover(row);
        AutomationProperties.SetName(row, layer.Name);
        var status = new List<(Icons.Icon Icon, string Text)>();
        if (hidden) status.Add((Icons.EyeOff, "Layer hidden"));
        if (state.Locks != LayerLocks.None) status.Add((CompactLock, "[locked]"));
        if (state.SmartObject) status.Add((state.Link == null ? EmbeddedObject : Icons.Link, "Smart object"));
        else if (state.Text) status.Add((Icons.Text, "Text"));
        else if (state.Vector) status.Add((Icons.Shape, "Shape"));
        if (state.HasMask || state.VectorMask) status.Add((Icons.Mask, "Layer mask"));
        if (state.Effects is { IsEmpty: false }) status.Add((Icons.Effects, "Effects"));
        if (state.Filters.Length > 0) status.Add((Icons.Sliders, "Smart Filters"));
        if (state.Clipped) status.Add((Icons.ClipArrow, "Clipping mask"));

        var preview = new StackPanel { MaxWidth = 235, Spacing = 5 };
        if (state.Pixels != null) preview.Children.Add(new Image { Source = state.Pixels, Height = 68, Stretch = Stretch.Uniform });
        var name = Ui.Label(layer.Name);
        name.TextWrapping = TextWrapping.Wrap;
        preview.Children.Add(name);
        if (status.Count != 0)
        {
            var details = Ui.Label(string.Join(" · ", status.Select(s => Locale.T(s.Text))), Palette.Secondary, 12);
            details.TextWrapping = TextWrapping.Wrap;
            preview.Children.Add(details);
        }
        ToolTip.SetTip(row, preview);

        if (state.Depth > 0)
        {
            for (int i = 0; i < Math.Min(3, state.Depth); ++i)
                grid.Children.Add(new Border
                {
                    Width = 1, Background = Palette.Rule,
                    Margin = new Thickness(5 + 3 * i, 3, 0, 3), HorizontalAlignment = HorizontalAlignment.Left
                });
        }
        if (layer.IsGroup)
        {
            var expand = Ui.IconButton(state.Collapsed && !IsFiltering ? Icons.ChevronRight : Icons.ChevronDown,
                state.Collapsed ? "Expand group" : "Collapse group", () =>
                {
                    entry.Layer.Collapsed = !entry.Layer.Collapsed;
                    Rebuild();
                }, 13);
            expand.Name = "CompactGroupToggle";
            expand.Width = expand.MinWidth = 24;
            expand.Height = 32;
            expand.Padding = default;
            expand.Margin = new Thickness(3, 0, 0, 0);
            expand.HorizontalAlignment = HorizontalAlignment.Left;
            expand.IsEnabled = !IsFiltering;
            grid.Children.Add(expand);
            var folder = Icons.Create(Icons.Folder, 20, Palette.Subheading);
            folder.Margin = new Thickness(14, 0, 0, 0);
            folder.Opacity = hidden ? .4 : 1;
            grid.Children.Add(folder);
        }
        else
        {
            Control label = layer.IsAdjustment ? Icons.Create(Icons.Adjust, 17) :
                state.Pixels != null ? new Image { Source = state.Pixels, Stretch = Stretch.Uniform } :
                Icons.Create(layer.Text != null ? Icons.Text : Icons.Image, 17);
            var thumb = Thumb(label, state.ActivePixels);
            thumb.Width = thumb.Height = 36;
            thumb.CornerRadius = new CornerRadius(4);
            thumb.Margin = new Thickness(Math.Min(state.Depth, 3) * 3, 0, 0, 0);
            thumb.Opacity = hidden ? .4 : 1;
            host.PixelThumb = thumb;
            grid.Children.Add(thumb);
            if (layer.Text is { Text: { Length: > 0 } text })
            {
                // A long line of rendered type often shrinks to a single pixel at this scale.
                // Retain its thumbnail and identify it by the first few graphemes.
                var sample = text.AsSpan().TrimStart();
                if (sample.Length > 0)
                {
                    var end = 0;
                    for (int i = 0; i < 3 && end < sample.Length; i++)
                        end += System.Globalization.StringInfo.GetNextTextElementLength(sample[end..]);
                    var caption = Ui.Label(sample[..end].ToString(), hidden ? Palette.Secondary : Palette.Foreground, 11);
                    caption.TextTrimming = TextTrimming.CharacterEllipsis;
                    caption.MaxLines = 1;
                    grid.Children.Add(new Border
                    {
                        Name = "CompactTextSample", Background = Palette.PanelRaised,
                        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
                        MaxWidth = 39, IsHitTestVisible = false, Padding = new Thickness(3, 0),
                        CornerRadius = new CornerRadius(4), Child = caption
                    });
                }
            }
        }

        // Two high-priority badges are readable even at this width. The tooltip lists every state.
        for (int index = 0; index < Math.Min(2, status.Count); index++)
            grid.Children.Add(new Border
            {
                Name = "CompactLayerBadge", IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = index == 0 ? VerticalAlignment.Bottom : VerticalAlignment.Top,
                Width = 17, Height = 17, CornerRadius = new CornerRadius(5), Background = Palette.PanelRaised,
                Child = Icons.Create(status[index].Icon, 13, Palette.Subheading)
            });

        AddActiveMarker(grid, state, host, compact: true);
        row.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
            if (!IsActiveBoard(entry.BoardId)) { ActivateLayer(entry); e.Handled = true; return; }
            if (e.ClickCount == 2)
            {
                var item = entry.Layer;
                if (item.IsGroup && !IsFiltering) { item.Collapsed = !item.Collapsed; Rebuild(); }
                else if (item.IsSmartObject) EditSmartObjectRequested?.Invoke(item);
                else if (item.Text != null) EditTextRequested?.Invoke(item);
                else if (item.Adjustment != null) EditAdjustmentRequested?.Invoke(item);
                else RequestFullList?.Invoke();
                e.Handled = true;
                return;
            }
            thumbnailTarget = false;
            RowPressed(entry.Layer, row, e);
        };
        row.PointerMoved += (_, e) => RowMoved(e);
        row.PointerReleased += (_, e) => RowReleased(e);
        row.PointerCaptureLost += (_, _) => { if (dragging) EndRowDrag(); };
        SetRowContext(row, entry, maskOnly: false);
        return row;
    }
}
