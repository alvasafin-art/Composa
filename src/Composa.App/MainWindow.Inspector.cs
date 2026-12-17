using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private readonly Grid inspectorHost = new() { RowDefinitions = new RowDefinitions("Auto,*") };
    private readonly Border geometryHost = new();
    private readonly Canvas inspectorOverlay = new() { IsVisible = false };
    private Action? dismissInspector;
    private bool InspectorPopupOpen => dismissInspector != null;
    private Control? InspectorPopupContent { get; set; }
    private void CloseInspectorPopup() => dismissInspector?.Invoke();

    private Control BuildInspectorHost()
    {
        inspectorHost.Children.Add(geometryHost);
        AddRow(inspectorHost, propertiesView, 1);
        inspectorHost.SizeChanged += (_, _) => ArrangeInspectorGeometry();
        propertiesView.PropertyChanged += (_, e) =>
        {
            if (e.Property == ContentControl.ContentProperty) ArrangeInspectorGeometry();
        };
        return inspectorHost;
    }

    // A short, manually stacked dock still needs access to all of its rows.
    private void ArrangeInspectorGeometry()
    {
        if (propertiesView.Content is not StackPanel { Name: "ObjectProperties" } body)
        {
            geometryHost.Child = null;
            return;
        }
        if (inspectorHost.Bounds.Height >= 318)
        {
            if (body.Children.FirstOrDefault() is not Control { Name: "InspectorGeometry" } block) return;
            block.IsEnabled = block.IsEnabled && body.IsEnabled;
            body.Children.Remove(block);
            block.Margin = new Thickness(14, 5, 14, 6);
            geometryHost.Child = block;
        }
        else if (geometryHost.Child is Control pinned)
        {
            geometryHost.Child = null;
            pinned.Margin = default;
            body.Children.Insert(0, pinned);
        }
    }

    private void ShowInspectorPopup(Control anchor, Control content, double width, Action? closed = null, bool keepCanvas = false)
    {
        CloseInspectorPopup();
        if (session is not { } editor) return;
        var id = editor.Document.ActiveLayerId;
        var selection = editor.Document.SelectedLayerIds.ToHashSet();
        var scroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = content };
        var card = new Border
        {
            Name = "InspectorPopup", Background = Palette.PanelRaised, BorderBrush = Palette.Edge,
            BorderThickness = new Thickness(1), Padding = new Thickness(12), CornerRadius = new CornerRadius(10),
            BoxShadow = Palette.PopupShadow, Width = width, Child = scroll, Focusable = true
        };
        KeyboardNavigation.SetTabNavigation(card, KeyboardNavigationMode.Cycle);
        void Position(object? sender, EventArgs args)
        {
            if (session != editor || editor.Document.ActiveLayerId != id || !selection.SetEquals(editor.Document.SelectedLayerIds) ||
                !anchor.IsEffectivelyVisible || anchor.TranslatePoint(default, inspectorOverlay) is not { } point)
            {
                Close();
                return;
            }
            var area = inspectorOverlay.Bounds;
            if (area.Width <= 0 || area.Height <= 0) return;
            card.MaxHeight = Math.Max(1, area.Height - 24);
            card.MaxWidth = Math.Max(1, area.Width - 16);
            var panel = inspectorHost.TranslatePoint(default, inspectorOverlay);
            var x = panel is { } p && inspectorHost.IsVisualAncestorOf(anchor)
                ? p.X > area.Width / 2 ? p.X - width - 8 : p.X + inspectorHost.Bounds.Width + 8
                : point.X > area.Width / 2 ? point.X - width - 8 : point.X + anchor.Bounds.Width + 8;
            Avalonia.Controls.Canvas.SetLeft(card, Math.Clamp(x, 8, Math.Max(8, area.Width - width - 8)));
            var limit = area.Height - 12;
            if (settings.ToolsPosition == "Bottom" && toolSurface.TranslatePoint(default, inspectorOverlay) is { } bar &&
                x < bar.X + toolSurface.Bounds.Width + 8 && x + width > bar.X && bar.Y > card.Bounds.Height + 16)
                limit = bar.Y - 8;
            var y = Math.Clamp(point.Y - 10, 8, Math.Max(8, limit - card.Bounds.Height));
            if (keepCanvas && canvas.ShadowGrip is { } grip && canvas.TranslatePoint(grip, inspectorOverlay) is { } handle &&
                new Rect(x, y, width, card.Bounds.Height).Inflate(12).Contains(handle))
            {
                if (handle.Y - 20 >= card.Bounds.Height) y = handle.Y - 12 - card.Bounds.Height;
                else if (area.Height - handle.Y - 20 >= card.Bounds.Height) y = handle.Y + 12;
            }
            Avalonia.Controls.Canvas.SetTop(card, y);
        }
        void Outside(object? sender, PointerPressedEventArgs e)
        {
            if (finishColor != null || e.Source is not Visual v || TopLevel.GetTopLevel(v) != this || inspectorOverlay.IsVisualAncestorOf(v) || v is ComboBoxItem || v.FindAncestorOfType<ComboBoxItem>() != null ||
                inspectorOverlay.GetVisualDescendants().OfType<ComboBox>().Any(combo => combo.IsDropDownOpen) ||
                colorOverlay.IsVisualAncestorOf(v) || keepCanvas && v == canvas ||
                content.Name == "LayerEffectProperties" && v.GetVisualAncestors().OfType<Control>().Any(c => c.Name == "LayerEffectList")) return;
            if (v == anchor || anchor.IsVisualAncestorOf(v)) e.Handled = true;
            Close();
        }
        void Close()
        {
            if (dismissInspector != Close) return;
            dismissInspector = null;
            InspectorPopupContent = null;
            LayoutUpdated -= Position;
            RemoveHandler(PointerPressedEvent, Outside);
            var focused = card.IsKeyboardFocusWithin;
            inspectorOverlay.Children.Clear();
            inspectorOverlay.IsVisible = false;
            scroll.Content = null;
            if (focused && anchor.IsEffectivelyVisible) anchor.Focus();
            closed?.Invoke();
        }
        InspectorPopupContent = content;
        dismissInspector = Close;
        inspectorOverlay.Children.Add(card);
        inspectorOverlay.IsVisible = true;
        LayoutUpdated += Position;
        AddHandler(PointerPressedEvent, Outside, RoutingStrategies.Tunnel);
        card.Focus();
    }

    // Reuse the existing colour command. Picking a colour never brings in an
    // unrelated style's font, stroke, opacity or effects.
    private Button DocumentColors(EditorSession owner, Action<uint> apply, LayerStyleKind kind = LayerStyleKind.Fill)
    {
        var title = kind == LayerStyleKind.Stroke ? "Stroke styles" : "Fill styles";
        var button = Ui.IconButton(StyleSwatches, title, () => { });
        button.Name = "DocumentColorPicker";
        button.Width = button.Height = 28;
        button.Padding = default;
        button.Click += (_, _) =>
        {
            if (owner != session || !button.IsEffectivelyVisible) return;
            var id = owner.Document.ActiveLayerId;
            var colors = new Dictionary<uint, string>();
            void Add(uint color, VectorGradient? gradient, string name)
            {
                if (gradient == null) colors.TryAdd(color | 0xff000000, name);
                else foreach (var stop in gradient.Ramp.Colors) colors.TryAdd(stop.Color | 0xff000000, name);
            }
            foreach (var style in owner.Document.Styles.Values)
            {
                if (style.Text is { } text) Add(text.Color, text.FillGradient, style.Name);
                if (style.Paint is { } savedPaint) Add(savedPaint.Color, savedPaint.Gradient, style.Name);
                if (style.Appearance?.Paint is { } paint)
                {
                    Add(paint.Fill, paint.FillGradient, style.Name);
                    if (paint.Stroke is { } stroke) Add(stroke, paint.StrokeGradient, style.Name);
                }
            }
            foreach (var layer in owner.Document.AllLayers())
            {
                if (layer.Text is { } text)
                {
                    Add(text.Color, text.FillGradient, layer.Name);
                    if (text.ColorRuns != null)
                        foreach (var run in text.ColorRuns) Add(run.Color, run.FillGradient, layer.Name);
                }
                if (layer.Shape is { } shape)
                {
                    if (shape.FillEnabled || shape.Kind == ShapeKind.Line) Add(shape.Fill, shape.FillGradient, layer.Name);
                    if (shape.Stroke is { } stroke && shape.StrokeEnabled) Add(stroke, shape.StrokeGradient, layer.Name);
                }
            }
            if (owner.ActiveLayer is not { } subject || !EditorSession.SupportsStyle(subject, kind)) return;
            var current = InspectorLayerTarget(owner, subject.Id);
            var reference = new WeakReference<EditorSession>(owner);
            var active = owner.LinkedStyle(subject, kind);
            var more = StyleActions(button, reference, current, kind);
            var create = StyleIcon(Icons.Plus, "Save as Style…", () =>
            {
                CloseInspectorPopup();
                if (current() is { } selected) _ = SaveStyle(owner, selected, kind);
            });
            create.Name = "NewPaintStyle";
            create.IsEnabled = owner.CanEditLayerStyle(subject, kind);
            var header = PaintLayout.Columns("*,Auto,Auto,Auto", 2, Ui.Label(Locale.T(title), weight: FontWeight.SemiBold),
                more, create, StyleIcon(Icons.Close, "Close", CloseInspectorPopup));
            var styles = new ItemsControl
            {
                ItemTemplate = StyleTemplate(reference, new WeakReference<Button>(button), current, active?.Id)
            };
            var saved = owner.Document.Styles.Values.Where(style => style.Kind == kind)
                .OrderBy(style => style.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            var search = new TextBox { Name = "ColorSearch", PlaceholderText = Locale.T("Search colors"), Height = 30 };
            var list = Ui.Column(3);
            void Filter()
            {
                list.Children.Clear();
                var query = search.Text?.Trim() ?? "";
                styles.ItemsSource = saved.Where(style => style.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
                foreach (var (rgb, name) in colors)
                {
                    var hex = $"#{rgb & 0xffffff:X6}";
                    if (!name.Contains(query, StringComparison.CurrentCultureIgnoreCase) && !hex.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                    var swatch = new ColorSwatch
                    {
                        Width = 18, Height = 18, CornerRadius = new CornerRadius(4),
                        Background = new SolidColorBrush(new SKColor(rgb).ToDisplay(owner.Document.Profile, DisplayProfile))
                    };
                    var caption = Ui.Label(name);
                    caption.TextTrimming = TextTrimming.CharacterEllipsis;
                    var item = new Button
                    {
                        Name = "ApplyDocumentColor", Classes = { "flat" }, Height = 32,
                        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(6, 0), Content = PaintLayout.Columns("Auto,*,Auto", 8, swatch, caption, PaintLayout.Caption(hex))
                    };
                    Avalonia.Automation.AutomationProperties.SetName(item, name + " " + hex);
                    item.Click += (_, _) =>
                    {
                        CloseInspectorPopup();
                        if (session == owner && owner.Document.ActiveLayerId == id && button.IsEffectivelyVisible) apply(rgb);
                    };
                    list.Children.Add(item);
                    if (list.Children.Count == 80) break;
                }
                if (list.Children.Count == 0) list.Children.Add(PaintLayout.Caption(Locale.T("No colors found")));
            }
            search.TextChanged += (_, _) => Filter();
            Filter();
            var items = Ui.Column(6, styles, PaintLayout.Caption(Locale.T("Document colors")), list);
            var body = Ui.Column(10, header, search, new ScrollViewer { Content = items, MaxHeight = 340 });
            if (active != null && owner.CanEditLayerStyle(subject, kind))
                body.Children.Add(Ui.TextButton("Unlink Style", () =>
                {
                    CloseInspectorPopup();
                    if (current() is { } selected) owner.UnlinkLayerStyle(selected, kind);
                }));
            ShowInspectorPopup(button, body, 304, () => { if (more.ContextMenu?.IsOpen == true) more.ContextMenu.Close(); });
            search.Focus();
        };
        return button;
    }
}
