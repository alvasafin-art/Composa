using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.App.Controls;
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
    private void EditArtboard()
    {
        if (session?.ActiveArtboard is not { IsPasteboard: false } board) return;
        session.FocusArtboard(board.Id);
        FocusProperty("ArtboardName");
    }

    private void BuildArtboardProperties(StackPanel body, Guid id)
    {
        // An inactive board may still be held by a history snapshot. Resolve the
        // current model at every edit, including after a resize or an undo.
        var binding = optionsTarget;
        Artboard? Current() => binding == optionsTarget && session?.ActiveArtboard is { IsPasteboard: false } live &&
            live.Id == id && session.ActiveLayer == null ? live : null;
        bool syncing = false;
        Action? refresh = null;
        var values = new List<NumericUpDown>();
        var sizes = new (int Width, int Height)[] { (1080, 1080), (1080, 1920), (1920, 1080), (1200, 628) }
            .Concat(ArtboardGroups.SelectMany(group => group.Sizes).Select(size => (size.Width, size.Height))).Distinct().ToArray();
        var preset = new ComboBox
        {
            Name = "ArtboardPreset", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = sizes.Select(size => $"{size.Width} × {size.Height}").Prepend(Locale.T("Custom")).ToArray()
        };
        AutomationProperties.SetName(preset, Locale.T("Size"));
        var name = new PaintValueField("ArtboardName", double.NaN, text => Apply(title: text))
        {
            MaxLength = Artboard.MaxNameLength, FontSize = 13, Height = 30, Padding = new Thickness(8, 0)
        };
        AutomationProperties.SetName(name, Locale.T("Artboard Name"));
        var swatch = new ColorSwatch { Width = 20, Height = 20, CornerRadius = new CornerRadius(4) };
        var pickerButton = new Button
        {
            Name = "ArtboardSwatch", Classes = { "flat" }, Content = swatch,
            Padding = default, Height = 28, Width = 28
        };
        Locale.Tip(pickerButton, "Background Color");
        AutomationProperties.SetName(pickerButton, Locale.T("Background Color"));
        var background = new PaintValueField("ArtboardBackground", double.NaN, text =>
        {
            if (text.Length == 0) Apply(clear: true);
            else if (PaintValueField.TryRgb(text, out var rgb)) Apply(backgroundColor: new SKColor(rgb | 0xff000000));
            else ShowProblem(Locale.T("Enter a background color in #RRGGBB format."));
        }) { PlaceholderText = Locale.T("Transparent"), MaxLength = 7, Height = 28, FontSize = 13 };
        AutomationProperties.SetName(background, Locale.T("Artboard Background (#RRGGBB)"));
        var remove = Ui.IconButton(Icons.Trash, "Remove artboard background", () => Apply(clear: true));
        remove.Name = "RemoveArtboardBackground";
        pickerButton.Click += (_, _) =>
        {
            if (!CanPickColor || session is not { } owner || Current() is not { } selected) return;
            var pending = selected.Background ?? SKColors.White;
            var picker = ColorPicker(owner, pending);
            var edit = new ColorEdit(this, owner, null);
            picker.Changed += color => edit.Preview(() =>
            {
                pending = color;
                Paint(color);
            });
            _ = ShowLocalColor(pickerButton, "Background Color", picker, picker.Set, edit, accept =>
            {
                if (accept) Apply(backgroundColor: pending);
                else Sync();
            });
        };

        void Paint(SKColor? color)
        {
            swatch.Background = new SolidColorBrush((color ?? SKColors.Transparent).ToDisplay(session!.Document.Profile, DisplayProfile));
            background.Show(color is { } c ? $"#{c.Red:X2}{c.Green:X2}{c.Blue:X2}" : "");
            remove.IsEnabled = color != null;
        }

        void Sync()
        {
            if (syncing || Current() is not { } board) return;
            syncing = true;
            try
            {
                name.Show(board.Name);
                var bounds = board.Bounds;
                int[] fields = [bounds.Left, bounds.Top, bounds.Width, bounds.Height];
                for (int i = 0; i < fields.Length; i++) values[i].Value = fields[i];
                preset.SelectedIndex = Array.IndexOf(sizes, (bounds.Width, bounds.Height)) + 1;
                Paint(board.Background);
            }
            finally { syncing = false; }
        }

        void Apply(string? title = null, SKRectI? rect = null, SKColor? backgroundColor = null, bool clear = false)
        {
            if (syncing || Current() is not { } board || session!.IsInteracting || IsDragging) return;
            try
            {
                session.SetArtboard(title ?? board.Name, rect ?? board.Bounds, clear ? null : backgroundColor ?? board.Background);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            { ShowProblem(Locale.Message(error.Message)); }
            finally { refresh?.Invoke(); }
        }

        Border Field(string label, string key, int index)
        {
            var number = Ui.Number(index < 2 ? 0 : 1, index < 2 ? -Artboard.MaxPosition : 1,
                index < 2 ? Artboard.MaxPosition : DocumentLimits.MaxSide, value =>
            {
                if (syncing || Current() is not { } board) return;
                var b = board.Bounds;
                var n = (int)Math.Round(value);
                Apply(rect: SKRectI.Create(index == 0 ? n : b.Left, index == 1 ? n : b.Top,
                    index == 2 ? n : b.Width, index == 3 ? n : b.Height));
            });
            number.Name = "Artboard" + key;
            values.Add(number);
            var field = GeometryCell(Ui.Label(label), number);
            AutomationProperties.SetName(number, Locale.T(key));
            return field;
        }

        preset.SelectionChanged += (_, _) =>
        {
            if (syncing || Current() is not { } board || preset.SelectedIndex < 1) return;
            var size = sizes[preset.SelectedIndex - 1];
            Apply(rect: SKRectI.Create(board.X, board.Y, size.Width, size.Height));
        };
        body.Children.Add(Ui.EditableSurface(PaintLayout.Surface(name), name));
        body.Children.Add(InspectorHeading("Position and size"));
        body.Children.Add(PropertyPair(Field("X", "X", 0), Field("Y", "Y", 1), 184));
        body.Children.Add(PropertyPair(Field("W", "Width", 2), Field("H", "Height", 3), 184));
        body.Children.Add(preset);
        body.Children.Add(InspectorRule());
        body.Children.Add(InspectorHeading("Background"));
        var color = Ui.EditableSurface(PaintLayout.Surface(PaintLayout.Columns("Auto,*", 4, pickerButton, background)), background);
        body.Children.Add(InspectorRail(color, remove));
        refresh = Sync;
        refreshOptions += refresh;
        Sync();
    }

    private void DuplicateArtboard()
    {
        if (session is not { ActiveArtboard: { IsPasteboard: false } board } target) return;
        var right = target.Artboards.Max(item => item.Bounds.Right) + 64;
        var x = right <= Artboard.MaxPosition ? right : target.Artboards.Min(item => item.X) - board.Contents.Width - 64;
        target.DuplicateArtboard(Locale.Message($"Copy of {board.Name}"), x, board.Y);
        canvas.FitAllArtboards();
    }

    private async Task DeleteArtboard()
    {
        if (session is not { ActiveArtboard: { IsPasteboard: false } board } target) return;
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
        if (session is not { ActiveArtboard: { } active, Artboards.Count: > 0 } target) return;
        var boards = target.CaptureProject().Artboards;
        var formats = new[] { ExportFormat.Png, ExportFormat.Jpeg, ExportFormat.Webp, ExportFormat.Tiff };
        var formatPicker = new ComboBox { ItemsSource = new[] { "PNG", "JPEG", "WebP", "TIFF" }, SelectedIndex = 0 };
        var checks = boards.Select(board => new CheckBox { Content = board.Name, IsChecked = active.IsPasteboard || board.Id == active.Id }).ToArray();
        var names = new StackPanel { Spacing = 2 };
        foreach (var check in checks) names.Children.Add(check);
        var selectActive = Ui.TextButton("Active Artboard", () =>
        {
            for (var i = 0; i < boards.Count; i++) checks[i].IsChecked = boards[i].Id == active.Id;
        });
        selectActive.IsEnabled = !active.IsPasteboard;
        var body = Ui.Column(8, formatPicker, Ui.Row(8,
            Ui.TextButton("Select All", () => { foreach (var check in checks) check.IsChecked = true; }),
            selectActive), new ScrollViewer { Content = names, MaxHeight = 300, MinWidth = 260 });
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
            if (!await ExportStep("Exporting artboards…",
                cancellation => WriteArtboards(selected, paths, format, quality, cancellation))) return;
            ShowNote(Locale.Message($"Exported {selected.Length} artboards."));
        }
        catch (Exception error) { await Prompts.Alert(this, "Couldn't export", error.Message); }
    }

    internal static void WriteArtboards(IReadOnlyList<Artboard> boards, IReadOnlyList<string> paths,
        ExportFormat format, int quality, CancellationToken cancellation)
    {
        var options = boards.Select(artboard =>
        {
            var board = artboard.Contents;
            var background = format == ExportFormat.Jpeg || format == ExportFormat.Tiff && board.ColorMode == CanvasColorMode.CMYK
                ? ExportBackground.White : ExportBackground.Transparent;
            var output = new RasterExportOptions(format, board.Width, board.Height, quality, background, false, true);
            if (!output.Fits(board.WorkingDepth))
                throw new IOException($"“{artboard.Name}” ({board.Width} × {board.Height}) exceeds the {format} export size limit.");
            return output;
        }).ToArray();

        var staged = paths.Select(path => path + "." + Guid.NewGuid().ToString("N") + ".tmp").ToArray();
        try
        {
            for (var i = 0; i < boards.Count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var board = boards[i].Contents;
                using var raster = DocumentRenderer.Flatten(board);
                using var ready = options[i].Prepare(raster);
                ImageFiles.Save(ready ?? raster, staged[i], format, quality, board.Resolution, cancellation,
                    options[i].OutputMode(board.ColorMode), overwrite: false);
            }

            cancellation.ThrowIfCancellationRequested();
            for (var i = 0; i < paths.Count; i++) File.Move(staged[i], paths[i]);
        }
        finally
        {
            foreach (var path in staged) File.Delete(path);
        }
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
