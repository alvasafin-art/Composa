using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Composa.App.Controls;
using Composa.IO;
using SkiaSharp;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

internal sealed record PdfImportOptions(int[] Pages, PdfImportMode Mode, int Dpi);

internal static class PdfImportDialog
{
    private static string PageLabel(int index) => $"{Locale.T("Page")} {index + 1}";

    public static async Task<PdfImportOptions?> Show(Window owner, string path, int count)
    {
        if (count < 1) throw new InvalidDataException("The PDF contains no pages.");
        var list = PageList(count);
        var selectedCount = Caption("");
        var pageName = Caption("");
        var preview = new Image { Stretch = Stretch.Uniform };
        var previewStatus = Caption("");
        previewStatus.HorizontalAlignment = HorizontalAlignment.Center;
        previewStatus.VerticalAlignment = VerticalAlignment.Center;
        var previewSurface = new Grid
        {
            Margin = new Thickness(16),
            Children = { preview, previewStatus }
        };

        var mode = SetupInput(new ComboBox
        {
            ItemsSource = new[] { Locale.T("Page as one layer"), Locale.T("Preserve PDF layers") },
            SelectedIndex = 0
        });
        var dpi = SetupInput(new NumericUpDown
        {
            Minimum = 24, Maximum = 1200, Value = 144, Increment = 1, FormatString = "0",
            ShowButtonSpinner = false
        });
        foreach (var field in new TemplatedControl[] { mode, dpi })
        {
            field.CornerRadius = Palette.Capsule;
            field.Padding = new Thickness(12, 0);
        }
        var settings = Scroll(Ui.Column(14, Field("Import mode", mode), Field("Resolution (PPI)", dpi)));
        settings.Margin = new Thickness(14);
        var screen = owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary;
        var screenWidth = screen == null ? 1024 : screen.WorkingArea.Width / screen.Scaling;
        var screenHeight = screen == null ? 800 : screen.WorkingArea.Height / screen.Scaling;
        var columns = PaintLayout.Columns(screenWidth < 820 ? "130,*,196" : "174,*,236", 1,
            Pane("Pages", list, Palette.Panel, selectedCount),
            Pane("Preview", previewSurface, Palette.Pasteboard, pageName),
            Pane("Import settings", settings, Palette.Panel));
        columns.Background = Palette.Divider;

        var dialog = new DialogWindow("Import PDF", columns, "Import")
        {
            SizeToContent = SizeToContent.Manual, Width = Math.Min(890, screenWidth - 26),
            Height = Math.Min(550, screenHeight - 34)
        };
        var oldBody = (StackPanel)dialog.Content!;
        var buttons = dialog.FooterButtons;
        oldBody.Children.Clear();
        buttons.Margin = default;
        foreach (var button in buttons.Children.OfType<Button>())
        {
            button.Height = 32;
            button.Padding = new Thickness(12, 0);
            button.CornerRadius = Palette.Capsule;
        }
        var file = Ui.Label(Path.GetFileName(path), Palette.Secondary, 11);
        file.TextTrimming = TextTrimming.CharacterEllipsis;
        file.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(file, file.Text);
        var footer = new Border
        {
            BorderBrush = Palette.Divider, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(14, 9),
            Child = PaintLayout.Columns("*,Auto", 12, file, buttons)
        };
        dialog.Content = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"), Background = Palette.Window, Children = { columns, footer }
        };
        Grid.SetRow(footer, 1);

        bool CanImport() => list.SelectedItems?.Count > 0 && dpi.Value is >= 24 and <= 1200 && mode.SelectedIndex >= 0;
        dialog.ValidateAccept = CanImport;
        dpi.ValueChanged += (_, _) => dialog.CanAccept = CanImport();
        mode.SelectionChanged += (_, _) => dialog.CanAccept = CanImport();

        using var closed = new CancellationTokenSource();
        Bitmap? current = null;
        var generation = 0;
        var requestedPage = -2;
        AutomationProperties.SetName(selectedCount, Locale.T("Selected pages"));

        async Task UpdatePreview(int page)
        {
            selectedCount.Text = $"{list.SelectedItems?.Count ?? 0} / {count}";
            dialog.CanAccept = CanImport();
            if (page == requestedPage) return;
            requestedPage = page;
            var revision = ++generation;
            preview.Source = null;
            current?.Dispose();
            current = null;
            pageName.Text = page < 0 ? "" : PageLabel(page);
            previewStatus.Foreground = Palette.Secondary;
            previewStatus.Text = Locale.T(page < 0 ? "Select at least one page." : "Loading page preview…");
            if (page < 0) return;
            try
            {
                using var pixels = await Task.Run(() => PdfImporter.Preview(path, page), closed.Token);
                if (closed.IsCancellationRequested || revision != generation) return;
                using var png = pixels.Encode(SKEncodedImageFormat.Png, 100);
                using var stream = png.AsStream();
                current = new Bitmap(stream);
                preview.Source = current;
                previewStatus.Text = "";
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (closed.IsCancellationRequested || revision != generation) return;
                previewStatus.Text = Locale.Message(error.Message);
                previewStatus.Foreground = Palette.SettingsWarningText;
            }
        }

        list.SelectionChanged += (_, args) =>
        {
            var previous = list.SelectedItems?.Contains(requestedPage) == true ? requestedPage : list.SelectedIndex;
            _ = UpdatePreview(args.AddedItems.OfType<int>().LastOrDefault(previous));
        };
        dialog.Opened += (_, _) => _ = UpdatePreview(list.SelectedIndex);
        try
        {
            if (!await dialog.Ask(owner)) return null;
            var pages = list.SelectedItems!.Cast<int>().Order().ToArray();
            return new(pages, (PdfImportMode)mode.SelectedIndex, (int)dpi.Value!.Value);
        }
        finally
        {
            closed.Cancel();
            preview.Source = null;
            current?.Dispose();
        }
    }

    private static ListBox PageList(int count)
    {
        var list = new ListBox
        {
            ItemsSource = Enumerable.Range(0, count).ToArray(),
            ItemTemplate = new FuncDataTemplate<int>((page, _) =>
            {
                var icon = Icons.Create(Icons.Document, 15, Palette.Secondary);
                var label = Ui.Label(PageLabel(page), size: 12);
                label.VerticalAlignment = VerticalAlignment.Center;
                return Ui.Row(8, icon, label);
            }),
            SelectionMode = SelectionMode.Multiple,
            Padding = new Thickness(8),
            Background = Brushes.Transparent,
            SelectedIndex = 0
        };
        AutomationProperties.SetName(list, Locale.T("Pages"));
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(TemplatedControl.CornerRadiusProperty, Palette.Capsule),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(8, 0)),
                new Setter(Layoutable.MinHeightProperty, 34d),
                new Setter(Layoutable.MarginProperty, new Thickness(0, 0, 0, 2))
            }
        });
        list.Styles.Add(new Style(x => x.OfType<ListBoxItem>().Class(":selected").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, Palette.Selected) }
        });
        return list;
    }

    private static Control Pane(string title, Control body, IBrush background, TextBlock? detail = null)
    {
        var heading = Heading(title, 13);
        heading.VerticalAlignment = VerticalAlignment.Center;
        if (detail != null) detail.VerticalAlignment = VerticalAlignment.Center;
        var header = new Border
        {
            MinHeight = 40, Padding = new Thickness(14, 0), Background = Palette.Panel,
            BorderBrush = Palette.Divider, BorderThickness = new Thickness(0, 0, 0, 1),
            Child = detail == null ? heading : PaintLayout.Columns("*,Auto", 8, heading, detail)
        };
        Grid.SetRow(body, 1);
        return new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"), Background = background, Children = { header, body }
        };
    }
}
