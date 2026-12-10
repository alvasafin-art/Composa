using Avalonia.Controls;
using Composa.Filters;

namespace Composa.App.Dialogs;

public static partial class AdjustmentDialogs
{
    private static Control ChannelMixerEditor(ChannelMixerAdjustment mixer, Action<Adjustment> update, out Action reset)
    {
        var outputHost = new Border(); var rows = new StackPanel { Spacing = 8 }; var outputIndex = 0; var refreshing = false; ComboBox? presets = null;
        void SyncPreset()
        { if (presets == null) return; refreshing = true; presets.SelectedItem = ChannelMixerAdjustment.Presets.FirstOrDefault(p => p.Value.ContentEquals(mixer)).Key ?? "Custom"; refreshing = false; }
        var total = Ui.Label("", Palette.Secondary); total.Name = "MixerTotal";
        void BuildRows()
        {
            rows.Children.Clear(); var index = mixer.Monochrome ? 3 : outputIndex; var row = mixer.Row(index).Normalized(); var defaults = new ChannelMixerAdjustment().Row(index);
            void Total() => total.Text = string.Format(Locale.T("Total: {0:0.0}%"), row.Total);
            void Set(ChannelMix next) { row = next.Normalized(); update(mixer = mixer.WithRow(index, row)); Total(); SyncPreset(); }
            rows.Children.Add(AdjustmentSlider("Red", row.Red, ChannelMix.Min, ChannelMix.Max, v => Set(row with { Red = v }), .1, "0.0", reset: defaults.Red));
            rows.Children.Add(AdjustmentSlider("Green", row.Green, ChannelMix.Min, ChannelMix.Max, v => Set(row with { Green = v }), .1, "0.0", reset: defaults.Green));
            rows.Children.Add(AdjustmentSlider("Blue", row.Blue, ChannelMix.Min, ChannelMix.Max, v => Set(row with { Blue = v }), .1, "0.0", reset: defaults.Blue));
            rows.Children.Add(AdjustmentSlider("Constant", row.Constant, ChannelMix.Min, ChannelMix.Max, v => Set(row with { Constant = v }), .1, "0.0", reset: defaults.Constant));
            Total();
        }
        void BuildOutput()
        {
            var names = mixer.Monochrome ? new[] { "Gray" } : new[] { "Red", "Green", "Blue" };
            var output = Ui.Combo(names, mixer.Monochrome ? "Gray" : names[outputIndex], Locale.T, v => { if (refreshing) return; if (!mixer.Monochrome) outputIndex = Array.IndexOf(names, v); BuildRows(); }, double.NaN);
            output.Name = "MixerOutput"; output.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            outputHost.Child = output; BuildRows();
        }
        var mono = Ui.Switch("Monochrome", mixer.Monochrome, v => { if (refreshing) return; update(mixer = mixer with { Monochrome = v }); BuildOutput(); SyncPreset(); }); mono.Name = "MixerMonochrome";
        void ApplyPreset(ChannelMixerAdjustment next)
        { mixer = next; update(mixer); refreshing = true; mono.IsChecked = mixer.Monochrome; refreshing = false; BuildOutput(); }
        var selected = ChannelMixerAdjustment.Presets.FirstOrDefault(p => p.Value.ContentEquals(mixer)).Key ?? "Custom";
        presets = Ui.Combo(new[] { "Custom" }.Concat(ChannelMixerAdjustment.Presets.Keys), selected, Locale.T, v => { if (!refreshing && v != "Custom") ApplyPreset(ChannelMixerAdjustment.Presets[v]); }, double.NaN); presets.Name = "MixerPreset";
        reset = () =>
        {
            var index = mixer.Monochrome ? 3 : outputIndex;
            update(mixer = mixer.WithRow(index, new ChannelMixerAdjustment().Row(index)));
            BuildRows();
            SyncPreset();
        };
        Locale.Tip(total, "Sum of source contributions, excluding Constant. Totals above 100% can clip highlights; negative coefficients subtract source color.");
        BuildOutput(); return Ui.Column(10, PanelParameter.Labeled("Preset", presets), mono, PanelParameter.Labeled("Output channel", outputHost),
            Ui.Label(Locale.T("Source contributions (%)"), Palette.Secondary), rows, total);
    }
}
