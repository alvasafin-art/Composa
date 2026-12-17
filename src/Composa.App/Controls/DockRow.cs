using Avalonia.Controls;
using Avalonia.Media;

namespace Composa.App.Controls;

/// <summary>Selection and drag feedback take precedence over a passive row hover.</summary>
internal static class DockRow
{
    // A command keeps its full hit area. Only its text and both icon sets change tone.
    internal static void SupportingAction(Button button, IBrush? resting = null)
    {
        var quiet = resting ?? Palette.Secondary;
        void Update()
        {
            var brush = button.IsPointerOver || button.IsFocused ? Palette.Foreground : quiet;
            if (button.Foreground == brush) return;
            button.Foreground = brush;
            button.Resources["ComposaForeground"] = brush;
        }
        button.HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        button.VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center;
        button.PointerEntered += (_, _) => Update();
        button.PointerExited += (_, _) => Update();
        button.GotFocus += (_, _) => Update();
        button.LostFocus += (_, _) => Update();
        Update();
    }

    internal static void EnableHover(Border row)
    {
        row.CornerRadius = Palette.FieldRadius;
        row.PointerEntered += static (sender, _) =>
        {
            if (sender is Border item && item.Background == Brushes.Transparent) item.Background = Palette.Hover;
        };
        row.PointerExited += static (sender, _) =>
        {
            if (sender is Border item && item.Background == Palette.Hover) item.Background = Brushes.Transparent;
        };
    }

    internal static void Select(Border row, bool selected) =>
        row.Background = selected ? Palette.Selected : row.IsPointerOver ? Palette.Hover : Brushes.Transparent;
}
