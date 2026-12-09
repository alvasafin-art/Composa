using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Composa.App.Controls;

namespace Composa.App;

public sealed partial class MainWindow
{
    private Control BuildPenModes()
    {
        var buttons = new List<Button>();
        (PenEditMode Mode, Icons.Icon Icon, string Label, string Tip)[] modes =
        [
            (PenEditMode.Draw, Icons.Pen, "Pen", "Draw or continue a vector path"),
            (PenEditMode.Move, Icons.Move, "Move", "Move selected vector points or handles"),
            (PenEditMode.Lasso, Icons.Lasso, "Lasso", "Lasso vector points · Shift adds · Alt removes"),
            (PenEditMode.Bend, Icons.VectorBend, "Bend", "Drag a vector segment to bend it"),
            (PenEditMode.Cut, Icons.VectorCut, "Cut path", "Click a vector segment to split the contour"),
            (PenEditMode.Erase, Icons.Eraser, "Eraser", "Erase vector points or segments")
        ];
        foreach (var (mode, icon, label, hint) in modes)
        {
            var image = Icons.Create(icon, 16);
            image.VerticalAlignment = VerticalAlignment.Center;
            var text = Ui.Label(Locale.T(label));
            text.VerticalAlignment = VerticalAlignment.Center;
            var content = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("16,Auto"), ColumnSpacing = 6,
                VerticalAlignment = VerticalAlignment.Center, Children = { image, text }
            };
            Grid.SetColumn(text, 1);
            var button = new Button { Name = "PenMode" + mode,
                Content = content, HorizontalContentAlignment = HorizontalAlignment.Center };
            AutomationProperties.SetName(button, Locale.T(label));
            Locale.Tip(button, hint);
            button.Click += (_, _) => canvas.SwitchPenMode(mode);
            void Refresh()
            {
                var selected = canvas.PenMode == mode;
                Ui.SelectSegment(button, selected);
                text.Foreground = selected ? Palette.SegmentText : Palette.Foreground;
                button.Resources["ComposaForeground"] = text.Foreground;
                button.IsEnabled = mode is PenEditMode.Cut or PenEditMode.Erase ? canvas.CanCutPenOutline : mode == PenEditMode.Draw || canvas.HasPenOutline;
            }
            Refresh(); refreshOptions += Refresh;
            buttons.Add(button);
        }
        var group = Ui.Segments(buttons.ToArray());
        for (var index = 0; index < buttons.Count; index++)
        {
            var button = buttons[index];
            group.ColumnDefinitions[index].Width = GridLength.Auto;
            button.ClipToBounds = true;
            button.Height = 28;
            var padding = button.Padding;
            button.Padding = new Thickness(padding.Left + 5, padding.Top, padding.Right + 5, padding.Bottom);
        }
        return group;
    }
}
