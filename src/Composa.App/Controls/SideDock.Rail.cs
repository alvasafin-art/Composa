using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Composa.App.Controls;

public sealed partial class SideDock
{
    private const double IconWidth = 40, ListWidth = 66;
    private readonly Dictionary<DockSection, Button> railButtons = [];
    private Border? compactHolder;
    private DockGroup? flyout;
    internal Canvas Overlay { get; } = new() { ClipToBounds = true, Name = "PanelOverlay" };

    // In the split preset Layers and Resources are tabs of the same panel. Leave a
    // companion tab accessible without letting it take over the space we just freed.
    private DockSection? CompactSibling(DockSection panel) => panel.State.TabGroup == null ? null :
        sections.FirstOrDefault(other => other != panel && other.Title == "Layers" &&
            other.State is { Visible: true, Compact: true } && ShareTabs(panel, other));
    private bool InRail(DockSection panel) => !panel.IsEditing && panel.CompactHeight == null &&
        (panel.State.IconOnly || CompactSibling(panel) != null);
    internal bool IsMinimized(DockSection panel) => panel.State.Visible && InRail(panel);
    private static bool CompactList(DockSection panel) => panel.Content is LayersPanel &&
        panel.State is { Visible: true, Compact: true, IconOnly: false };
    internal bool IsFlyout(DockSection section) => flyout?.Active == section;

    internal void SetIconOnly(DockSection section, bool iconOnly, bool wholeColumn = false)
    {
        if (section.IsEditing || section.CompactHeight != null) return;
        foreach (var item in Ordered(section.State.Left).Where(p => p == section || wholeColumn &&
            p.State.Column == section.State.Column && p.State.Visible && p.CompactHeight == null && !p.IsEditing))
            item.State = item.State with { IconOnly = iconOnly };
        if (!iconOnly)
        {
            if (CompactSibling(section) is { } sibling) sibling.State = sibling.State with { Compact = false };
            section.State = section.State with { Collapsed = false };
            MarkActive(section);
        }
        Rebuild();
        LayoutChanged?.Invoke();
    }

    internal void SetCompactLayers(bool compact)
    {
        var layers = Section("Layers");
        layers.State = layers.State with { Compact = compact, IconOnly = false, Visible = true, Collapsed = false };
        if (!compact) MarkActive(layers);
        Rebuild();
        LayoutChanged?.Invoke();
    }

    private double RailWidth(bool left) =>
        (Ordered(left).Any(IsMinimized) ? IconWidth : 0) +
        (Ordered(left).Any(CompactList) ? ListWidth : 0);

    private Grid WithRail(bool left, Grid columnsHost)
    {
        if (RailWidth(left) == 0) return columnsHost;
        var result = new Grid { ColumnDefinitions = new ColumnDefinitions(left ? "*,Auto,Auto" : "Auto,Auto,*") };
        Grid.SetColumn(columnsHost, left ? 0 : 2);
        result.Children.Add(columnsHost);
        var icons = new StackPanel { Spacing = 3, Margin = new Thickness(0, 5) };
        foreach (var section in Ordered(left).Where(IsMinimized))
        {
            var icon = section.Title switch
            {
                "AI Generation" => Icons.AiMark, "Layers" => Icons.Layers, "History" => Icons.Undo,
                "Resources" => Icons.Folder, "Navigator" => Icons.Zoom, "Channels" => Icons.Adjust,
                _ => Icons.Sliders
            };
            var button = Ui.IconButton(icon, section.Title, () =>
            {
                if (IsFlyout(section)) DismissFlyout();
                else Activate(section);
            }, 18);
            button.Name = "DockPanelIcon";
            DockRow.SupportingAction(button);
            button.Tag = section;
            button.Width = button.Height = 34;
            button.MinWidth = button.MinHeight = 0;
            button.Padding = default;
            button.CornerRadius = Palette.FieldRadius;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            button.HorizontalAlignment = HorizontalAlignment.Center;
            button.IsEnabled = !sections.Any(p => p.IsEditing);
            dragHeader(button, section.Title);
            railButtons[section] = button;
            icons.Children.Add(button);
        }
        if (icons.Children.Count > 0)
        {
            var rail = new ScrollViewer
            {
                Name = "DockIconStrip", Background = Palette.Panel, Content = icons,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden
            };
            var frame = new Border
            {
                Name = "DockIconStripFrame", Width = IconWidth, Background = Palette.Panel, BorderBrush = Palette.Divider,
                BorderThickness = left ? new Thickness(1, 0, 0, 0) : new Thickness(0, 0, 1, 0), Child = rail
            };
            Grid.SetColumn(frame, left ? 2 : 0);
            result.Children.Add(frame);
        }
        if (Ordered(left).FirstOrDefault(CompactList) is { } layers)
        {
            var expand = Ui.IconButton(Icons.Layers, "Show full layer list", () => SetCompactLayers(false), 17);
            expand.Name = "ExpandLayers";
            expand.Width = ListWidth - 6;
            expand.Height = 34;
            expand.Padding = default;
            DockRow.SupportingAction(expand);
            dragHeader(expand, layers.Title);
            var body = new Grid { Width = ListWidth, RowDefinitions = new RowDefinitions("Auto,*,Auto") };
            body.Children.Add(expand);
            compactHolder = new Border { Child = layers.Content, ClipToBounds = true };
            Grid.SetRow(compactHolder, 1);
            body.Children.Add(compactHolder);
            var minimize = Ui.IconButton(left ? Icons.ChevronLeft : Icons.ChevronRight, "Minimize to icon", () => SetIconOnly(layers, true));
            minimize.Height = 30;
            minimize.HorizontalAlignment = HorizontalAlignment.Center;
            DockRow.SupportingAction(minimize, Palette.Weak);
            Grid.SetRow(minimize, 2);
            body.Children.Add(minimize);
            body.IsEnabled = !sections.Any(p => p.IsEditing);
            Grid.SetColumn(body, 1);
            result.Children.Add(body);
        }
        return result;
    }

    // The flyout is a non-modal, in-window host. Canvas sampling, selection and reference drops
    // must never dismiss the user's work in progress. Only reparent the existing panel content.
    private void ShowFlyout(DockSection section)
    {
        if (!railButtons.TryGetValue(section, out var button) || !button.IsEnabled) return;
        DismissFlyout(notify: false);
        section.State = section.State with { Collapsed = false };
        flyout = new DockGroup(this, [section], dragHeader);
        button.Background = Palette.Selected;
        var pin = Ui.IconButton(Icons.LayoutColumns, "Pin panel", () => SetIconOnly(section, false));
        var close = Ui.IconButton(Icons.Close, "Close preview panel", () => DismissFlyout());
        pin.Name = "PinDockPanel";
        close.Name = "DismissDockPanel";
        pin.Height = pin.Width = close.Height = close.Width = 28;
        pin.Padding = close.Padding = default;
        DockRow.SupportingAction(pin);
        DockRow.SupportingAction(close);
        var controls = Ui.Row(1, pin, close);
        controls.VerticalAlignment = VerticalAlignment.Center;
        flyout.Header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        Grid.SetColumn(controls, 3);
        flyout.Header.Children.Add(controls);
        var card = new Border
        {
            Name = "DockFlyout", Background = Palette.Panel, BorderBrush = Palette.Edge,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Child = flyout,
            ClipToBounds = true, BoxShadow = Palette.PopupShadow
        };
        card.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || args.Handled) return;
            DismissFlyout();
            button.Focus();
            args.Handled = true;
        };
        Overlay.Children.Add(card);
        PositionFlyout();
        PresentationChanged?.Invoke();
    }

    private void PositionFlyout()
    {
        if (flyout?.Active is not { } section || Overlay.Children.FirstOrDefault() is not Border card) return;
        var button = railButtons[section];
        var start = button.TranslatePoint(default, Overlay) ?? default;
        var area = Overlay.Bounds.Size;
        card.Width = Math.Clamp(area.Width - IconWidth - 20, 1, 334);
        double preferred = Math.Max(section.Title == "AI Generation" ? section.MinimumExpandedHeight : 340, section.State.Height);
        card.Height = Math.Max(1, Math.Min(area.Height - 16, preferred + section.ExtraHeight));
        var x = section.State.Left ? start.X + button.Bounds.Width + 10 : start.X - card.Width - 10;
        Canvas.SetLeft(card, Math.Clamp(x, 8, Math.Max(8, area.Width - card.Width - 8)));
        Canvas.SetTop(card, Math.Clamp(start.Y, 8, Math.Max(8, area.Height - card.Height - 8)));
    }

    internal void DismissFlyout(bool notify = true)
    {
        if (flyout == null) return;
        var section = flyout.Active;
        railButtons[section].ClearValue(BackgroundProperty);
        flyout.Release();
        section.Frame = null;
        Overlay.Children.Clear();
        flyout = null;
        if (notify) PresentationChanged?.Invoke();
    }
}
