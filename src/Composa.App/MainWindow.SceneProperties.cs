using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.App.Controls;
using Composa.App.Dialogs;

namespace Composa.App;

public sealed partial class MainWindow
{
    private Button SceneActions(string prefix, Action reveal, Action<bool> finish)
    {
        showProperties = Flat("Properties", reveal);
        showProperties.Name = prefix + "ShowProperties";
        var cancel = Flat("Cancel", () => finish(false));
        cancel.Name = prefix + "Cancel";
        var apply = Ui.TextButton("Apply", () => finish(true), accent: true);
        apply.Name = prefix + "Apply";
        toolActions.Children.AddRange([showProperties, cancel, apply]);
        RefreshPropertiesAccess();
        return apply;
    }

    private static Button SceneButton(string title, Action action, string? name = null, bool accent = false)
    {
        var button = Ui.TextButton(title, action, accent);
        button.Name = name;
        button.MinWidth = 0;
        button.MinHeight = 0;
        button.Height = 29;
        button.Padding = Palette.CompactCapsulePadding;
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

    private static TextBlock SceneSection(string title) => new()
    {
        Text = Locale.T(title),
        Foreground = Palette.Subheading, FontSize = 12, FontWeight = FontWeight.SemiBold,
        Margin = new Thickness(0, 8, 0, 1)
    };

    private static Button SceneIcon(Icons.Icon icon, string title, string name, Action action)
    {
        var button = Ui.IconButton(icon, title, action, 13);
        button.Name = name;
        button.MinWidth = button.MinHeight = 0;
        button.Width = button.Height = 28;
        button.Padding = default;
        return button;
    }

    private static ToggleButton SceneComparison(string name, Action action)
    {
        var button = PanelParameter.OriginalComparison(name);
        button.Click += (_, _) => action();
        return button;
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
        PanelParameter.ResetButton(name, "Reset to original", action);

    private static ProgressBar SceneProgress(string name) => new()
    {
        Name = name, IsIndeterminate = true, IsVisible = false,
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
