using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Dialogs;

internal static class RasterExportDialog
{
    private const int ReducedPreviewSide = 2048;
    private const int ExactPreviewSide = 8192;
    private const long ExactPreviewPixels = 9_000_000;

    public static async Task<RasterExportOptions?> Show(Window owner, SKBitmap source, Document document,
        string title, ExportFormat initialFormat, int initialQuality)
    {
        var display = Ui.DisplayProfile(owner);
        var depth = Pixels.DepthOf(source);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        var generation = 0;
        var width = Number("Width, px", source.Width, DocumentLimits.MaxSide, 145);
        var height = Number("Height, px", source.Height, DocumentLimits.MaxSide, 145);
        var quality = Number("Quality", initialQuality, 100, 58);
        quality.Name = "ExportQuality";
        width.Name = "ExportWidth";
        height.Name = "ExportHeight";
        var qualitySlider = QualitySlider(initialQuality);
        var factors = new[] { .25, .5, .75, 1, 1.5, 2, 3 };
        var custom = factors.Length;
        var scale = new ComboBox
        {
            Name = "ExportScale", ItemsSource = factors.Select(factor => factor.ToString("0 %")).Append(Locale.T("Custom")).ToArray(),
            SelectedIndex = Array.IndexOf(factors, 1d), Width = 218, Height = 30, Padding = new Thickness(12, 0)
        };
        AutomationProperties.SetName(scale, Locale.T("Scale"));

        var link = new ToggleButton
        {
            Name = "LinkExportDimensions", Classes = { "layout-toggle" }, IsChecked = true,
            Width = 30, Height = 28, MinWidth = 0, MinHeight = 0, Padding = default,
            CornerRadius = Palette.Capsule, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 1),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
        };
        void SetLinkIcon()
        {
            var linked = link.IsChecked == true;
            link.Content = Icons.Create(linked ? Icons.Link : Icons.Unlink, 15);
            var description = Locale.T(linked ? "Unlink proportions" : "Link proportions");
            AutomationProperties.SetName(link, description);
            Locale.Tip(link, description);
        }
        SetLinkIcon();
        link.IsCheckedChanged += (_, _) => SetLinkIcon();

        var convert = Ui.Switch("Convert to sRGB", document.ColorMode != CanvasColorMode.CMYK, _ => { });
        var metadata = Ui.Switch("Keep metadata", false, _ => { });
        Locale.Tip(metadata, "Include the document resolution (PPI). Camera metadata is not stored in the project.");
        var formats = Enum.GetValues<ExportFormat>();
        string[] names = ["PNG", "JPEG", "WebP", "TIFF"];
        Button[] choices = names.Select(name => new RadioButton { Content = name, GroupName = "ExportFormat" }).ToArray();
        Button[] zoom = new[] { "Fit", "100%" }.Select(label => new RadioButton
            { Content = Locale.T(label), GroupName = "ExportZoom" }).ToArray();
        var zoomRow = Ui.Segments(zoom);
        zoomRow.Width = 148;
        zoomRow.HorizontalAlignment = HorizontalAlignment.Right;
        var format = initialFormat;
        var background = ExportBackground.Transparent;
        var checkerboard = Checkerboard();
        IBrush[] swatches = [Brushes.White, Brushes.Black, checkerboard];
        string[] backgroundNames = ["White", "Black", "Transparent"];
        var rings = new Border[swatches.Length];
        var backgrounds = new Button[swatches.Length];
        for (var index = 0; index < backgrounds.Length; index++)
        {
            var circle = new Ellipse { Width = 20, Height = 20, Fill = swatches[index], Stroke = Palette.Edge, StrokeThickness = 1,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            rings[index] = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
                BorderThickness = new Thickness(1.5), Child = circle };
            var button = backgrounds[index] = new Button { HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center };
            button.Content = rings[index];
            button.Classes.Add("flat");
            button.Width = button.Height = 30;
            button.MinWidth = button.MinHeight = 0;
            button.Padding = default;
            var caption = Locale.T(backgroundNames[index]);
            Locale.Tip(button, caption);
            AutomationProperties.SetName(button, caption);
        }

        var frame = new Image { Name = "ExportPreview", Stretch = Stretch.Uniform };
        var screen = owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary;
        var scaling = screen?.Scaling ?? 1;
        var frameWidth = Math.Clamp((screen?.WorkingArea.Width ?? 1200) / scaling - 410, 180, 552);
        var frameHeight = Math.Clamp((screen?.WorkingArea.Height ?? 800) / scaling - 160, 150, 369);
        var stage = new ScrollViewer
        {
            Width = frameWidth, Height = frameHeight,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new Border { Child = frame, Background = checkerboard,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        var actualPixels = false;
        var exactPreview = false;
        void UpdateZoom()
        {
            if (frame.Source is not Bitmap bitmap) return;
            var useActual = exactPreview && actualPixels;
            var size = bitmap.PixelSize;
            var factor = useActual ? 1 : Math.Min(frameWidth / size.Width, frameHeight / size.Height);
            frame.Width = Math.Round(size.Width * factor);
            frame.Height = Math.Round(size.Height * factor);
            stage.HorizontalScrollBarVisibility = stage.VerticalScrollBarVisibility =
                useActual ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            ((RadioButton)zoom[useActual ? 1 : 0]).IsChecked = true;
            zoom[1].IsEnabled = exactPreview;
        }
        for (var index = 0; index < zoom.Length; index++)
        {
            var actual = index == 1;
            zoom[index].Click += (_, _) => { actualPixels = actual; UpdateZoom(); };
        }
        ((RadioButton)zoom[0]).IsChecked = true;
        zoom[1].IsEnabled = false;

        var filename = Ui.Label("", size: 13, weight: FontWeight.SemiBold);
        filename.TextTrimming = TextTrimming.CharacterEllipsis;
        filename.MaxWidth = Math.Max(100, frameWidth - 110);
        var info = Ui.Label("", Palette.Secondary, 12);
        var sizeError = Ui.Label("", Palette.Secondary, 12);
        sizeError.MaxWidth = 336;
        sizeError.TextWrapping = TextWrapping.Wrap;
        sizeError.IsVisible = false;
        var formatRow = Ui.Segments(choices);
        formatRow.Name = "ExportFormats";
        var qualityRow = Row("Quality", Ui.Row(10, qualitySlider, quality));
        qualityRow.Name = "ExportQualityRow";
        var dimensions = Ui.Row(8, Ui.Column(5, Caption("Width, px"), width), link, Ui.Column(5, Caption("Height, px"), height));
        var settings = Ui.Column(20,
            Ui.Column(11, Ui.Column(7, Ui.Label(Locale.T("Format"), weight: FontWeight.SemiBold), formatRow), qualityRow),
            Ui.Column(10, dimensions, Row("Scale", scale), sizeError),
            Ui.Column(8, Ui.Row(13, Caption("Background"), Ui.Row(8, backgrounds)), convert, metadata));
        settings.Width = 336;
        settings.VerticalAlignment = VerticalAlignment.Top;
        var preview = Ui.Column(10, zoomRow, stage);
        preview.Width = frameWidth;
        preview.VerticalAlignment = VerticalAlignment.Top;
        var body = Ui.Column(18, Ui.Label(Locale.T("Export Image"), size: 19, weight: FontWeight.SemiBold),
            Ui.Row(36, preview, settings));
        var dialog = new DialogWindow("Export Image", body, "Save");
        var panel = (StackPanel)dialog.Content!;
        panel.Margin = new Thickness(22, 19, 22, 16);
        var buttons = dialog.FooterButtons;
        panel.Children.Remove(buttons);
        buttons.Margin = default;
        foreach (var button in buttons.Children.OfType<Button>())
        {
            button.Padding = new Thickness(16, 0);
            button.Height = 32;
            button.MinWidth = 82;
        }
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 19, 0, 0) };
        footer.Children.Add(Ui.Row(10, filename, info));
        Grid.SetColumn(buttons, 1);
        footer.Children.Add(buttons);
        panel.Children.Add(footer);

        RasterExportOptions Options() => new(format, (int)(width.Value ?? 0), (int)(height.Value ?? 0), (int)(quality.Value ?? 90),
            background, convert.IsChecked == true, metadata.IsChecked == true);
        var synchronizing = false;
        void SetRatio(NumericUpDown edited, NumericUpDown partner, double ratio)
        {
            if (synchronizing || edited.Value is not { } value) return;
            synchronizing = true;
            if (link.IsChecked == true) partner.Value = ScaleSize((double)value, ratio);
            scale.SelectedIndex = custom;
            synchronizing = false;
            QueuePreview();
        }
        width.ValueChanged += (_, _) => SetRatio(width, height, (double)source.Height / source.Width);
        height.ValueChanged += (_, _) => SetRatio(height, width, (double)source.Width / source.Height);
        scale.SelectionChanged += (_, _) =>
        {
            if (synchronizing || scale.SelectedIndex < 0 || scale.SelectedIndex == custom) return;
            synchronizing = true;
            var factor = factors[scale.SelectedIndex];
            width.Value = ScaleSize(source.Width, factor);
            height.Value = ScaleSize(source.Height, factor);
            synchronizing = false;
            QueuePreview();
        };
        qualitySlider.ValueChanged += (_, _) =>
        {
            if (!synchronizing) quality.Value = (decimal)Math.Round(qualitySlider.Value);
        };
        quality.ValueChanged += (_, _) =>
        {
            if (quality.Value is not { } value) return;
            synchronizing = true;
            qualitySlider.Value = (double)value;
            synchronizing = false;
            QueuePreview();
        };
        for (var index = 0; index < choices.Length; index++)
        {
            var choice = formats[index];
            if (choice == format) ((RadioButton)choices[index]).IsChecked = true;
            choices[index].Click += (_, _) => { format = choice; QueuePreview(); };
        }
        for (var index = 0; index < backgrounds.Length; index++)
        {
            var selected = (ExportBackground)index;
            backgrounds[index].Click += (_, _) => { background = selected; QueuePreview(); };
        }
        convert.IsCheckedChanged += (_, _) => QueuePreview();
        metadata.IsCheckedChanged += (_, _) => QueuePreview();

        var closed = false;
        Task inFlight = Task.CompletedTask;
        void QueuePreview()
        {
            generation++;
            timer.Stop();
            var options = Options();
            var transparent = options.AllowsTransparency(document.ColorMode);
            backgrounds[2].IsEnabled = transparent;
            rings[2].Opacity = transparent ? 1 : .4;
            if (!transparent && background == ExportBackground.Transparent)
                background = ExportBackground.White;
            for (var index = 0; index < rings.Length; index++)
                rings[index].BorderBrush = index == (int)background ? Palette.Accent : Brushes.Transparent;

            var valid = options.Fits(depth);
            dialog.CanAccept = valid;
            sizeError.IsVisible = !valid;
            sizeError.Text = Locale.T("The image exceeds the size limit for this format.");
            qualityRow.IsVisible = format is ExportFormat.Jpeg or ExportFormat.Webp;
            filename.Text = title + "." + options.Extension;
            info.Text = valid ? Locale.T("Measuring…") : "";
            if (valid) timer.Start();
        }

        async Task Refresh()
        {
            int version;
            do
            {
                version = generation;
                var options = Options();
                if (!options.Fits(depth)) return;
                try
                {
                    var result = await Task.Run(() => BuildPreview(source, document, options, display));
                    if (closed || version != generation) result.Image.Dispose();
                    else
                    {
                        (frame.Source as Bitmap)?.Dispose();
                        frame.Source = result.Image;
                        exactPreview = result.Exact;
                        info.Text = result.Exact
                            ? Locale.Message(result.Bytes >= 1048576 ? $"≈ {result.Bytes / 1048576d:0.0} MB" : $"≈ {Math.Max(1, result.Bytes / 1024d):0} KB")
                            : Locale.T("Reduced preview");
                        UpdateZoom();
                    }
                }
                catch (Exception)
                {
                    if (!closed && version == generation)
                    {
                        (frame.Source as Bitmap)?.Dispose();
                        frame.Source = null;
                        zoom[1].IsEnabled = false;
                        info.Text = Locale.T("Preview unavailable");
                    }
                }
            } while (!closed && version != generation && !timer.IsEnabled);
        }

        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!closed && inFlight.IsCompleted) inFlight = Refresh();
        };
        dialog.Opened += (_, _) => QueuePreview();
        var accepted = await dialog.Ask(owner);
        closed = true;
        timer.Stop();
        await inFlight;
        (frame.Source as Bitmap)?.Dispose();
        var result = Options();
        return accepted && result.Fits(depth) ? result : null;
    }

    private static (Bitmap Image, long Bytes, bool Exact) BuildPreview(SKBitmap source, Document document,
        RasterExportOptions options, Composa.ColorManagement.RgbProfile displayProfile)
    {
        var longest = Math.Max(options.Width, options.Height);
        var exact = longest <= ExactPreviewSide && (long)options.Width * options.Height <= ExactPreviewPixels;
        if (!exact)
        {
            var factor = (double)ReducedPreviewSide / longest;
            options = options with { Width = ScaleSize(options.Width, factor), Height = ScaleSize(options.Height, factor) };
        }
        using var prepared = options.Prepare(source);
        var bitmap = prepared ?? source;
        var bytes = ImageFiles.Encode(bitmap, options.Format, options.Quality,
            resolution: options.KeepMetadata ? document.Resolution : null, colorMode: options.OutputMode(document.ColorMode));
        // TIFF uses lossless encoding and Skia has no TIFF decoder.
        if (options.Format == ExportFormat.Tiff) return (Ui.ToAvaloniaBitmap(bitmap, exact ? longest : ReducedPreviewSide, displayProfile), bytes.LongLength, exact);
        using var stream = new MemoryStream(bytes);
        using var decoded = ImageFiles.Load(stream, depth: ColorDepth.Eight, preserveProfile: true);
        return (Ui.ToAvaloniaBitmap(decoded, exact ? longest : ReducedPreviewSide, displayProfile), bytes.LongLength, exact);
    }

    private static int ScaleSize(double size, double factor) => Math.Clamp(
        (int)Math.Round(size * factor, MidpointRounding.AwayFromZero), 1, DocumentLimits.MaxSide + 1);

    private static TextBlock Caption(string caption) => Ui.Label(Locale.T(caption), Palette.Secondary, 12);

    private static Control Row(string label, Control field)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("118,*") };
        var caption = Caption(label);
        caption.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(caption);
        field.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(field, 1);
        grid.Children.Add(field);
        return grid;
    }

    private static NumericUpDown Number(string name, int initial, int maximum, double width)
    {
        var field = Ui.Number(initial, 1, maximum == DocumentLimits.MaxSide ? maximum + 1 : maximum, _ => { }, width: width);
        field.Height = 30;
        field.Padding = new Thickness(12, 0);
        field.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(field, Locale.T(name));
        return field;
    }

    private static Slider QualitySlider(int value)
    {
        var slider = new Slider
        {
            Minimum = 1, Maximum = 100, Width = 150, Height = 30, MinHeight = 0, MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center, Value = value, IsSnapToTickEnabled = true, TickFrequency = 1
        };
        slider.Resources["SliderPreContentMargin"] = GridLength.Star;
        slider.Resources["SliderPostContentMargin"] = GridLength.Star;
        slider.Resources["SliderHorizontalHeight"] = 30d;
        slider.Resources["SliderHorizontalThumbHeight"] = slider.Resources["SliderHorizontalThumbWidth"] = 9d;
        foreach (var state in new[] { "", "PointerOver", "Pressed" })
        {
            slider.Resources["SliderTrackFill" + state] = Palette.Edge;
            slider.Resources["SliderTrackValueFill" + state] = Palette.Foreground;
            slider.Resources["SliderThumbBackground" + state] = Palette.Foreground;
        }
        AutomationProperties.SetName(slider, Locale.T("Quality"));
        return slider;
    }

    private static DrawingBrush Checkerboard()
    {
        var dark = new SolidColorBrush(Color.Parse("#9FA4AC"));
        var light = new SolidColorBrush(Color.Parse("#E2E4E6"));
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing { Brush = light, Geometry = new RectangleGeometry(new Rect(0, 0, 10, 10)) });
        drawing.Children.Add(new GeometryDrawing { Brush = dark, Geometry = new RectangleGeometry(new Rect(5, 0, 5, 5)) });
        drawing.Children.Add(new GeometryDrawing { Brush = dark, Geometry = new RectangleGeometry(new Rect(0, 5, 5, 5)) });
        return new DrawingBrush { Drawing = drawing, DestinationRect = new RelativeRect(0, 0, 10, 10, RelativeUnit.Absolute),
            Stretch = Stretch.Fill, TileMode = TileMode.Tile };
    }
}
