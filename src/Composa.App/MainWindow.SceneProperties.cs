using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.App.Controls;

namespace Composa.App;

public sealed partial class MainWindow
{
    private static Button SceneButton(string title, Action action, string? name = null, bool accent = false)
    {
        var button = Ui.TextButton(title, action, accent);
        button.Name = name;
        button.MinWidth = 0;
        button.MinHeight = 0;
        button.Height = 29;
        button.Padding = new Thickness(9, 0);
        button.FontSize = 11.5;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.CornerRadius = Palette.Capsule;
        return button;
    }

    private static Control SceneButtons(params Button[] buttons)
    {
        var group = new WrapPanel { ItemSpacing = 5, LineSpacing = 5 };
        group.Children.AddRange(buttons);
        return group;
    }

    private static Control ScenePair(Control left, Control right, string columns = "*,*")
    {
        var pair = new Grid { ColumnDefinitions = new ColumnDefinitions(columns), ColumnSpacing = 6 };
        left.HorizontalAlignment = right.HorizontalAlignment = HorizontalAlignment.Stretch;
        pair.Children.Add(left);
        Grid.SetColumn(right, 1);
        pair.Children.Add(right);
        return pair;
    }

    private static string SceneLabel(string title) => Locale.T(title).ToUpper(System.Globalization.CultureInfo.CurrentCulture);

    private static TextBlock SceneSection(string title) => new()
    {
        Text = SceneLabel(title),
        Foreground = Palette.Secondary, FontSize = 10.5, FontWeight = FontWeight.Medium,
        Margin = new Thickness(0, 8, 0, 1)
    };

    private static Button SceneIcon(Icons.Icon icon, string title, string name, Action action)
    {
        var button = Ui.IconButton(icon, title, action, 13);
        button.Name = name;
        button.MinWidth = button.MinHeight = 0;
        button.Width = button.Height = 25;
        button.Padding = default;
        return button;
    }

    private static Button SceneComparison(string name, Action action) =>
        SceneIcon(Icons.LayoutColumns, "Show before", name, action);

    private static void SceneComparisonState(Button button, bool before)
    {
        var title = Locale.T(before ? "Show result" : "Show before");
        AutomationProperties.SetName(button, title);
        Locale.Tip(button, title);
        button.Background = before ? Palette.Selected : Brushes.Transparent;
    }

    private static Control SceneHeading(string title, params Button[] buttons)
    {
        var name = Ui.Label(Locale.T(title), size: 13, weight: FontWeight.SemiBold);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 5) };
        var actions = Ui.Row(4, buttons);
        row.Children.Add(name);
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);
        return row;
    }

    private static Button SceneReset(string name, Action action) =>
        SceneIcon(new Icons.Icon("M4 11a8 8 0 1 1 2 6 M4 5v6h6"), "Reset to original", name, action);

    private static ProgressBar SceneProgress(string name) => new()
    {
        Name = name, IsIndeterminate = true, Height = 3, IsVisible = false,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private static void UseSceneSlider(SliderField field, string unit = "")
    {
        field.AbsoluteTrack = true;
        field.Unit = unit;
        field.Height = 30;
        field.Width = double.NaN;
        field.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(field, Locale.T(field.Label));
        Locale.Tip(field, "Click the value to type");
    }

    private static void SelectSceneButton(Button button, bool selected)
    {
        if (button.Classes.Contains("segment"))
        {
            Ui.SelectSegment(button, selected);
            return;
        }
        if (selected)
        {
            button.Background = Palette.Foreground;
            button.Foreground = Palette.Panel;
        }
        else
        {
            button.ClearValue(Button.BackgroundProperty);
            button.ClearValue(Button.ForegroundProperty);
        }
    }
}
