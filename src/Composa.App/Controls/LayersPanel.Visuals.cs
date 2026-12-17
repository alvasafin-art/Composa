using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.Model;

namespace Composa.App.Controls;

public sealed partial class LayersPanel
{
    // Keep a usable name and rename field even in deeply nested, masked artwork.
    private static double LayerIndent(int depth) => Math.Min(6, depth) * 14;

    private static void StyleCaption(TextBlock name, Appearance state)
    {
        name.FontWeight = state.Selected ? FontWeight.SemiBold : FontWeight.Normal;
        name.Foreground = !state.Visible || !state.ParentVisible
            ? state.Selected ? Palette.Secondary : Palette.Weak
            : state.Active ? Palette.Foreground : Palette.Subheading;
    }

    private static void AddGroupGuide(Grid row, int depth)
    {
        if (depth <= 0) return;
        var guide = new Border
        {
            Background = Palette.Rule, Width = 1, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(LayerIndent(depth) - 8, -4, 0, -4)
        };
        Grid.SetColumn(guide, 1);
        row.Children.Add(guide);
    }

    private static void SelectLayerDetail(Border row, bool selected)
    {
        DockRow.Select(row, selected);
        if (row.Child is not Grid grid || grid.Children[1] is not TextBlock caption) return;
        caption.Foreground = selected ? Palette.Foreground : caption.Tag is false ? Palette.Weak : Palette.Secondary;
    }

    private static void AddActiveMarker(Grid row, Appearance state, RowHost host, bool compact)
    {
        var mark = new Border
        {
            Name = "ActiveLayerMarker", Width = 3, Height = 20, CornerRadius = new CornerRadius(2),
            Background = Palette.ActiveIndicator, IsHitTestVisible = false, IsVisible = state.Active,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(compact ? 0 : -8, 0, 0, 0)
        };
        host.ActiveMarker = mark;
        row.Children.Add(mark);
    }

    // Leave pointer events on the original thumbnail for double-click and Ctrl-click.
    private static Control WithLayerType(Border thumb, Appearance state)
    {
        if (state.Gradient || !(state.Text || state.Vector || state.SmartObject)) return thumb;
        var icon = state.SmartObject ? state.Link == null ? EmbeddedObject : Icons.Link
            : state.Text ? Icons.Text : Icons.Shape;
        var badge = new Border
        {
            Name = state.SmartObject ? "SmartObjectBadge" : state.Text ? "TextLayerBadge" : "VectorLayerBadge",
            Width = 14, Height = 14, Margin = new Thickness(0, 0, -2, -1),
            Background = Palette.Panel, CornerRadius = new CornerRadius(3), IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Child = Icons.Create(icon, 12, Palette.IconForeground)
        };
        AutomationProperties.SetName(badge, Locale.T(state.SmartObject ? "Smart object" : state.Text ? "Text" : "Shape"));
        return new Panel { Children = { thumb, badge } };
    }

    private void AddLayerActions(Border row, Grid grid, Entry entry, Appearance state, Button eye)
    {
        eye.Name = "LayerVisibilityAction";
        eye.HorizontalAlignment = HorizontalAlignment.Right;
        AutomationProperties.SetName(eye, Locale.T("Show or hide (drag down the column to swipe, Alt-click to show only this layer)"));
        var locked = state.Locks != LayerLocks.None;
        var toggle = Ui.IconButton(CompactLock, locked ? "Unlock All" : "Lock All", () =>
        {
            var layer = state.ActiveBoard ? entry.Layer : ActivateLayer(entry);
            if (layer != null && session?.Document.Find(layer.Id) == layer)
                session.SetLayerLocks(layer, layer.Locks == LayerLocks.None ? LayerLocks.All : LayerLocks.None);
        }, 15);
        toggle.Name = "LayerLockAction";
        toggle.Width = toggle.Height = VisibilityButtonSize;
        toggle.MinHeight = toggle.MinWidth = 0;
        toggle.Padding = default;
        toggle.CornerRadius = Palette.FieldRadius;
        var actions = Ui.Row(0, toggle, eye);
        Grid.SetColumn(actions, 4);
        grid.Children.Add(actions);
        var status = grid.Children.FirstOrDefault(c => Grid.GetColumn(c) == 3);
        void ShowActions(bool hover)
        {
            var show = !state.Renaming && (hover || actions.IsKeyboardFocusWithin);
            if (status != null) status.IsVisible = !show;
            toggle.IsVisible = show;
            eye.IsVisible = show || !entry.Layer.Visible;
        }
        ShowActions(false);
        row.PointerEntered += (_, _) => ShowActions(true);
        row.PointerExited += (_, _) => ShowActions(false);
        actions.GotFocus += (_, _) => ShowActions(row.IsPointerOver);
        actions.LostFocus += (_, _) => ShowActions(row.IsPointerOver);
    }

    private static void AddLayerStatus(Grid grid, Appearance state)
    {
        if (state.Locks == LayerLocks.None && !state.VectorMask) return;
        var status = Ui.Row(3);
        status.Margin = new Thickness(5, 0, 0, 0);
        void Symbol(string name, Icons.Icon glyph, string text)
        {
            var icon = new Border
            {
                Name = name, Width = 16, Height = 20, Background = Avalonia.Media.Brushes.Transparent,
                Child = Icons.Create(glyph, 15, Palette.Secondary)
            };
            AutomationProperties.SetName(icon, text);
            ToolTip.SetTip(icon, text);
            status.Children.Add(icon);
        }
        if (state.VectorMask) Symbol("VectorMaskBadge", Icons.Mask, Locale.T("[vector mask]"));
        if (state.Locks != LayerLocks.None)
        {
            var names = string.Join(", ", state.Locks.ToString().Split(", ").Select(Locale.T));
            Symbol("LayerLockBadge", CompactLock, string.Format(Locale.T("Locked: {0}"), names));
        }
        Grid.SetColumn(status, 3);
        grid.Children.Add(status);
    }
}
