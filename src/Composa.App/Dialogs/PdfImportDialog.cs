using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Composa.IO;
using SkiaSharp;

namespace Composa.App.Dialogs;

internal sealed record PdfImportOptions(int[] Pages, PdfImportMode Mode, int Dpi);

internal static class PdfImportDialog
{
    public static async Task<PdfImportOptions?> Show(Window owner, string path, int count)
    {
        if (count < 1) throw new InvalidDataException("The PDF contains no pages.");
        var list = new ListBox
        {
            ItemsSource = Enumerable.Range(1, count).Select(page => $"{Locale.T("Page")} {page}").ToArray(),
            SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle,
            Height = 260,
            Width = 144,
            SelectedIndex = 0
        };
        var preview = new Image { Width = 330, Height = 260, Stretch = Stretch.Uniform };
        var mode = new ComboBox
        {
            ItemsSource = new[] { Locale.T("Page as one layer"), Locale.T("Preserve PDF layers") },
            SelectedIndex = 0, MinWidth = 210
        };
        var dpi = new NumericUpDown { Minimum = 24, Maximum = 1200, Value = 144, Increment = 1, FormatString = "0", Width = 125 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 490 };
        var content = Ui.Column(10,
            Ui.Label(Path.GetFileName(path)),
            Ui.Row(12, Ui.Column(4, Ui.Label("Pages"), list), preview),
            Ui.Row(12, Ui.Label("Import mode"), mode, Ui.Label("Resolution (PPI)"), dpi),
            status);
        var dialog = new DialogWindow("Import PDF", content, "Import");
        dialog.ValidateAccept = () => list.SelectedItems?.Count > 0 && dpi.Value is >= 24 and <= 1200;
        using var closed = new CancellationTokenSource();
        Bitmap? current = null;
        int generation = 0;

        async Task UpdatePreview()
        {
            var page = list.SelectedIndex;
            var revision = ++generation;
            dialog.CanAccept = list.SelectedItems?.Count > 0;
            status.Text = page < 0 ? Locale.T("Select at least one page.") : "";
            if (page < 0) return;
            try
            {
                using var pixels = await Task.Run(() => PdfImporter.Preview(path, page), closed.Token);
                if (closed.IsCancellationRequested || revision != generation) return;
                using var png = pixels.Encode(SKEncodedImageFormat.Png, 100);
                using var stream = png.AsStream();
                var bitmap = new Bitmap(stream);
                preview.Source = bitmap;
                current?.Dispose();
                current = bitmap;
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (!closed.IsCancellationRequested && revision == generation) status.Text = Locale.Message(error.Message);
            }
        }

        list.SelectionChanged += (_, _) => _ = UpdatePreview();
        dialog.Opened += (_, _) => _ = UpdatePreview();
        try
        {
            if (!await dialog.Ask(owner)) return null;
            var pages = list.SelectedItems!.Cast<string>()
                .Select(item => Array.IndexOf((string[])list.ItemsSource!, item)).Order().ToArray();
            return new(pages, (PdfImportMode)mode.SelectedIndex, (int)dpi.Value!.Value);
        }
        finally
        {
            closed.Cancel();
            preview.Source = null;
            current?.Dispose();
        }
    }
}
