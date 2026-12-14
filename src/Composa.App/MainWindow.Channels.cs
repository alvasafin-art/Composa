using Avalonia.Controls;
using Composa.App.Dialogs;

namespace Composa.App;

public sealed partial class MainWindow
{
    private async Task NewAlphaChannel(bool fromSelection)
    {
        var target = session; if (target == null || canvas.IsDragging) return;
        if (fromSelection && target.Selection == null) { ShowProblem("Make a selection before saving it as a channel."); return; }
        var number = 1; while (target.Document.AlphaChannels.ContainsKey("Alpha " + number)) number++;
        var name = new TextBox { Text = Locale.Message("Alpha " + number), Width = 280, MaxLength = 200 };
        var selection = new Controls.EditorSwitch { Content = Locale.T("Use current selection"), IsChecked = fromSelection, IsEnabled = target.Selection != null };
        var white = new Controls.EditorSwitch { Content = Locale.T("Start with white (reveal all)"), IsEnabled = !fromSelection };
        selection.IsCheckedChanged += (_, _) => white.IsEnabled = selection.IsChecked != true;
        var dialog = new DialogWindow("New Alpha Channel", Ui.Column(12, Ui.Row(10, Ui.Label(Locale.T("Name")), name), selection, white));
        void Validate() => dialog.CanAccept = !string.IsNullOrWhiteSpace(name.Text) && !target.Document.AlphaChannels.ContainsKey(name.Text.Trim());
        name.TextChanged += (_, _) => Validate(); Validate();
        if (!await dialog.Ask(this) || !sessions.Contains(target)) return;
        try { target.AddAlphaChannel(name.Text ?? "", selection.IsChecked == true, white.IsChecked == true); }
        catch (Exception error) { ShowProblem(error.Message); }
    }

    private async Task RenameAlphaChannel(string original)
    {
        var target = session; if (target == null || canvas.IsDragging) return;
        var name = new TextBox { Text = original, Width = 280, MaxLength = 200 };
        var dialog = new DialogWindow("Rename Alpha Channel", Ui.Row(10, Ui.Label(Locale.T("Name")), name));
        void Validate() => dialog.CanAccept = !string.IsNullOrWhiteSpace(name.Text) &&
            (name.Text.Trim().Equals(original, StringComparison.OrdinalIgnoreCase) || !target.Document.AlphaChannels.ContainsKey(name.Text.Trim()));
        name.TextChanged += (_, _) => Validate(); Validate();
        if (!await dialog.Ask(this) || !sessions.Contains(target)) return;
        try { target.RenameAlphaChannel(original, name.Text ?? ""); } catch (Exception error) { ShowProblem(error.Message); }
    }

    internal async Task SaveSelectionChannel()
    {
        if (session is not { Selection: { } selection } target) return;
        var artboard = target.ActiveArtboard?.Id;
        var channels = target.Document.AlphaChannels;
        var number = 1;
        while (channels.ContainsKey(Locale.Message("Selection " + number))) number++;
        var name = new TextBox { Text = Locale.Message("Selection " + number), Width = 280, MaxLength = 200 };
        var message = Ui.Label("", Palette.SettingsWarningText);
        message.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        message.MaxWidth = 320;
        var warning = Ui.Warning(message);
        var dialog = new DialogWindow("Save Selection", Ui.Column(8, Ui.Row(10, Ui.Label(Locale.T("Name")), name), warning));
        void Validate()
        {
            var entered = name.Text?.Trim() ?? "";
            var atLimit = channels.Count >= 64 && !channels.ContainsKey(entered);
            message.Text = atLimit ? Locale.Message("The project already has 64 alpha channels. Enter an existing name to replace it.") : "";
            warning.IsVisible = atLimit;
            dialog.CanAccept = entered.Length > 0 && !atLimit;
        }
        name.TextChanged += (_, _) => Validate();
        Validate();
        bool SameTarget() => sessions.Contains(target) && target.ActiveArtboard?.Id == artboard &&
            ReferenceEquals(channels, target.Document.AlphaChannels) && ReferenceEquals(selection, target.Selection);
        if (!await dialog.Ask(this) || !SameTarget()) return;
        var chosen = name.Text!.Trim();
        if (channels.TryGetValue(chosen, out var existing))
        {
            if (!await Prompts.Confirm(this, "Replace alpha channel?", $"Replace the saved alpha channel \"{chosen}\"?", "Replace"))
                return;
            if (!SameTarget() || !channels.TryGetValue(chosen, out var current) || !ReferenceEquals(existing, current))
                return;
        }
        try { target.SaveSelection(chosen); }
        catch (Exception error) { ShowProblem(error.Message); }
    }
    private async Task LoadSelectionChannel()
    {
        var target = session!; var names = target.Document.AlphaChannels.Keys.ToArray();
        if (names.Length == 0) return;
        var selected = names[0];
        var choices = Ui.Combo(names, selected, n => n, n => selected = n, 280);
        var mode = Composa.Selections.SelectionMode.Replace;
        var operation = Ui.Combo(Enum.GetValues<Composa.Selections.SelectionMode>(), mode, m => m.ToString(), m => mode = m, 150);
        var body = Ui.Column(10, Ui.Row(10, Ui.Label(Locale.T("Channel")), choices), Ui.Row(10, Ui.Label(Locale.T("Operation")), operation));
        var dialog = new DialogWindow("Load Selection", body);
        body.Children.Add(Ui.TextButton("Delete saved channel", () => { target.DeleteSelectionChannel(selected); dialog.Close(false); }));
        if (await dialog.Ask(this)) target.LoadSelection(selected, mode);
    }
}
