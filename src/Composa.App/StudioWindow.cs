using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Composa.App;

/// <summary>Shared title bar for the editor and standalone Composa windows.</summary>
public class StudioWindow : Window
{
    internal const double CaptionHeight = 40;
    internal static readonly CornerRadius FrameRadius = new(14);
    private static readonly Icons.Icon MaximizeIcon = new("M5 5H19V19H5Z");
    private static readonly Icons.Icon RestoreIcon = new("M8 8H19V19H8Z M5 15V5H15");
    protected IBrush FrameBackground { get; set; } = Palette.Panel;
    private Border? frame;
    private Grid? caption;
    private Button? minimize, maximize;

    public StudioWindow()
    {
        // Win32 BorderOnly paints a second rectangular frame behind our rounded client.
        WindowDecorations = OperatingSystem.IsWindows() ? WindowDecorations.None : WindowDecorations.BorderOnly;
        if (OperatingSystem.IsWindows())
        {
            AddHandler(PointerPressedEvent, ResizeFromEdge, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            AddHandler(PointerMovedEvent, ShowResizeCursor, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        }
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Template = new FuncControlTemplate<StudioWindow>((_, scope) => BuildFrame(scope));
    }

    private WindowEdge? ResizeEdge(Point point)
    {
        if (!CanResize || WindowState != WindowState.Normal) return null;
        const double edge = 5;
        bool left = point.X < edge, right = point.X >= Bounds.Width - edge;
        if (point.Y < edge) return left ? WindowEdge.NorthWest : right ? WindowEdge.NorthEast : WindowEdge.North;
        if (point.Y >= Bounds.Height - edge) return left ? WindowEdge.SouthWest : right ? WindowEdge.SouthEast : WindowEdge.South;
        return left ? WindowEdge.West : right ? WindowEdge.East : null;
    }

    private void ResizeFromEdge(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && ResizeEdge(e.GetPosition(this)) is { } edge)
        {
            BeginResizeDrag(edge, e);
            e.Handled = true;
        }
    }

    private void ShowResizeCursor(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Captured != null || frame == null) return;
        var type = ResizeEdge(e.GetPosition(this)) switch
        {
            WindowEdge.North or WindowEdge.South => StandardCursorType.SizeNorthSouth,
            WindowEdge.West or WindowEdge.East => StandardCursorType.SizeWestEast,
            WindowEdge.NorthWest or WindowEdge.SouthEast => StandardCursorType.TopLeftCorner,
            WindowEdge.NorthEast or WindowEdge.SouthWest => StandardCursorType.TopRightCorner,
            _ => (StandardCursorType?)null
        };
        if (type != resizeCursor)
        {
            resizeCursor = type;
            frame.Cursor = type is { } value ? new Cursor(value) : null;
        }
    }
    private StandardCursorType? resizeCursor;

    private Control BuildFrame(INameScope scope)
    {
        var presenter = new ContentPresenter
        {
            Name = "PART_ContentPresenter",
            [!ContentPresenter.ContentProperty] = new TemplateBinding(ContentProperty),
            [!ContentPresenter.ContentTemplateProperty] = new TemplateBinding(ContentTemplateProperty),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        scope.Register(presenter.Name, presenter);
        var title = new TextBlock
        {
            Name = "WindowCaptionText", [!TextBlock.TextProperty] = new TemplateBinding(TitleProperty),
            FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Palette.Foreground,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(18, 0, 8, 0)
        };
        var drag = new Border { Background = Brushes.Transparent, Child = title };
        drag.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(drag).Properties.IsLeftButtonPressed) return;
            if (e.ClickCount == 2 && CanMaximize) ToggleMaximize();
            else BeginMoveDrag(e);
            e.Handled = true;
        };

        Button ActionButton(string name, Icons.Icon glyph, string tip, Action action)
        {
            var button = Ui.IconButton(glyph, tip, action, 16);
            button.Name = name;
            button.Width = button.Height = 30;
            button.MinWidth = button.MinHeight = 0;
            button.Padding = default;
            button.CornerRadius = Palette.FieldRadius;
            button.Focusable = false;
            return button;
        }
        minimize = ActionButton("WindowMinimize", Icons.MinimizePrompt, "Minimize window", () => WindowState = WindowState.Minimized);
        maximize = ActionButton("WindowMaximize", MaximizeIcon, "Maximize window", ToggleMaximize);
        var close = ActionButton("WindowClose", Icons.Close, "Close", Close);
        var actions = Ui.Row(2, minimize, maximize, close);
        actions.Margin = new Thickness(0, 0, 6, 0);
        actions.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(actions, 1);
        caption = new Grid
        {
            Name = "WindowCaption", Height = CaptionHeight, Background = Palette.Panel,
            ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { drag, actions }
        };
        Grid.SetRow(presenter, 1);
        frame = new Border
        {
            Name = "WindowFrame", ClipToBounds = true, Background = FrameBackground,
            Child = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Children = { caption, presenter } }
        };
        UpdateCaption();
        // TopLevel looks up this part for popups, tooltips, drag adorners and text handles.
        var layers = new VisualLayerManager { Name = "PART_VisualLayerManager", Child = frame };
        scope.Register(layers.Name, layers);
        return layers;
    }

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty || change.Property == CanResizeProperty ||
            change.Property == ShowInTaskbarProperty || change.Property == CanMaximizeProperty ||
            change.Property == CanMinimizeProperty) UpdateCaption();
    }

    private void UpdateCaption()
    {
        if (frame == null) return;
        frame.CornerRadius = WindowState == WindowState.Normal ? FrameRadius : default;
        caption!.IsVisible = WindowState != WindowState.FullScreen;
        minimize!.IsVisible = ShowInTaskbar && CanMinimize;
        maximize!.IsVisible = CanMaximize && CanResize;
        bool restore = WindowState == WindowState.Maximized;
        maximize.Content = Icons.Create(restore ? RestoreIcon : MaximizeIcon, 16);
        var label = Locale.T(restore ? "Restore window" : "Maximize window");
        AutomationProperties.SetName(maximize, label);
        Locale.Tip(maximize, label);
    }
}
