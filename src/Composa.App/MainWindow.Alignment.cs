using Avalonia.Controls;
using Avalonia.Layout;
using Composa.Editing;

namespace Composa.App;

public sealed partial class MainWindow
{
    private AlignmentReference alignmentReference = AlignmentReference.Selection;

    private void BuildAlignmentFields(StackPanel row)
    {
        var s = session!;
        var reference = Ui.Combo(new[] { AlignmentReference.Selection, AlignmentReference.Canvas }, alignmentReference,
            v => v == AlignmentReference.Canvas ? "Align to Canvas" : "Selection", v => { alignmentReference = v; refreshOptions?.Invoke(); }, 127);
        reference.Name = "AlignmentReference";
        Locale.Tip(reference, "Align to the selection bounds. Click a selected object again to keep it in place as the key object.");
        row.Children.Add(reference);
        var alignButtons = new List<Button>();
        var distributeButtons = new List<Button>();
        Button AlignmentButton(string name, string glyph, string tip, Action click)
        {
            var button = Ui.IconButton(Icons.Packed(glyph), tip, click, 16);
            button.Name = name;
            button.Classes.Add("alignment");
            button.Width = 26;
            button.Height = 28;
            button.MinWidth = button.MinHeight = 0;
            button.Padding = new Avalonia.Thickness(4, 0);
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            return button;
        }
        foreach (var (alignment, glyph) in new[]
        {
            (ObjectAlignment.Left, "align-object-left"), (ObjectAlignment.Center, "align-object-center"),
            (ObjectAlignment.Right, "align-object-right"), (ObjectAlignment.Top, "align-object-top"),
            (ObjectAlignment.Middle, "align-object-middle"), (ObjectAlignment.Bottom, "align-object-bottom")
        })
        {
            var button = AlignmentButton("Align" + alignment, glyph, "Align " + alignment.ToString().ToLowerInvariant(),
                () => { s.AlignObjects(alignment, alignmentReference); refreshOptions?.Invoke(); });
            alignButtons.Add(button);
        }
        foreach (var horizontal in new[] { true, false })
        {
            var button = AlignmentButton(horizontal ? "DistributeHorizontal" : "DistributeVertical", horizontal ? "distribute-x" : "distribute-y",
                horizontal ? "Equal horizontal gaps (3+ objects)" : "Equal vertical gaps (3+ objects)",
                () => { s.DistributeObjectGaps(horizontal); refreshOptions?.Invoke(); });
            distributeButtons.Add(button);
        }
        refreshOptions += () =>
        {
            var count = s.AlignableObjectCount;
            foreach (var button in alignButtons) button.IsEnabled = count >= 1;
            foreach (var button in distributeButtons) button.IsEnabled = count >= 3;
        };
        var alignGroup = Ui.Row(1, alignButtons.ToArray());
        var distributeGroup = Ui.Row(1, distributeButtons.ToArray());
        var alignmentActions = Ui.Row(5, alignGroup, distributeGroup);
        alignmentActions.Resources[Icons.StyleResource] = IconStyle.Filled;
        alignmentActions.Margin = new Avalonia.Thickness(10, 0, 0, 0);
        row.Children.Add(alignmentActions);
        var flips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Avalonia.Thickness(10, 0, 0, 0) };
        flips.Resources[Icons.StyleResource] = IconStyle.Filled;
        foreach (var horizontal in new[] { true, false })
        {
            var button = new Button { Classes = { "flat", "alignment" }, Padding = new Avalonia.Thickness(4, 0), HorizontalContentAlignment = HorizontalAlignment.Center, Width = 28, Name = horizontal ? "FlipHorizontal" : "FlipVertical",
                Content = Icons.Create(Icons.Packed(horizontal ? "flip-x" : "flip-y"), 16) };
            Locale.Tip(button, Locale.T(horizontal ? "Flip Layer Horizontal" : "Flip Layer Vertical"));
            button.Click += (_, _) => { s.FlipLayers(horizontal); refreshOptions?.Invoke(); };
            refreshOptions += () => button.IsEnabled = s.ActiveLayer != null && !s.IsInteracting;
            flips.Children.Add(button);
        }
        row.Children.Add(flips);
        var turns = Ui.Row(2);
        turns.Margin = new Avalonia.Thickness(8, 0, 0, 0);
        foreach (var (angle, name, tip, glyph) in new[]
        {
            (-90, "RotateLeft", "Rotate Layer 90° Counterclockwise", "rotate-left"),
            (90, "RotateRight", "Rotate Layer 90° Clockwise", "rotate-right")
        })
        {
            var button = Ui.IconButton(Icons.Packed(glyph), tip, () => s.RotateLayers(angle));
            button.Classes.Add("flat");
            button.Classes.Add("alignment");
            button.Name = name;
            button.Width = 28;
            button.MinWidth = 0;
            button.Padding = default;
            refreshOptions += () => button.IsEnabled = s.ActiveLayer != null && !s.IsInteracting;
            turns.Children.Add(button);
        }
        row.Children.Add(turns);
        refreshOptions?.Invoke();
    }
}
