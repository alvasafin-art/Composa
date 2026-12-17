using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed partial class LayersPanel
{
    private readonly ConditionalWeakTable<EditorSession, Dictionary<Guid, bool>> artboardExpansion = new();
    private Dictionary<Guid, bool> ArtboardExpansion => artboardExpansion.GetOrCreateValue(session!);

    private bool ArtboardIsExpanded(Guid id) => IsFiltering || ArtboardExpansion.GetValueOrDefault(id);
    private bool IsActiveBoard(Guid? id) => session?.ActiveArtboard?.Id == id;

    private sealed record ArtboardHeader(Border Row, Grid Grid, Button Toggle, TextBlock Name);

    private void ArtboardTargetChanged(SKPointI _)
    {
        EndRowDrag();
        ClearEffectDrop();
        effectDrag = null;
        thumbnailTarget = null;
        eyeSwipe = null;
        RevealActiveLayer();
    }

    private Layer? ActivateLayer(Entry entry)
    {
        if (session is not { } current) return null;
        if (!IsActiveBoard(entry.BoardId))
        {
            finishRename?.Invoke(true);
            if (entry.BoardId is not { } board || !current.SelectArtboard(board)) return null;
        }
        var layer = current.Document.Find(entry.Layer.Id);
        if (layer != null && !current.Document.SelectedLayerIds.Contains(layer.Id))
            current.SelectLayer(layer.Id);
        return layer;
    }

    private void RefreshArtboardHeader(ArtboardEntry entry, RowHost host)
    {
        var board = entry.Board;
        var active = IsActiveBoard(board.Id);
        var selected = active && session?.ActiveLayer == null;
        var expanded = ArtboardIsExpanded(board.Id);
        var state = (board.Name, expanded, active, selected);
        if (host.Header is { } existing && host.ArtboardState is { } old)
        {
            existing.Row.Tag = board;
            if (old.Name != board.Name)
            {
                existing.Name.Text = board.Name;
                ToolTip.SetTip(existing.Name, board.Name);
                AutomationProperties.SetName(existing.Row, board.Name);
            }
            if (old.Expanded != expanded) ConfigureToggle(existing.Toggle, expanded);
            existing.Toggle.IsEnabled = !IsFiltering;
            if (old.Active != active) existing.Grid.Children[1] = ArtboardIcon(active);
            if (old.Active != active || old.Selected != selected)
                existing.Row.Background = selected ? Palette.Selected : active ? Palette.PanelRaised : Brushes.Transparent;
            host.ArtboardState = state;
            return;
        }
        host.ArtboardState = state;

        var toggle = new Button
        {
            Name = "ArtboardExpansion", Classes = { "flat" }, Width = 24, Height = 28,
            MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), IsEnabled = !IsFiltering,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
        };
        ConfigureToggle(toggle, expanded);
        toggle.Click += (_, _) => { var id = entry.Board.Id; ArtboardExpansion[id] = !ArtboardIsExpanded(id); Rebuild(); };

        var icon = ArtboardIcon(active);
        var name = Ui.Label(board.Name, size: 13);
        name.FontWeight = FontWeight.SemiBold;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(name, board.Name);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*") };
        grid.Children.Add(toggle);
        grid.Children.Add(icon);
        Grid.SetColumn(name, 2); grid.Children.Add(name);
        var header = new Border
        {
            Name = "ArtboardLayerRow", Tag = board, Focusable = true, MinHeight = 35,
            Margin = new Thickness(6, 1), Padding = new Thickness(3, 0, 8, 0),
            Background = selected ? Palette.Selected : active ? Palette.PanelRaised : Brushes.Transparent, Child = grid
        };
        DockRow.EnableHover(header);
        AutomationProperties.SetName(header, board.Name);
        if (compactList)
        {
            name.IsVisible = false;
            header.Padding = default;
            ToolTip.SetTip(header, board.Name);
        }
        header.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(header).Properties.IsLeftButtonPressed ||
                e.Source is Button || (e.Source as Visual)?.FindAncestorOfType<Button>() != null) return;
            SelectBoard();
            e.Handled = true;
        };
        header.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || e.Source != header) return;
            SelectBoard();
            e.Handled = true;
        };
        host.Child = header;
        host.Header = new(header, grid, toggle, name);

        void SelectBoard()
        {
            if (session is not { } current) return;
            finishRename?.Invoke(true);
            current.FocusArtboard(entry.Board.Id);
        }
    }

    private static void ConfigureToggle(Button toggle, bool expanded)
    {
        toggle.Content = Icons.Create(expanded ? Icons.ChevronDown : Icons.ChevronRight, 13, Palette.Secondary);
        var label = Locale.T(expanded ? "Collapse artboard" : "Expand artboard");
        AutomationProperties.SetName(toggle, label);
        ToolTip.SetTip(toggle, label);
    }

    private static Control ArtboardIcon(bool active)
    {
        var icon = Icons.Create(Icons.Artboard, 15, active ? Palette.Accent : Palette.Secondary);
        icon.Margin = new Thickness(2, 0, 8, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 1);
        return icon;
    }

    private static void AddArtboardIndent(Grid grid) => grid.Children.Add(new Border
    {
        Width = 1, Margin = new Thickness(5, -3, 0, -3),
        HorizontalAlignment = HorizontalAlignment.Left, Background = Palette.Secondary, Opacity = 0.24,
        IsHitTestVisible = false
    });

    private Border BuildInactiveArtboardLayer(Entry entry, Appearance state, RowHost host)
    {
        var dim = !state.Visible || !state.ParentVisible;
        var eye = VisibilityButton(!dim);
        eye.Click += (_, _) =>
        {
            if (ActivateLayer(entry) is { } layer) session?.SetVisible(layer, !layer.Visible);
        };
        host.Eye = eye;
        var contents = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, Opacity = dim ? 0.45 : 1,
            Margin = new Thickness(LayerIndent(entry.Depth), 0, 0, 0)
        };
        if (state.Clipped) contents.Children.Add(Icons.Create(Icons.ClipArrow, 13, Palette.Secondary));
        if (entry.Layer.IsGroup)
        {
            var expand = new Button
            {
                Classes = { "flat" }, Width = 24, Height = 28, MinWidth = 0, MinHeight = 0,
                Padding = default, IsEnabled = !IsFiltering,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                Content = Icons.Create(state.Collapsed && !IsFiltering ? Icons.ChevronRight : Icons.ChevronDown, 13, Palette.Secondary)
            };
            expand.Click += (_, _) => { entry.Layer.Collapsed = !entry.Layer.Collapsed; Rebuild(); };
            contents.Children.Add(expand);
            contents.Children.Add(Icons.Create(Icons.Folder, 18));
        }
        else if (entry.Layer.IsAdjustment) contents.Children.Add(Thumb(Icons.Create(Icons.Adjust, 18), false));
        else if (entry.Layer.Pixels != null)
            contents.Children.Add(WithLayerType(Thumb(new Image { Source = state.Pixels, Stretch = Stretch.Uniform }, false), state));
        if (state.Mask != null)
            contents.Children.Add(Thumb(new Image { Source = state.Mask, Stretch = Stretch.Uniform, Opacity = state.MaskEnabled ? 1 : 0.35 }, false, mask: true));

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(entry.BoardId != null ? "14,Auto,*,Auto,Auto" : "0,Auto,*,Auto,Auto") };
        Grid.SetColumn(contents, 1); grid.Children.Add(contents);
        AddGroupGuide(grid, entry.Depth);
        var caption = Ui.Label(state.Name, size: 13);
        caption.Name = "LayerName";
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        caption.Margin = new Thickness(9, 0, 0, 0);
        caption.VerticalAlignment = VerticalAlignment.Center;
        StyleCaption(caption, state);
        ToolTip.SetTip(caption, state.Name);
        Grid.SetColumn(caption, 2); grid.Children.Add(caption);
        AddLayerStatus(grid, state);
        AddArtboardIndent(grid);
        if (state.ColorLabel != LayerColorLabel.None) grid.Children.Add(LayerColorMarker(state.ColorLabel, 14));
        // The caption is separate so it can trim against the width of the dock.
        host.Contents = null;
        var row = new Border
        {
            Tag = entry.Layer, Child = grid, Background = Brushes.Transparent, Focusable = true, MinHeight = 36,
            Margin = new Thickness(6, 0), Padding = new Thickness(8, 4, 10, 4)
        };
        AddLayerActions(row, grid, entry, state, eye);
        DockRow.EnableHover(row);
        row.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed ||
                e.Source is Button || (e.Source as Visual)?.FindAncestorOfType<Button>() != null) return;
            ActivateLayer(entry);
            e.Handled = true;
        };
        SetRowContext(row, entry, maskOnly: false);
        return row;
    }
}
