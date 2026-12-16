using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Composa.App.Controls;

/// <summary>One stable row. Only whole controls move into the options sheet.</summary>
internal sealed class ToolOptionsPanel : Panel
{
    internal sealed class Field : Border
    {
        internal Border? Divider { get; init; }
    }

    private readonly Button more;
    private readonly List<Control> extra = [];
    private readonly Dictionary<Control, double> widths = [];
    private bool open;
    internal Button More => more;

    internal ToolOptionsPanel(Action<ToolOptionsPanel> toggle)
    {
        more = Ui.IconButton(Icons.MoreActions, "More tool options", () => toggle(this), 16);
        more.Name = "MoreToolOptions";
        more.Width = 38;
        more.MinWidth = more.MinHeight = 0;
        more.Height = 28;
        more.Padding = default;
        more.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(more);
    }

    internal void ShowExtra(WrapPanel sheet)
    {
        open = true;
        // A group boundary in the toolbar can become the start of the popup.
        if (extra.FirstOrDefault() is Field { Divider: { } divider }) divider.IsVisible = false;
        foreach (var field in extra)
        {
            Children.Remove(field);
            field.IsVisible = true;
            sheet.Children.Add(field);
        }
    }

    internal void Restore(WrapPanel sheet)
    {
        sheet.Children.Clear();
        if (extra.FirstOrDefault() is Field { Divider: { } divider }) divider.IsVisible = true;
        Children.AddRange(extra);
        open = false;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var natural = new Size(double.PositiveInfinity, 40);
        double total = 0;
        foreach (var child in Children)
        {
            if (child == more) continue;
            if (child.IsVisible || !widths.ContainsKey(child))
            {
                child.Measure(natural);
                widths[child] = child.DesiredSize.Width;
            }
            total += widths[child];
        }
        if (!open)
        {
            extra.Clear();
            more.IsVisible = total > availableSize.Width;
            double remaining = availableSize.Width - (more.IsVisible ? more.Width : 0);
            foreach (var child in Children)
            {
                if (child == more) continue;
                remaining -= widths[child];
                child.IsVisible = remaining >= 0;
                if (!child.IsVisible) extra.Add(child);
                else child.Measure(natural);
            }
        }
        more.Measure(natural);
        return new Size(Math.Min(availableSize.Width, total + (open ? more.Width : 0)), 40);
    }

    protected override Size ArrangeOverride(Size size)
    {
        double x = 0;
        foreach (var child in Children)
        {
            if (child == more || !child.IsVisible) continue;
            child.Arrange(new Rect(x, 0, child.DesiredSize.Width, size.Height));
            x += child.DesiredSize.Width;
        }
        if (more.IsVisible) more.Arrange(new Rect(Math.Max(0, Math.Min(x, size.Width - more.Width)), 0, more.Width, size.Height));
        return size;
    }
}
