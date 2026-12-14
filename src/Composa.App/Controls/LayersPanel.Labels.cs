using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Composa.Editing;
using Composa.Model;

namespace Composa.App.Controls;

public sealed partial class LayersPanel
{
    private static readonly IReadOnlyDictionary<LayerColorLabel, IBrush> LayerColorBrushes = new Dictionary<LayerColorLabel, IBrush>
    {
        [LayerColorLabel.Red] = new SolidColorBrush(Color.Parse("#EE686D")),
        [LayerColorLabel.Orange] = new SolidColorBrush(Color.Parse("#F09A55")),
        [LayerColorLabel.Yellow] = new SolidColorBrush(Color.Parse("#E8C452")),
        [LayerColorLabel.Green] = new SolidColorBrush(Color.Parse("#79C777")),
        [LayerColorLabel.Turquoise] = new SolidColorBrush(Color.Parse("#52CABA")),
        [LayerColorLabel.Cyan] = new SolidColorBrush(Color.Parse("#68C3EF")),
        [LayerColorLabel.Blue] = new SolidColorBrush(Color.Parse("#6D90FF")),
        [LayerColorLabel.Purple] = new SolidColorBrush(Color.Parse("#A784ED")),
        [LayerColorLabel.Pink] = new SolidColorBrush(Color.Parse("#E483BA")),
        [LayerColorLabel.Gray] = new SolidColorBrush(Color.Parse("#A6ACB5"))
    };

    private bool DockIsOnRight() => TopLevel.GetTopLevel(this) is { } top &&
        this.TranslatePoint(new Point(Bounds.Width / 2, 0), top) is { } at && at.X >= top.ClientSize.Width / 2;

    private static string LayerColorName(LayerColorLabel label) => label == LayerColorLabel.None ? Locale.T("No Layer Color")
        : Locale.Language == "ru" ? Locale.T("Layer Color " + label) : label.ToString();

    private static Control LayerColorMarker(LayerColorLabel color, int inset = 0) => new Border
    {
        Name = "LayerColorMarker", Background = LayerColorBrushes[color], CornerRadius = new CornerRadius(2),
        Width = 3, Height = 18, Margin = new Thickness(inset - 4, 0, 0, 0),
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
    };

    private static Control LayerColorSwatch(LayerColorLabel color)
    {
        var swatch = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(3), IsHitTestVisible = false };
        if (LayerColorBrushes.TryGetValue(color, out var brush)) swatch.Background = brush;
        else
        {
            swatch.BorderBrush = Palette.Secondary;
            swatch.BorderThickness = new Thickness(1);
            swatch.Child = Icons.Create(new("M5 19 19 5"), 10, Palette.Secondary);
        }
        return swatch;
    }

    private static MenuItem LayerColorMenu(EditorSession owner, Layer layer, bool openLeft, Func<bool> isCurrent)
    {
        var parent = new MenuItem { Name = "LayerColorMenu", Header = Locale.T("Layer Color") };
        parent.PointerEntered += (_, _) => parent.IsSubMenuOpen = true;
        var roots = owner.SelectedRoots();
        var selected = roots.All(item => item.ColorLabel == layer.ColorLabel) ? (LayerColorLabel?)layer.ColorLabel : null;
        if (selected is { } actual && actual != LayerColorLabel.None) parent.Icon = LayerColorSwatch(actual);

        if (openLeft)
        {
            parent.TemplateApplied += (_, e) =>
            {
                // Change the popup's placement while leaving the menu template's chevron alone.
                if (e.NameScope.Find("PART_Popup") is Popup popup)
                    popup.Placement = PlacementMode.LeftEdgeAlignedTop;
            };
        }

        foreach (var color in Enum.GetValues<LayerColorLabel>())
        {
            var label = LayerColorName(color);
            var caption = Ui.Label(label);
            caption.VerticalAlignment = VerticalAlignment.Center;
            var content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8, MinWidth = 120 };
            var swatch = LayerColorSwatch(color);
            swatch.VerticalAlignment = VerticalAlignment.Center;
            content.Children.Add(swatch);
            Grid.SetColumn(caption, 1);
            content.Children.Add(caption);
            if (color == selected)
            {
                var check = Ui.Label("✓");
                check.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(check, 2);
                content.Children.Add(check);
            }
            var item = new MenuItem { Name = "LayerColor" + color, Header = content };
            AutomationProperties.SetName(item, label);
            item.Click += (_, _) => { if (isCurrent()) owner.SetSelectedLayerColor(color); };
            parent.Items.Add(item);
            if (color == LayerColorLabel.None) parent.Items.Add(new Separator());
        }

        return parent;
    }
}
