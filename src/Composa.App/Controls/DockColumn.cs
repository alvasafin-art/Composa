using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Composa.App.Controls;

/// <summary>One row of a dock column. The same header presents a standalone panel and a stack of tabs.</summary>
internal sealed class DockGroup : UserControl
{
    private const string SelectedClass = "dock-selected";
    private readonly SideDock dock;
    private readonly Border body = new();
    private readonly Border standaloneActions = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Border tabbedActions = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Border standaloneHeading = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Border tabbedHeading = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly ScrollViewer? stripScroll;
    private readonly Grid contextRow = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"),
        Margin = new Thickness(14, 0, 8, 4), MinHeight = 30 };
    private readonly TextBlock contextLabel = Ui.Label("", size: 15, weight: FontWeight.SemiBold);
    private readonly Button? menu;
    private readonly Dictionary<DockSection, Button> tabs = new();
    private readonly DockSection[] visible;
    public IReadOnlyList<DockSection> Members { get; }
    public DockSection Active { get; private set; }
    public Grid Header { get; } = new() { Name = "DockTabStrip", ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
        Height = 40, Margin = new Thickness(8, 0), Background = Brushes.Transparent };
    public bool IsCompact => visible.Length == 1 && Active.CompactHeight.HasValue;
    internal bool FoldedForFocus { get; set; }
    public bool Collapsed => !IsCompact && (FoldedForFocus || Active.State.Collapsed || Active.TemporarilyCollapsed);
    public bool ContainsLayers => visible.Any(section => section.Title == "Layers");
    public double PreferredHeight => IsCompact ? MinimumHeight : Math.Max(MinimumHeight, visible.Max(section => section.State.Height) + Active.ExtraHeight);
    public double MinimumHeight => IsCompact ? Active.CompactHeight!.Value
        : Math.Max(Active.MinimumExpandedHeight, ContainsLayers ? 252 : DockSection.MinHeight);

    public DockGroup(SideDock dock, DockSection[] members, Action<Control, string> dragHeader)
    {
        this.dock = dock;
        Members = members;
        visible = members.Where(section => section.State.Visible).ToArray();
        Active = visible.FirstOrDefault(section => section.State.ActiveTab) ?? visible[0];
        if (IsCompact)
        {
            Header.Height = MinimumHeight;
            Header.Margin = default;
            Header.Children.Add(body);
            Header.Background = Palette.Panel;
            Content = Header;
            Active.Frame = this;
            AutomationProperties.SetName(Header, Locale.T(Active.Title));
            dragHeader(Header, Active.Title);
            Display(Active);
            return;
        }
        var strip = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center
        };
        foreach (var section in visible)
        {
            var title = Ui.Label(Locale.T(section.Title), size: 14, weight: FontWeight.SemiBold);
            title.Height = title.LineHeight = 20;
            var tab = new Button
            {
                Name = "DockPanelTab", Tag = section, Classes = { "dock-tab" },
                HorizontalContentAlignment = visible.Length == 1 ? HorizontalAlignment.Left : HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Height = 30, MinHeight = 0, MinWidth = 0,
                Padding = visible.Length == 1
                    ? new Thickness(6, 0, 8, 0) : new Thickness(8, 0),
                BorderThickness = new Thickness(0), CornerRadius = Palette.FieldRadius,
                Content = title
            };
            tab.Click += (_, _) =>
            {
                if (this.FindAncestorOfType<DockColumn>() is { FocusedGroup: not null } column)
                {
                    column.FocusPanel(null);
                    dock.Activate(section);
                    return;
                }
                if (dock.IsFlyout(section)) dock.DismissFlyout();
                else if (visible.Length == 1) dock.SetCollapsed(section, !section.State.Collapsed);
                else dock.Activate(section);
            };
            tab.KeyDown += (_, e) => Navigate(section, e);
            tabs.Add(section, tab);
            if (visible.Length > 1) strip.Children.Add(tab);
            dragHeader(tab, section.Title);
            section.Frame = this;
        }
        stripScroll = new ScrollViewer
        {
            Content = visible.Length == 1 ? tabs[Active] : strip,
            HorizontalScrollBarVisibility = visible.Length == 1 ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
        };
        Header.Children.Add(stripScroll);
        Header.Children.Add(standaloneHeading);
        Grid.SetColumn(standaloneActions, 1);
        Header.Children.Add(standaloneActions);
        var more = Ui.IconButton(Icons.MoreActions, "Panel Menu", () => { }, 14);
        menu = more;
        more.Name = "DockPanelMenu";
        more.Width = more.Height = 28;
        DockRow.SupportingAction(more, Palette.Weak);
        more.MinHeight = more.MinWidth = 0;
        more.Padding = new Thickness(0);
        more.VerticalAlignment = VerticalAlignment.Center;
        more.HorizontalContentAlignment = HorizontalAlignment.Center;
        more.VerticalContentAlignment = VerticalAlignment.Center;
        more.Click += (_, _) => OpenMenu(more);
        Grid.SetColumn(more, 2);
        Header.Children.Add(more);
        contextLabel.Name = "DockContextHeading";
        contextLabel.VerticalAlignment = VerticalAlignment.Center;
        contextLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        contextRow.Children.Add(contextLabel);
        contextRow.Children.Add(tabbedHeading);
        Grid.SetColumn(tabbedActions, 1);
        contextRow.Children.Add(tabbedActions);
        var frame = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), Background = Palette.Panel, Children = { Header } };
        Grid.SetRow(contextRow, 1); frame.Children.Add(contextRow);
        Grid.SetRow(body, 2); frame.Children.Add(body);
        Content = frame;
        Display(Active);
    }

    internal IEnumerable<(DockSection Section, Button Tab)> Tabs => tabs.Select(pair => (pair.Key, pair.Value));

    internal void Display(DockSection section)
    {
        Active = section;
        body.IsVisible = !Collapsed;
        body.Child = body.IsVisible ? section.Content : null;
        foreach (var (item, tab) in tabs)
        {
            var selected = visible.Length > 1 && item == section;
            tab.Classes.Set(SelectedClass, selected);
            tab.Background = selected ? Palette.ActiveTab : Brushes.Transparent;
            var label = (TextBlock)tab.Content!;
            var emphasized = !Collapsed && (visible.Length == 1 || selected);
            label.Foreground = emphasized ? Palette.Foreground : Palette.Secondary;
            label.FontWeight = emphasized ? FontWeight.SemiBold : FontWeight.Normal;
            var caption = visible.Length > 1 || item.Title == "Layers" || item.State.IconOnly ? item.Title
                : (item.State.Collapsed ? "Expand " : "Collapse ") + item.Title;
            AutomationProperties.SetName(tab, Locale.T(caption));
            Locale.Tip(tab, caption);
        }
        UpdateHeading();
    }

    internal void UpdateHeading()
    {
        if (menu == null) return;
        bool standalone = visible.Length == 1;
        var caption = Active.ContextTitle;
        if (standalone)
        {
            var tab = tabs[Active];
            var title = (TextBlock)tab.Content!;
            title.Text = caption ?? Locale.T(Active.Title);
            title.FontSize = caption != null && !Collapsed ? 15 : 14;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            var hint = AutomationProperties.GetName(tab);
            ToolTip.SetTip(tab, caption == null ? hint : caption + "\n" + hint);
        }
        contextLabel.Text = caption;
        var customHeading = Collapsed ? null : Active.HeadingControl;
        stripScroll!.IsVisible = !standalone || customHeading == null;
        contextRow.IsVisible = !standalone && !Collapsed && (caption != null || customHeading != null);
        contextLabel.IsVisible = customHeading == null;
        standaloneHeading.Child = null;
        tabbedHeading.Child = null;
        (standalone ? standaloneHeading : tabbedHeading).Child = customHeading;
        standaloneActions.Child = null;
        tabbedActions.Child = null;
        menu.IsVisible = !Active.IsEditing;
        menu.IsEnabled = !Active.IsEditing;
        foreach (var tab in tabs.Values) tab.Focusable = tab.IsHitTestVisible = !Active.IsEditing;
        if (Active.ContextActions != null)
            (standalone ? standaloneActions : tabbedActions).Child = Active.ContextActions;
    }

    internal void Release()
    {
        body.Child = null;
        standaloneActions.Child = null;
        tabbedActions.Child = null;
        standaloneHeading.Child = null;
        tabbedHeading.Child = null;
    }

    private void Navigate(DockSection section, KeyEventArgs e)
    {
        if (visible.Length < 2 || e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Left or Key.Right or Key.Home or Key.End)) return;
        int index = Array.IndexOf(visible, section);
        index = e.Key switch
        {
            Key.Home => 0,
            Key.End => visible.Length - 1,
            Key.Left => (index + visible.Length - 1) % visible.Length,
            _ => (index + 1) % visible.Length
        };
        ShowTab(visible[index]);
        tabs[visible[index]].Focus();
        e.Handled = true;
    }

    private void ShowTab(DockSection section)
    {
        dock.Activate(section);
        tabs[section].BringIntoView();
    }

    private void OpenMenu(Button anchor)
    {
        var menu = new ContextMenu();
        var section = Active;
        void Add(string title, Action action)
        {
            var item = new MenuItem { Header = Locale.T(title) };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (visible.Length > 1)
        {
            foreach (var tab in visible)
            {
                var item = new MenuItem { Header = Locale.T(tab.Title), ToggleType = MenuItemToggleType.Radio, IsChecked = tab == section };
                item.Click += (_, _) => ShowTab(tab);
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
        }
        if (this.FindAncestorOfType<DockColumn>() is { } column && column.Groups.Count(g => !g.IsCompact) > 1)
        {
            if (column.FocusedGroup != null) Add("Restore Panels", () => column.FocusPanel(null));
            else if (!Collapsed) Add("Maximize Panel", () => column.FocusPanel(this));
        }
        if (dock.IsFlyout(section))
        {
            Add("Pin panel", () => dock.SetIconOnly(section, false));
            Add("Restore column", () => dock.SetIconOnly(section, false, wholeColumn: true));
            Add("Close Panel", () => dock.SetVisible(section, false));
            menu.Open(anchor);
            return;
        }
        if (section.Title == "Layers") Add("Compact layers", () => dock.SetCompactLayers(true));
        Add("Minimize to icon", () => dock.SetIconOnly(section, true));
        if (dock.Ordered(section.State.Left).Any(item => item.State.Visible && item.State.Column == section.State.Column &&
            item != section && item.CompactHeight == null && !item.State.IconOnly))
            Add("Minimize column", () => dock.SetIconOnly(section, true, wholeColumn: true));
        if (Members.Count > 1 || dock.Ordered(section.State.Left).Any(item => item.State.Visible && item.State.Column == section.State.Column && item != section))
            Add("Move Panel to New Column", () => dock.Move(section.Title, section.State.Left, null, section.State.Column + 1, insertColumn: true));
        Add(section.State.Collapsed ? "Expand Panel" : "Collapse Panel", () => dock.SetCollapsed(section, !section.State.Collapsed));
        Add("Close Panel", () => dock.SetVisible(section, false));
        menu.Open(anchor);
    }
}

/// <summary>Stacks groups in one column. The top group gets spare height, with splitters for the rows below it.</summary>
internal sealed class DockColumn : UserControl
{
    private readonly DockGroup[] groups;
    private readonly Grid grid = new();
    private readonly DockPanel frame = new();
    private readonly ScrollViewer scroll = new()
    {
        Name = "DockSectionScroll", HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly RowDefinition[] rows;
    private readonly GridSplitter[] splitters;
    private readonly DockGroup? footer;
    private bool fitting;

    public IReadOnlyList<DockGroup> Groups => groups;
    internal DockGroup? FocusedGroup { get; private set; }
    internal event Action? PanelFocusChanged;

    // Keep the other headings reachable. Focusing a panel changes no saved heights or tabs.
    internal void FocusPanel(DockGroup? target)
    {
        if (target != null && (!groups.Contains(target) || target.Collapsed || target.IsCompact)) return;
        FocusedGroup = target;
        foreach (var group in groups.Where(g => !g.IsCompact))
        {
            group.FoldedForFocus = target != null && group != target;
            group.Display(group.Active);
        }
        FitHeight();
        scroll.Offset = default;
        PanelFocusChanged?.Invoke();
    }

    public DockColumn(DockGroup[] groups, Action resized)
    {
        this.groups = groups;
        footer = groups[^1].IsCompact ? groups[^1] : null;
        rows = new RowDefinition[groups.Length];
        splitters = new GridSplitter[Math.Max(0, groups.Length - 1 - (footer == null ? 0 : 1))];
        for (int i = 0; i < groups.Length; i++)
        {
            var group = groups[i];
            var row = new RowDefinition();
            if (i > 0 && group != footer)
            {
                var splitter = new GridSplitter
                {
                    Height = 5, Background = Brushes.Transparent, ResizeDirection = GridResizeDirection.Rows,
                    ResizeBehavior = GridResizeBehavior.PreviousAndNext
                };
                var rule = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Center, Background = Palette.Divider, IsHitTestVisible = false };
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                Grid.SetRow(splitter, grid.RowDefinitions.Count - 1); grid.Children.Add(splitter);
                Grid.SetRow(rule, Grid.GetRow(splitter)); grid.Children.Add(rule);
                splitters[i - 1] = splitter;
                var above = groups[i - 1];
                var aboveRow = rows[i - 1];
                splitter.DragCompleted += (_, _) =>
                {
                    RememberHeight(above, aboveRow);
                    RememberHeight(group, row);
                    resized();
                };
            }
            rows[i] = row;
            grid.RowDefinitions.Add(row);
            if (group == footer)
            {
                DockPanel.SetDock(group, Dock.Bottom);
                frame.Children.Add(group);
            }
            else
            {
                Grid.SetRow(group, grid.RowDefinitions.Count - 1);
                grid.Children.Add(group);
            }
        }
        scroll.Content = grid;
        frame.Children.Add(scroll);
        Content = frame;
        SizeChanged += (_, _) => FitHeight();
        FitHeight();
    }

    private static void RememberHeight(DockGroup group, RowDefinition row)
    {
        if (group.IsCompact || !row.Height.IsAbsolute || row.ActualHeight <= 0) return;
        var height = Math.Clamp(Math.Round(row.ActualHeight) - group.Active.ExtraHeight, DockSection.MinHeight, 600);
        foreach (var panel in group.Members) panel.State = panel.State with { Height = height, AutoHeight = false };
    }

    internal void FitHeight()
    {
        if (fitting) return;
        fitting = true;
        try
        {
            int editing = Array.FindIndex(groups, group => group.Active.IsEditing && !group.Collapsed);
            int primary = editing >= 0 ? editing : Array.FindIndex(groups, group => !group.Collapsed && !group.IsCompact);
            var top = groups[0];
            double height = Math.Max(0, Bounds.Height - (footer?.MinimumHeight ?? 0));
            // Fit the ordinary three-panel arrangement after pinning AI on a short screen.
            // Preserve the saved splitter positions and restore them as soon as the room returns.
            var pinnedEditor = editing < 0 && primary == 0 && top.ContainsLayers && !top.Collapsed &&
                groups.Any(g => !g.Collapsed && g.Active.Title == "AI Generation") &&
                groups.Any(g => !g.Collapsed && g.Active.Title == "Properties");
            var pinnedSpace = height - splitters.Length * 5 - groups.Where(g => g != footer && g != top &&
                (g.Collapsed || g.Active.Title is not ("Properties" or "AI Generation")))
                .Sum(g => g.Collapsed ? g.Header.Height : g.PreferredHeight);
            double Minimum(DockGroup group)
            {
                if (editing >= 0 && !group.Active.IsEditing && group.ContainsLayers)
                    return Math.Min(group.MinimumHeight, Math.Min(height * .35, Math.Max(0, height - 145)));
                if (pinnedEditor && group == top) return Math.Clamp(Math.Floor(pinnedSpace * .34), 180, group.MinimumHeight);
                return group.MinimumHeight;
            }
            double Preferred(DockGroup group)
            {
                if (editing >= 0 && group.ContainsLayers) return Minimum(group);
                // Give the inspector a share of the extra vertical room in the standard
                // two-panel layout. Never resize on a selection, row count or property change.
                bool adaptive = editing < 0 && primary == 0 && top.ContainsLayers && group.Active.Title == "Properties" &&
                    group.Active.State is { AutoHeight: true, Height: 320 } && group.Members.Count == 1 &&
                    groups.Count(g => g != footer && !g.Collapsed) == 2;
                if (adaptive) return Math.Clamp(Math.Round(height * .54 + Math.Clamp((height - 600) * .45, 0, 54)), 320, 600);
                if (pinnedEditor && group.Active.Title is "Properties" or "AI Generation")
                {
                    var remaining = pinnedSpace - Minimum(top);
                    var ai = groups.First(g => g.Active.Title == "AI Generation").PreferredHeight;
                    var aiHeight = Math.Clamp(remaining - 150, 198, Math.Max(198, ai));
                    return group.Active.Title == "AI Generation" ? aiHeight
                        : Math.Clamp(remaining - aiHeight, 110, Math.Max(110, group.PreferredHeight));
                }
                return group.PreferredHeight;
            }
            double minimum = groups.Select((group, i) => group == footer ? 0 : group.Collapsed ? group.Header.Height :
                i == primary ? Minimum(group) : Preferred(group)).Sum() + splitters.Length * 5;
            bool pinned = primary == 0 && top.ContainsLayers && height > 0 && minimum > height + .5;
            if (pinned && top.Parent == grid)
            {
                grid.Children.Remove(top);
                DockPanel.SetDock(top, Dock.Top);
                frame.Children.Insert(0, top);
            }
            else if (!pinned && top.Parent == frame)
            {
                frame.Children.Remove(top);
                grid.Children.Add(top);
            }
            top.Height = pinned ? Math.Min(top.MinimumHeight, height * .54) : double.NaN;
            for (int i = 0; i < groups.Length; i++)
            {
                var group = groups[i];
                var row = rows[i];
                if (group == footer) { row.Height = new GridLength(0); continue; }
                if (i > 0) splitters[i - 1].IsEnabled = !group.Collapsed && !groups[i - 1].Collapsed &&
                    !group.IsCompact && !groups[i - 1].IsCompact && !(pinned && i == 1);
                row.MinHeight = group.Collapsed || pinned && i == 0 ? 0 : Minimum(group);
                row.Height = (pinned && i == 0) ? new GridLength(0)
                    : group.Collapsed ? GridLength.Auto
                    : i == primary ? GridLength.Star
                    : new GridLength(Preferred(group));
            }
            grid.Height = pinned ? minimum - top.MinimumHeight : Math.Max(height, minimum);
        }
        finally { fitting = false; }
    }
}
