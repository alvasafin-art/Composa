using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private async Task EditArtboard()
    {
        if (session is not { ActiveArtboard: { } board } target) return;
        var name = new TextBox { Text = board.Name, MaxLength = 200 };
        var x = Ui.Number(board.X, -Artboard.MaxPosition, Artboard.MaxPosition, _ => { }, width: 110);
        var y = Ui.Number(board.Y, -Artboard.MaxPosition, Artboard.MaxPosition, _ => { }, width: 110);
        var width = Ui.Number(board.Contents.Width, 1, DocumentLimits.MaxSide, _ => { }, width: 110);
        var height = Ui.Number(board.Contents.Height, 1, DocumentLimits.MaxSide, _ => { }, width: 110);
        var presets = new ComboBox { ItemsSource = new[] { Locale.T("Custom"), "1080 × 1080", "1080 × 1920", "1920 × 1080", "1200 × 628" }, SelectedIndex = 0 };
        var sizes = new (int Width, int Height)[] { (1080, 1080), (1080, 1920), (1920, 1080), (1200, 628) };
        presets.SelectionChanged += (_, _) =>
        {
            if (presets.SelectedIndex <= 0) return;
            var size = sizes[presets.SelectedIndex - 1];
            width.Value = size.Width;
            height.Value = size.Height;
        };
        var background = new TextBox
        {
            Text = board.Background is { } color ? $"#{color.Red:X2}{color.Green:X2}{color.Blue:X2}" : "",
            Watermark = Locale.T("Transparent"),
            MaxLength = 7
        };
        var body = Ui.Column(8, Ui.Label("Artboard Name"), name,
            Ui.Row(8, Ui.Label("X"), x, Ui.Label("Y"), y), presets,
            Ui.Row(8, Ui.Label("Width"), width, Ui.Label("Height"), height),
            Ui.Label("Artboard Background (#RRGGBB)"), background);
        if (!await new DialogWindow("Artboard Properties", body).Ask(this) || target.ActiveArtboard?.Id != board.Id) return;
        try
        {
            SKColor? backgroundColor = null;
            if (!string.IsNullOrWhiteSpace(background.Text))
            {
                if (!SKColor.TryParse(background.Text, out var parsed)) throw new ArgumentException(Locale.T("Enter a background color in #RRGGBB format."));
                backgroundColor = parsed;
            }
            target.SetArtboard(name.Text ?? "", SKRectI.Create((int)(x.Value ?? board.X), (int)(y.Value ?? board.Y),
                (int)(width.Value ?? board.Contents.Width), (int)(height.Value ?? board.Contents.Height)), backgroundColor);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        { await Prompts.Alert(this, "Artboard Properties", error.Message); }
    }

    private void DuplicateArtboard()
    {
        if (session is not { ActiveArtboard: { } board } target) return;
        var right = target.Artboards.Max(item => item.Bounds.Right) + 64;
        var x = right <= Artboard.MaxPosition ? right : target.Artboards.Min(item => item.X) - board.Contents.Width - 64;
        target.DuplicateArtboard(Locale.Message($"Copy of {board.Name}"), x, board.Y);
        canvas.FitAllArtboards();
    }

    private async Task DeleteArtboard()
    {
        if (session is not { ActiveArtboard: { } board } target) return;
        if (await Prompts.Confirm(this, "Delete Artboard", $"Delete “{board.Name}” and all its layers?", "Delete")
            && target.ActiveArtboard?.Id == board.Id)
            target.DeleteArtboard();
    }

    private async Task MoveLayersToArtboard()
    {
        if (session is not { ActiveArtboard: { } source } target) return;
        var boards = target.Artboards.Where(board => board.Id != source.Id).ToArray();
        var choices = new ComboBox { ItemsSource = boards.Select(board => board.Name).ToArray(), SelectedIndex = 0, MinWidth = 220 };
        if (boards.Length == 0 || !await new DialogWindow("Move Layers to Artboard", choices, "Move").Ask(this)
            || target.ActiveArtboard?.Id != source.Id || choices.SelectedIndex < 0) return;
        try { target.MoveSelectedLayersToArtboard(boards[choices.SelectedIndex].Id); }
        catch (InvalidOperationException error) { await Prompts.Alert(this, "Move Layers to Artboard", error.Message); }
    }

    private async Task ExportArtboards()
    {
        if (session is not { ActiveArtboard: { } active } target) return;
        var boards = target.CaptureProject().Artboards;
        var formats = new[] { ExportFormat.Png, ExportFormat.Jpeg, ExportFormat.Webp, ExportFormat.Tiff };
        var formatPicker = new ComboBox { ItemsSource = new[] { "PNG", "JPEG", "WebP", "TIFF" }, SelectedIndex = 0 };
        var checks = boards.Select(board => new CheckBox { Content = board.Name, IsChecked = board.Id == active.Id }).ToArray();
        var names = new StackPanel { Spacing = 2 };
        foreach (var check in checks) names.Children.Add(check);
        var body = Ui.Column(8, formatPicker, Ui.Row(8,
            Ui.TextButton("Select All", () => { foreach (var check in checks) check.IsChecked = true; }),
            Ui.TextButton("Active Artboard", () =>
            {
                for (var i = 0; i < boards.Count; i++) checks[i].IsChecked = boards[i].Id == active.Id;
            })), new ScrollViewer { Content = names, MaxHeight = 300, MinWidth = 260 });
        if (!await new DialogWindow("Export Artboards", body, "Export").Ask(this)) return;
        var selected = boards.Where((_, index) => checks[index].IsChecked == true).ToArray();
        if (selected.Length == 0 || formatPicker.SelectedIndex < 0) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = Locale.T("Export Artboards") });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } directory) return;
        var format = formats[formatPicker.SelectedIndex];
        var quality = jpegQuality;
        try
        {
            var paths = ArtboardExportPaths(selected, directory, format);
            if (!await ExportStep("Exporting artboards…", cancellation =>
            {
                for (var i = 0; i < selected.Length; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var board = selected[i].Contents;
                    using var raster = DocumentRenderer.Flatten(board);
                    var options = new RasterExportOptions(format, board.Width, board.Height, quality,
                        format == ExportFormat.Jpeg || format == ExportFormat.Tiff && board.ColorMode == CanvasColorMode.CMYK
                            ? ExportBackground.White : ExportBackground.Transparent, false, true);
                    using var ready = options.Prepare(raster);
                    ImageFiles.Save(ready ?? raster, paths[i], format, quality, board.Resolution, cancellation,
                        options.OutputMode(board.ColorMode), overwrite: false);
                }
            })) return;
            ShowNote(Locale.Message($"Exported {selected.Length} artboards."));
        }
        catch (Exception error) { await Prompts.Alert(this, "Couldn't export", error.Message); }
    }

    internal static string[] ArtboardExportPaths(IReadOnlyList<Artboard> boards, string directory, ExportFormat format)
    {
        var reserved = new HashSet<string>(Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName)!, StringComparer.OrdinalIgnoreCase);
        var invalid = Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*").ToHashSet();
        var extension = new RasterExportOptions(format, 1, 1, 90, ExportBackground.Transparent, false, true).Extension;
        var result = new string[boards.Count];
        for (var i = 0; i < boards.Count; i++)
        {
            var stem = new string(boards[i].Name.Select(character => invalid.Contains(character) || char.IsControl(character) ? '_' : character).ToArray());
            stem = stem[..Math.Min(stem.Length, 100)].Trim(' ', '.');
            if (stem.Length == 0) stem = "Artboard";
            var device = stem.Split('.')[0].ToUpperInvariant();
            if (device is "CON" or "PRN" or "AUX" or "NUL" || device.Length == 4 && (device.StartsWith("COM") || device.StartsWith("LPT")) && char.IsDigit(device[3]))
                stem = "_" + stem;
            var name = $"{stem}.{extension}";
            for (var suffix = 2; !reserved.Add(name); suffix++) name = $"{stem}-{suffix}.{extension}";
            result[i] = Path.Combine(directory, name);
        }
        return result;
    }
}
