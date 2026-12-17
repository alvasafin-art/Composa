using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.App.Dialogs;
using Composa.ColorManagement;
using SkiaSharp;

namespace Composa.App.Controls;

internal static class PaintLayout
{
    internal const int Width = 336;

    internal static Grid Columns(string widths, double gap, params Control[] cells)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(widths), ColumnSpacing = gap };
        for (int i = 0; i < cells.Length; ++i)
        {
            Grid.SetColumn(cells[i], i);
            grid.Children.Add(cells[i]);
        }
        return grid;
    }

    internal static Border Surface(Control contents) => new()
    {
        Background = Palette.Field, CornerRadius = Palette.FieldRadius, Child = contents
    };

    internal const int InputHeight = 28;

    internal static Border Input(Control contents) => new()
    {
        Background = Palette.PaintInput, CornerRadius = Palette.FieldRadius, Height = InputHeight,
        Padding = new Thickness(8, 2, 4, 2), Child = contents
    };

    internal static void FormatInput(ComboBox combo)
    {
        combo.MinHeight = 0;
        combo.Height = InputHeight;
        combo.HorizontalAlignment = HorizontalAlignment.Stretch;
        combo.VerticalContentAlignment = VerticalAlignment.Center;
        combo.Background = Palette.PaintInput;
        combo.CornerRadius = Palette.FieldRadius;
        combo.Padding = new Thickness(8, 0, 4, 0);
    }

    internal static TextBlock Caption(string text) => new()
    {
        Text = text, FontSize = 12, Foreground = Palette.Secondary, VerticalAlignment = VerticalAlignment.Center
    };

    internal static Control InlineColor(Window owner, RgbProfile profile, string fieldName, string pickerTitle,
        uint initial, Action<uint> changed, Action<ColorSwatch, SKColor, Action<SKColor>>? showPicker = null)
    {
        var swatch = new ColorSwatch
        {
            Width = 18, Height = 18, CornerRadius = new CornerRadius(3), Cursor = new Cursor(StandardCursorType.Hand)
        };
        uint color = initial;
        PaintValueField? hex = null;
        void SetHex(string value)
        {
            if (PaintValueField.TryRgb(value, out var rgb)) Apply(new SKColor(rgb | 0xFF000000));
        }
        hex = new PaintValueField(fieldName, 53, SetHex, showPicker == null ? null : value =>
        {
            if (value.TrimStart('#').Length == 6) SetHex(value);
        });
        AutomationProperties.SetName(hex, Locale.Message($"{Locale.T(pickerTitle)} (HEX)"));
        Locale.Tip(swatch, pickerTitle);
        void Paint()
        {
            swatch.Background = new SolidColorBrush(new SKColor(color).ToDisplay(profile, Ui.DisplayProfile(owner)));
            hex?.Show($"{color & 0xFFFFFF:X6}");
        }
        void Apply(SKColor value)
        {
            var next = ((uint)value & 0x00FFFFFF) | (initial & 0xFF000000);
            if (next == color) return;
            color = next;
            changed(color);
            Paint();
        }
        swatch.PointerPressed += async (_, e) =>
        {
            if (!e.GetCurrentPoint(swatch).Properties.IsLeftButtonPressed || TopLevel.GetTopLevel(swatch) is not Window window) return;
            e.Handled = true;
            var original = new SKColor(color);
            if (showPicker != null) { showPicker(swatch, original, Apply); return; }
            Apply(await Prompts.Color(window, pickerTitle, original, Apply, profile, swatch) ?? original);
        };
        Paint();
        var prefix = Caption("#");
        prefix.Margin = new Thickness(3, 0, 0, 0);
        return Ui.Row(1, swatch, prefix, hex);
    }
}
