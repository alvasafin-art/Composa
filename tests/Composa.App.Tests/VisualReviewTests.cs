using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using SkiaSharp;
using static Composa.App.Tests.StudioAcceptanceMatrixTests;

namespace Composa.App.Tests;

public class VisualReviewTests
{
    private const string ReviewOptIn = "Set the absolute COMPOSA_STUDIO_ACCEPTANCE output directory.";
    private const string PhotoOptIn = ReviewOptIn + " Set COMPOSA_VISUAL_PHOTO to a local color photograph.";
    private static string? PhotoPath => Environment.GetEnvironmentVariable("COMPOSA_VISUAL_PHOTO");
    public static bool ReviewEnabled => Enabled;
    public static bool PhotoEnabled => ReviewEnabled && !string.IsNullOrWhiteSpace(PhotoPath);

    [AvaloniaTheory(Skip = PhotoOptIn, SkipUnless = nameof(PhotoEnabled))]
    [InlineData("ru", EditorTheme.DarkNeutral, 1440, 900)]
    [InlineData("en", EditorTheme.LightNeutral, 1280, 720)]
    public async Task Photo_color_monochrome_and_camera_raw(string language, EditorTheme theme, int width, int height)
    {
        Assert.True(Path.IsPathFullyQualified(PhotoPath ?? "") && File.Exists(PhotoPath),
            "COMPOSA_VISUAL_PHOTO must point to an existing local photograph.");
        await ReviewWindow("photo", language, theme, width, height, 100, async (window, output) =>
        {
            var session = await window.OpenPath(PhotoPath!).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.NotNull(session);
            var initial = session.History.CurrentId;
            var doc = session.Document;
            var source = Assert.IsType<Layer>(session.ActiveLayer);
            window.SelectTool(Tool.Move);
            window.Canvas.ShowTransformControls = false;
            Pump(window);
            window.Canvas.Fit();
            Capture(window, output, "01-color");
            var samples = (from row in Enumerable.Range(1, 7)
                           from column in Enumerable.Range(1, 7)
                           let x = doc.Width * column / 8
                           let y = doc.Height * row / 8
                           select (X: x, Y: y, Color: session.SampleColor(x, y))).ToArray();
            var representative = samples.Where(value => value.Color.Alpha > 200)
                .OrderByDescending(value => Chroma(value.Color)).FirstOrDefault();
            Assert.True(Chroma(representative.Color) > 6, "Use a photograph with visible color in the sampled region.");

            session.AddAdjustmentLayer(new BlackAndWhiteAdjustment());
            Capture(window, output, "02-monochrome");
            var gray = session.SampleColor(representative.X, representative.Y);
            Assert.InRange(Chroma(gray), 0, 2);
            session.Undo();
            Assert.Equal(initial, session.History.CurrentId);
            Assert.Equal(representative.Color, session.SampleColor(representative.X, representative.Y));
            Assert.Equal(source.Id, session.ActiveLayer?.Id);
            File.WriteAllLines(Path.Combine(output, "photo.txt"),
            [
                $"file={Path.GetFileName(PhotoPath)}",
                $"image={doc.Width}x{doc.Height} profile={doc.Profile}",
                $"sample={representative.X},{representative.Y} color={representative.Color} monochrome={gray}"
            ]);

            var filter = (Task)typeof(MainWindow).GetMethod("Filter", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [FilterKind.CameraRaw])!;
            var pane = PropertiesTest.Open(window);
            var scope = pane.GetVisualDescendants().OfType<HistogramView>().Single();
            await Until(window, () => scope.Histogram != null, "Camera Raw histogram did not render.");
            Capture(window, output, "03-camera-raw");
            var beforeGrade = scope.Histogram;
            var exposure = pane.GetVisualDescendants().OfType<SliderField>().Single(field => field.Label == "Exposure");
            typeof(SliderField).GetMethod("SetFromUser", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(exposure, [.75]);
            await Until(window, () => scope.Histogram != null && !ReferenceEquals(beforeGrade, scope.Histogram),
                "Camera Raw did not update the histogram after an exposure adjustment.");
            Capture(window, output, "04-camera-exposure");
            var footer = BoundsIn(PropertiesTest.Actions(pane), window);
            Assert.InRange(footer.Right, 1, window.ClientSize.Width + 1);
            Assert.InRange(footer.Bottom, 1, window.ClientSize.Height + 1);
            var original = Named<ToggleButton>(window, "CameraRawBefore");
            Click(window, original);
            Assert.True(original.IsChecked);
            Capture(window, output, "05-camera-original");
            PropertiesTest.Press(pane, "Cancel");
            await filter.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(initial, session.History.CurrentId);
            Assert.Equal(representative.Color, session.SampleColor(representative.X, representative.Y));
            Assert.False(session.IsPreviewing);
        });
    }

    [AvaloniaTheory(Skip = ReviewOptIn, SkipUnless = nameof(ReviewEnabled))]
    [InlineData("ru", EditorTheme.DarkNeutral, 125)]
    [InlineData("en", EditorTheme.LightNeutral, 100)]
    public async Task Typeface_evidence_for_editor_and_settings(string language, EditorTheme theme, int dpi)
    {
        await ReviewWindow("typeface", language, theme, 1280, 720, dpi, async (window, output) =>
        {
            var (session, title) = CreateReviewArt();
            window.AddSession(session);
            session.SelectLayer(title.Id);
            window.SelectTool(Tool.Text);
            Pump(window);
            window.Canvas.Fit();
            var family = title.Text!.FontFamily;
            var properties = window.GetVisualDescendants().OfType<SideDock>().Single().Section("Properties").Content;
            var face = Named<ComboBox>(properties, "FontStylePicker");
            face.BringIntoView();
            Capture(window, output, "01-editor-text");
            var culture = CultureInfo.GetCultureInfo(language == "ru" ? "ru-RU" : "en-US");
            var samples = new[]
            {
                "Переключение · Сверхъестественный · йцщдф · Ёж",
                "Transformation · Wrapping · fjQW",
                "0018 −12,5° × 100% / #A0B1C2 · 72 PPI"
            };
            var probe = new List<string>
            {
                $"requested={Environment.GetEnvironmentVariable("COMPOSA_VISUAL_FONT") ?? "(application default)"}",
                $"windowFamily={window.FontFamily} defaultFamily={FontManager.Current.DefaultFontFamily} documentFamily={family}",
                $"fontPickerFamily={face.FontFamily} fontPickerWidth={face.Bounds.Width:0.##}"
            };
            foreach (var weight in new[] { FontWeight.Regular, FontWeight.Medium, FontWeight.SemiBold })
            {
                var typeface = new Typeface(window.FontFamily, FontStyle.Normal, weight);
                Assert.True(FontManager.Current.TryGetGlyphTypeface(typeface, out var glyphs));
                Assert.NotNull(glyphs);
                foreach (var sample in samples)
                {
                    var text = new FormattedText(sample, culture, FlowDirection.LeftToRight, typeface, 13, Brushes.White);
                    probe.Add(FormattableString.Invariant(
                        $"weight={weight} resolved={glyphs.FamilyName} actualWeight={glyphs.Weight} width={text.Width:0.##} height={text.Height:0.##} text={sample}"));
                }
            }
            if (OperatingSystem.IsWindows() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COMPOSA_VISUAL_FONT")))
            {
                Assert.Equal("Segoe UI", new Typeface(window.FontFamily).GlyphTypeface.FamilyName);
                Assert.Contains("Semibold", new Typeface(window.FontFamily, FontStyle.Normal, FontWeight.SemiBold)
                    .GlyphTypeface.FamilyName, StringComparison.OrdinalIgnoreCase);
            }
            RecordLabels(probe, "inspector", properties);
            File.WriteAllLines(Path.Combine(output, "font-probe.txt"), probe);

            var pending = AiDialogs.SettingsDialog(window, window.Settings, window.AiTasks, page: 3);
            Pump(window);
            var settings = window.OwnedWindows.OfType<StudioSettingsWindow>().Single();
            settings.Width = settings.MinWidth;
            settings.Height = settings.MinHeight;
            settings.SetRenderScaling(dpi / 100.0);
            Capture(settings, output, "02-settings-editor");
            probe.Add($"settingsFamily={settings.FontFamily} settingsDpi={settings.RenderScaling}");
            RecordLabels(probe, "settings", settings);
            File.WriteAllLines(Path.Combine(output, "font-probe.txt"), probe);
            Assert.All(settings.FooterButtons.Children.OfType<Button>(), button =>
            {
                var bounds = BoundsIn(button, settings);
                Assert.InRange(bounds.Right, 1, settings.ClientSize.Width + 1);
                Assert.InRange(bounds.Bottom, 1, settings.ClientSize.Height + 1);
            });
            settings.Close(false);
            Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));
            Assert.Equal(family, session.Document.Find(title.Id)!.Text!.FontFamily);
        });
    }

    [AvaloniaTheory(Skip = ReviewOptIn, SkipUnless = nameof(ReviewEnabled))]
    [InlineData("ru", EditorTheme.DarkNeutral)]
    [InlineData("en", EditorTheme.LightNeutral)]
    public async Task Layer_field_interaction_and_feedback_states(string language, EditorTheme theme)
    {
        await ReviewWindow("states", language, theme, 560, 460, 100, async (window, output) =>
        {
            var (session, title) = CreateReviewArt();
            window.AddSession(session);
            session.SelectLayer(title.Id);
            window.SelectTool(Tool.Move);
            Pump(window);
            window.Canvas.Fit();
            var panel = window.GetVisualDescendants().OfType<LayersPanel>().Single();
            var opacity = Named<NumericUpDown>(panel, "LayerOpacity");
            var editor = opacity.GetVisualDescendants().OfType<TextBox>().Single();
            var field = opacity.GetVisualAncestors().OfType<LayerOpacityField>().Single();
            var slider = field.GetVisualDescendants().OfType<Slider>().Single();
            var thumb = slider.GetVisualDescendants().OfType<Thumb>().Single();
            var point = BoundsIn(thumb, window).Center;
            var originalOpacity = title.Opacity;
            var history = session.History.CurrentId;
            Capture(window, output, "01-selected-layer-long-name");
            window.MouseMove(point);
            Capture(window, output, "02-hover");
            Assert.True(slider.IsPointerOver);
            window.MouseDown(point, MouseButton.Left);
            Capture(window, output, "03-pressed");
            Assert.True(field.IsPointerEditing);
            window.MouseUp(point, MouseButton.Left);
            Pump(window);
            Assert.False(field.IsPointerEditing);
            Assert.Equal(history, session.History.CurrentId);

            // Verify actual thumb feedback, independent of the Fluent template's state keys.
            SKColor ThumbPixel(string frame)
            {
                using var image = SKBitmap.Decode(Path.Combine(output, frame + ".png"));
                return image.GetPixel((int)(point.X * window.RenderScaling), (int)(point.Y * window.RenderScaling));
            }
            var hover = ThumbPixel("02-hover");
            Assert.NotEqual(ThumbPixel("01-selected-layer-long-name"), hover);
            Assert.NotEqual(hover, ThumbPixel("03-pressed"));

            editor.Focus(NavigationMethod.Tab);
            Pump(window);
            Assert.True(editor.IsFocused);
            Capture(window, output, "04-keyboard-focus");
            window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
            window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
            Pump(window);
            Assert.True(string.IsNullOrEmpty(editor.Text));
            Capture(window, output, "05-empty-edit");
            window.KeyTextInput("47");
            Capture(window, output, "06-numeric-entry");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump(window);
            Assert.Equal(.47, session.ActiveLayer!.Opacity, 3);
            session.Undo();
            Assert.Equal(originalOpacity, session.ActiveLayer!.Opacity);
            Assert.Equal(history, session.History.CurrentId);

            session.ClearLayerSelection();
            Pump(window);
            Assert.False(opacity.IsEffectivelyEnabled);
            Capture(window, output, "07-disabled");
            window.Canvas.Focus();
            window.KeyPressQwerty(PhysicalKey.P, RawInputModifiers.Control | RawInputModifiers.Shift);
            Pump(window);
            var search = window.OwnedWindows.OfType<CommandSearchWindow>().Single();
            var query = Named<TextBox>(search, "CommandQuery");
            query.Text = "zzzz-no-command-matches";
            Capture(search, output, "08-search-no-matches");
            Assert.Empty(Named<ListBox>(search, "CommandResults").Items);
            search.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Pump(window);
            var message = language == "ru"
                ? "Файл не удалось открыть. Проверьте доступ к исходному расположению изображения и повторите попытку."
                : "The file could not be opened. Check access to the original image location and try again.";
            var pending = Prompts.Alert(window, language == "ru" ? "Ошибка открытия" : "Open failed", message);
            Pump(window);
            var alert = window.OwnedWindows.OfType<DialogWindow>().Single();
            Capture(alert, output, "09-error-message");
            var acknowledge = alert.FooterButtons.Children.OfType<Button>().Single();
            Assert.InRange(BoundsIn(acknowledge, alert).Bottom, 1, alert.ClientSize.Height + 1);
            alert.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(history, session.History.CurrentId);
        });
    }

    private static (EditorSession Session, Layer Title) CreateReviewArt()
    {
        var session = EditorSession.NewCanvas(860, 580, new SKColor(17, 27, 47));
        session.AddShape(new ShapeStyle(ShapeKind.Ellipse, 0xFF2EB9D0, 0), new SKRect(480, 62, 806, 385));
        session.AddShape(new ShapeStyle(ShapeKind.RoundedRectangle, 0xFFBADC5F, 70), new SKRect(515, 284, 804, 526));
        session.AddText(new SKPoint(59, 73), new TextStyle { Text = "COMPOSA / FORMA", FontFamily = "Arial", Size = 21, Color = 0xFFBDC9D9 });
        var title = session.AddText(new SKPoint(53, 175), new TextStyle
        {
            Text = "Зримый\nконтраст",
            FontFamily = "Arial", Size = 70, Bold = true, Color = 0xFFF4F7FE
        });
        session.Rename(title, "Зримый контраст — длинное имя редактируемого слоя / Long editable layer name");
        session.AddText(new SKPoint(60, 480), new TextStyle { Text = "0018 · 72 PPI · 100% × 2", FontFamily = "Arial", Size = 22, Color = 0xFFBDC9D9 });
        return (session, title);
    }

    private static async Task ReviewWindow(string scenario, string language, EditorTheme theme, int width, int height, int dpi,
        Func<MainWindow, string, Task> action)
    {
        VerifyProfile();
        var app = (App)Application.Current!;
        var previousLanguage = Locale.Language;
        var previousTheme = app.CurrentTheme;
        Locale.Language = language;
        var window = new MainWindow();
        try
        {
            app.ApplyTheme(theme);
            window.Show();
            var scale = dpi / 100.0;
            window.SetRenderScaling(scale);
            window.Width = width / scale;
            window.Height = height / scale;
            window.ApplyEditorArrangement(EditorLayoutPreset.Classic, AiPanelPlacement.Sidebar, firstArrangement: true);
            Pump(window);
            await action(window, Folder("review", scenario, $"{width}x{height}-{dpi}-{theme}-{language}"));
        }
        finally
        {
            foreach (var search in window.OwnedWindows.OfType<CommandSearchWindow>().ToArray()) search.Close(null);
            foreach (var dialog in window.OwnedWindows.OfType<DialogWindow>().ToArray()) dialog.Close(false);
            if (PropertiesTest.Find(window) is { } pane) PropertiesTest.Press(pane, "Cancel");
            Close(window);
            Locale.Language = previousLanguage;
            app.ApplyTheme(previousTheme);
        }
    }

    private static void RecordLabels(List<string> probe, string source, Control root)
    {
        foreach (var text in root.GetVisualDescendants().OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(text.Text)).Take(28))
        {
            probe.Add(FormattableString.Invariant(
                $"{source}: family={text.FontFamily} weight={text.FontWeight} size={text.FontSize:0.##} bounds={text.Bounds.Size} text={text.Text}"));
        }
    }

    private static int Chroma(SKColor color) =>
        Math.Max(color.Red, Math.Max(color.Green, color.Blue)) - Math.Min(color.Red, Math.Min(color.Green, color.Blue));
    private static T Named<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name && control.IsEffectivelyVisible);
    private static Rect BoundsIn(Control control, Window window) =>
        new(control.TranslatePoint(default, window)!.Value, control.Bounds.Size);
    private static void Click(Window window, Control control)
    {
        var point = BoundsIn(control, window).Center;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Pump(window);
    }

    private static async Task Until(Window window, Func<bool> ready, string error)
    {
        var timer = Stopwatch.StartNew();
        while (!ready() && timer.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
            Pump(window);
        }
        Assert.True(ready(), error);
    }
}
