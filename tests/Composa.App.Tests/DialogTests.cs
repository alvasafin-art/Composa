using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Composa.IO;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class DialogTests
{
    private static void Capture(Window owner, string name)
    {
        Dispatcher.UIThread.RunJobs();
        var dialog = owner.OwnedWindows.Last();
        Screenshots.Save(dialog, name);
        dialog.Close();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Dialogs_render()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        using var gradient = new SKBitmap(new SKImageInfo(256, 64, SKColorType.Rgba8888, SKAlphaType.Premul));
        for (var x = 0; x < 256; x++) for (var y = 0; y < 64; y++) gradient.SetPixel(x, y, new SKColor((byte)x, (byte)(x / 2 + y), (byte)(255 - x)));
        var histogram = Histogram.Of(gradient);

        _ = AdjustmentDialogs.Edit(window, new LevelsAdjustment(), _ => { }, histogram, SKColors.Black, SKColors.White);
        Capture(window, "10-levels");
        _ = AdjustmentDialogs.Edit(window, new CurvesAdjustment().WithChannel(0, [new(0, 0), new(90, 140), new(255, 255)]), _ => { }, histogram, SKColors.Black, SKColors.White);
        Capture(window, "11-curves");
        _ = AdjustmentDialogs.Edit(window, new HueSaturationAdjustment(), _ => { }, histogram, SKColors.Black, SKColors.White);
        Capture(window, "12-hue-saturation");
        _ = AdjustmentDialogs.Edit(window, new GradientMapAdjustment(), _ => { }, histogram, SKColors.Black, SKColors.White);
        Capture(window, "13-gradient-map");
        _ = AdjustmentDialogs.EditFilter(window, new FilterSettings { Kind = FilterKind.MotionBlur }, _ => { });
        Capture(window, "14-motion-blur");
        _ = CanvasDialogs.NewCanvas(window, SKColors.White);
        Capture(window, "15-new-canvas");
        _ = CanvasDialogs.CanvasSize(window, 1920, 1080);
        Capture(window, "16-canvas-size");
        _ = CanvasDialogs.ImageSize(window, 1920, 1080, 72);
        Capture(window, "17-image-size");
        // From black, the strip is the hue and the square holds brightness, so one click in the square finds a color.
        _ = Prompts.Color(window, "Foreground Color", SKColors.Black);
        Dispatcher.UIThread.RunJobs();
        var picker = Assert.Single(window.OwnedWindows.Last().GetVisualDescendants().OfType<WorkingColorPicker>());
        Assert.Contains(picker.GetVisualDescendants(), control => control is Control { Name: "ColorSquare" });
        Assert.Contains(picker.GetVisualDescendants(), control => control is Control { Name: "ColorHue" });
        Capture(window, "18-color");
        _ = AdjustmentDialogs.Edit(window, new BlackAndWhiteAdjustment { Tint = true }, _ => { }, histogram, SKColors.Black, SKColors.White);
        Capture(window, "27-black-white");
        _ = AdjustmentDialogs.Edit(window, new ColorBalanceAdjustment(), _ => { }, histogram, SKColors.Black, SKColors.White);
        Capture(window, "28-color-balance");
    }

    /// <summary>The color sliders show their colors on the track and reset to the adjustment's neutral values, not to what the dialog opened with.</summary>
    [AvaloniaFact]
    public void Color_sliders_carry_tracks_and_reset_to_the_neutral_value()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var hue = new HueSaturationAdjustment().WithShift(HueRange.Master, new HslShift(40, -20, 10));
        var reported = new List<Adjustment>();
        _ = AdjustmentDialogs.Edit(window, hue, reported.Add, null, SKColors.Black, SKColors.White);
        Dispatcher.UIThread.RunJobs();
        var dialog = window.OwnedWindows.Last();
        SliderField Field(string label) => dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == label);
        Assert.Equal(13, Field("Hue").Track!.Count);                       // The hue circle.
        Assert.Equal(SliderTracks.Lightness, Field("Lightness").Track);
        Assert.All(new[] { "Hue", "Saturation", "Lightness" }, label => Assert.Equal(0, Field(label).Reset));
        Assert.Equal(40, Field("Hue").Value);
        dialog.Close();
        Dispatcher.UIThread.RunJobs();

        var bw = new BlackAndWhiteAdjustment { Reds = 250, Tint = true, TintHue = 200 };
        _ = AdjustmentDialogs.Edit(window, bw, reported.Add, null, SKColors.Black, SKColors.White);
        Dispatcher.UIThread.RunJobs();
        dialog = window.OwnedWindows.Last();
        Assert.Equal(new BlackAndWhiteAdjustment().Reds, Field("Reds").Reset);
        Assert.Equal(250, Field("Reds").Value);
        var tintSaturation = Field("Saturation");
        Assert.Equal(SliderTracks.Saturation(200), tintSaturation.Track);
        Field("Hue").Value = 30;                                            // Set from code: the track waits for the user's change.
        Assert.Equal(SliderTracks.Saturation(200), tintSaturation.Track);
        dialog.Close();
        Dispatcher.UIThread.RunJobs();

        _ = AdjustmentDialogs.Edit(window, new ColorBalanceAdjustment(), reported.Add, null, SKColors.Black, SKColors.White);
        Dispatcher.UIThread.RunJobs();
        dialog = window.OwnedWindows.Last();
        var pairs = dialog.GetVisualDescendants().OfType<SliderField>().Where(f => f.Label == "Cyan / Red").ToList();
        Assert.Equal(3, pairs.Count);
        Assert.All(pairs, f => { Assert.Equal(SliderTracks.CyanRed, f.Track); Assert.Equal(0, f.Reset); });
        dialog.Close();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>A negative or zero resolution is clamped as it is typed, so the dialog never carries an unusable one into the sizes.</summary>
    [AvaloniaFact]
    public void Image_size_clamps_a_negative_resolution_instead_of_getting_stuck()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var task = CanvasDialogs.ImageSize(window, 1920, 1080, 72);
        Dispatcher.UIThread.RunJobs();
        var dialog = window.OwnedWindows.Last();
        var boxes = dialog.GetVisualDescendants().OfType<NumericUpDown>().ToList();
        var (width, height, resolution) = (boxes[0], boxes[1], boxes[2]);
        var dialogSize = dialog.ClientSize;
        // Typed as a user would: the box clamps what is committed when the focus moves on, so nothing below 1 gets through.
        var entry = resolution.GetVisualDescendants().OfType<TextBox>().Single();
        entry.Focus();
        entry.Text = "-5";
        width.GetVisualDescendants().OfType<TextBox>().Single().Focus();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, resolution.Value);
        Assert.Equal(dialogSize, dialog.ClientSize);
        var widthEntry = width.GetVisualDescendants().OfType<TextBox>().Single();
        var entrySurface = widthEntry.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderElement");
        Assert.Equal(default, entrySurface.BorderThickness);
        Assert.Equal(Palette.FieldRadius, width.CornerRadius);
        Assert.Equal(Avalonia.Layout.VerticalAlignment.Center, widthEntry.VerticalContentAlignment);
        Assert.Equal(width.TranslatePoint(default, dialog)!.Value.Y, height.TranslatePoint(default, dialog)!.Value.Y, 1);
        Assert.All(boxes, box => Assert.Equal(new Thickness(12, 0), box.Padding));
        var printSize = Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>().Where(label => label.Name == "ImagePrintSize"));
        Assert.Equal(Avalonia.Layout.VerticalAlignment.Center, printSize.VerticalAlignment);
        Point Center(Control item) => item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), dialog)!.Value;
        Assert.Equal(Center(resolution).Y, Center(printSize).Y, 1);
        Assert.True(Center(printSize).X > Center(resolution).X);
        Assert.Same(Palette.FieldEditing, width.Background);
        Assert.Same(Avalonia.Media.Brushes.Transparent, entrySurface.Background);
        resolution.Value = 300;
        width.Value = 960;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(540, height.Value);                                  // Proportions still follow after the bad entry.
        Assert.Equal(dialogSize, dialog.ClientSize);
        dialog.Close(true);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((960, 540, 300d), task.Result);
    }

    [AvaloniaFact]
    public async Task Canvas_size_relative_changes_are_linked_as_proportions_of_the_canvas()
    {
        var window = new MainWindow { Width = 900, Height = 660 };
        window.Show();
        var task = CanvasDialogs.CanvasSize(window, 1200, 800);
        Dispatcher.UIThread.RunJobs();
        var dialog = Assert.Single(window.OwnedWindows);
        var boxes = dialog.GetVisualDescendants().OfType<NumericUpDown>().ToArray();
        var link = dialog.GetVisualDescendants().OfType<ToggleButton>().Single(item => item.Name == "LinkCanvasDimensions");
        var relative = dialog.GetVisualDescendants().OfType<CheckBox>().Single(item => Equals(item.Content, Locale.T("Relative")));
        Assert.False(link.IsChecked);
        relative.IsChecked = true;
        Assert.Equal(0m, boxes[0].Value);
        Assert.Equal(0m, boxes[1].Value);
        link.IsChecked = true;
        boxes[0].Value = 120;
        Assert.Equal(80m, boxes[1].Value);
        boxes[1].Value = -80;
        Assert.Equal(-120m, boxes[0].Value);
        dialog.Close(true);
        Assert.Equal((1080, 720, Anchor.Center), (await task)!.Value);
        window.Close();
    }

    [AvaloniaFact]
    public void Raw_develop_dialog_previews_the_frame_and_returns_the_settings()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var samples = new ushort[320 * 200 * 3];
        for (var y = 0; y < 200; y++) for (var x = 0; x < 320; x++)
        {
            var i = (y * 320 + x) * 3;
            samples[i] = (ushort)(x * 204); samples[i + 1] = (ushort)(y * 327); samples[i + 2] = (ushort)(65535 - x * 204);
        }
        var raw = new Composa.IO.RawImage(320, 200, samples);
        var task = RawDevelopDialog.Show(window, "IMG_0001.CR2", raw);
        Dispatcher.UIThread.RunJobs();
        var dialog = window.OwnedWindows.Last();
        // The preview develops on a worker; give it time to land.
        for (var i = 0; i < 50 && dialog.GetVisualDescendants().OfType<Image>().First().Source == null; i++) { Thread.Sleep(20); Dispatcher.UIThread.RunJobs(); }
        var image = dialog.GetVisualDescendants().OfType<Image>().First();
        Assert.NotNull(image.Source);
        var exposure = dialog.GetVisualDescendants().OfType<SliderField>().First();
        exposure.Value = 1.5;
        Dispatcher.UIThread.RunJobs();
        Capture(window, "29-raw-develop");
        Assert.Null(task.Result); // Capture closes the dialog, which counts as Cancel.
    }
}

public class RasterExportDialogTests
{
    [AvaloniaTheory]
    [InlineData("en", EditorTheme.Classic)]
    [InlineData("ru", EditorTheme.DarkNeutral)]
    [InlineData("en", EditorTheme.LightNeutral)]
    public async Task Export_previews_encoded_pixels_and_reuses_the_approved_dimensions(string language, EditorTheme theme)
    {
        var window = new MainWindow { Width = 1100, Height = 750 };
        window.Show();
        var previousLanguage = Locale.Language;
        var app = Assert.IsType<App>(Application.Current);
        var previousTheme = app.CurrentTheme;
        try
        {
            Locale.Language = language;
            app.ApplyTheme(theme);
            await VerifyExport(window, language, theme);
        }
        finally
        {
            Locale.Language = previousLanguage;
            app.ApplyTheme(previousTheme);
            window.Close();
        }
    }

    private static async Task VerifyExport(MainWindow window, string language, EditorTheme theme)
    {
        using var picture = new SKBitmap(new SKImageInfo(640, 420, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(picture))
        {
            using var shader = SKShader.CreateSweepGradient(new SKPoint(320, 210), [SKColors.Crimson, SKColors.Gold, SKColors.Teal, SKColors.Crimson]);
            using var paint = new SKPaint { Shader = shader };
            canvas.DrawPaint(paint);
        }
        var task = RasterExportDialog.Show(window, picture, new Document(640, 420), "Export test", ExportFormat.Webp, 26);
        Dispatcher.UIThread.RunJobs();
        var dialog = Assert.Single(window.OwnedWindows);
        var controls = dialog.GetVisualDescendants().OfType<Control>().ToArray();
        var width = Assert.IsType<NumericUpDown>(Assert.Single(controls, item => item.Name == "ExportWidth"));
        var height = Assert.IsType<NumericUpDown>(Assert.Single(controls, item => item.Name == "ExportHeight"));
        var link = Assert.IsType<ToggleButton>(Assert.Single(controls, item => item.Name == "LinkExportDimensions"));
        var preview = Assert.IsType<Image>(Assert.Single(controls, item => item.Name == "ExportPreview"));
        var scale = Assert.IsType<ComboBox>(Assert.Single(controls, item => item.Name == "ExportScale"));
        scale.SelectedIndex = 1;
        Assert.Equal(320m, width.Value);
        Assert.Equal(210m, height.Value);
        width.Value = 400;
        Assert.Equal(263m, height.Value);
        link.IsChecked = false;
        width.Value = 440;
        Assert.Equal(263m, height.Value);
        for (var i = 0; i < 80 && preview.Source == null; i++)
        {
            await Task.Delay(25);
            Dispatcher.UIThread.RunJobs();
        }
        var bitmap = Assert.IsType<Avalonia.Media.Imaging.Bitmap>(preview.Source);
        Assert.Equal(new PixelSize(440, 263), bitmap.PixelSize);
        var stage = Assert.IsType<Border>(Assert.Single(controls, item => item.Name == "ExportPreviewStage"));
        Assert.Same(Palette.Panel, stage.Background);
        Assert.Contains(stage.GetVisualDescendants().OfType<TextBlock>(), item => item.Text == Locale.T("Preview"));
        Assert.True(Screenshots.Save(dialog, "21-raster-export-" + language + "-" + theme));
        dialog.Close(true);
        var result = (await task)!.Value;
        Assert.Equal(ExportFormat.Webp, result.Format);
        Assert.Equal((440, 263, 26), (result.Width, result.Height, result.Quality));
        Assert.Equal(ExportBackground.Transparent, result.Background);
    }
}

public class CameraRawDialogTests
{
    [AvaloniaFact]
    public async Task Camera_Raw_lists_each_group_and_applies_only_enabled_settings()
    {
        var window = new MainWindow { Width = 1280, Height = 880 };
        window.Show();
        var session = EditorSession.NewCanvas(200, 120, SKColors.White);
        window.AddSession(session);
        var photo = Rendering.Pixels.NewColor(160, 100);
        photo.Erase(new SKColor(128, 110, 100));
        session.AddImageLayer("Photo", photo);
        Dispatcher.UIThread.RunJobs();
        try
        {
            var task = (Task)typeof(MainWindow).GetMethod("Filter", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(window, [FilterKind.CameraRaw])!;
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(window.OwnedWindows);
            var panel = window.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Name == "FilterWorkspace");
            var groups = panel.GetVisualDescendants().OfType<Expander>().ToList();
            Assert.Equal(["Light", "Color", "Color Grading", "Effects", "Curve", "Color Mixer", "Detail", "Optics", "Geometry", "Calibration"],
                groups.Select(group => group.Header));
            Assert.True(groups[0].IsExpanded && groups[1].IsExpanded && groups[2].IsExpanded && !groups[3].IsExpanded);
            groups[5].IsExpanded = groups[6].IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            SliderField Field(int group, string label) => groups[group].GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == label);
            Assert.Equal(SliderTracks.Temperature, Field(1, "Temperature").Track);
            var exposure = Field(0, "Exposure");
            Assert.Null(exposure.Track);
            Assert.Equal(0, exposure.Reset);
            Assert.Equal(new CameraRawDetail().SharpenRadius, Field(6, "Radius").Reset);
            Assert.Equal(SliderTracks.Hue(CameraRawMixer.Centers[3]), Field(5, "Greens").Track);
            var set = typeof(SliderField).GetMethod("SetFromUser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            set.Invoke(exposure, [1d]);
            var eye = groups[0].GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CameraRawGroupVisibility");
            Assert.True(eye.IsVisible);
            Assert.False(groups[3].GetVisualDescendants().OfType<Button>().Single(b => b.Name == eye.Name).IsVisible);
            eye.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            set.Invoke(Field(1, "Saturation"), [-100d]);
            Assert.Single(window.GetVisualDescendants().OfType<StackPanel>(), c => c.Name == "PropertiesEditorActions" && c.IsEffectivelyVisible);
            PropertiesTest.Press(panel, "Apply");
            await task;
            Assert.Equal("Camera Raw Filter", session.History.UndoName);
            Assert.NotEqual(photo.GetPixel(10, 10), session.ActiveLayer!.Pixels!.GetPixel(10, 10));
            session.Undo();
            Assert.Equal(photo.GetPixel(10, 10), session.ActiveLayer!.Pixels!.GetPixel(10, 10));
        }
        finally { session.MarkSaved("camera-raw.cmps"); window.Close(); }
    }
    [AvaloniaFact]
    public void New_canvas_preset_changes_live_dimensions_and_can_swap_them()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var task = CanvasDialogs.NewCanvas(window, SKColors.White);
        Dispatcher.UIThread.RunJobs();
        var dialog = window.OwnedWindows.Last();
        var design = dialog.GetVisualDescendants().OfType<NewCanvasView>().Single();
        Assert.Equal((1080, 1350), (design.Options.Width, design.Options.Height));
        Assert.Equal(CanvasLayout.Empty, design.Options.Layout);
        Assert.Equal(0, design.Options.Layout.BleedMm);
        Preset(dialog, "4K").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal((3840, 2160), (design.Options.Width, design.Options.Height));
        dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SwapCanvasDimensions")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal((2160, 3840), (design.Options.Width, design.Options.Height));
        Preset(dialog, "A4").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(300, design.Options.Resolution);
        Assert.Equal(CanvasLayout.Empty, design.Options.Layout);
        Assert.Equal(0, design.Options.Layout.BleedMm);
        dialog.Close(true);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((2480, 3508), (task.Result!.Width, task.Result.Height));
    }

    /// <summary>With the size of an image on the clipboard the dialog opens on it, listed first; every other preset is still a choice away.</summary>
    [AvaloniaFact]
    public void New_canvas_opens_on_the_clipboard_size()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        var task = CanvasDialogs.NewCanvas(window, SKColors.White, (1234, 567));
        Dispatcher.UIThread.RunJobs();
        var dialog = window.OwnedWindows.Last();
        var design = dialog.GetVisualDescendants().OfType<NewCanvasView>().Single();
        Assert.Equal((1234, 567), (design.Options.Width, design.Options.Height));
        Screenshots.Save(dialog, "15b-new-canvas-clipboard");
        Preset(dialog, "4K").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal((3840, 2160), (design.Options.Width, design.Options.Height));
        Preset(dialog, "Clipboard").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal((1234, 567), (design.Options.Width, design.Options.Height));
        dialog.Close(true);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((1234, 567), (task.Result!.Width, task.Result.Height));
    }

    [AvaloniaFact]
    public void New_canvas_offers_no_clipboard_size_too_large_for_a_canvas()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        _ = CanvasDialogs.NewCanvas(window, SKColors.White, (DocumentLimits.MaxSide + 1, 100));
        Dispatcher.UIThread.RunJobs();
        var dialog = window.OwnedWindows.Last();
        Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(), b => Equals(b.Tag, "Clipboard"));
        var design = dialog.GetVisualDescendants().OfType<NewCanvasView>().Single();
        Assert.Equal((1080, 1350), (design.Options.Width, design.Options.Height));
        dialog.Close();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>File > New Canvas offers the size of what was copied, which is the size a paste brings, so the paste fills the canvas.</summary>
    [AvaloniaFact]
    public void New_canvas_takes_the_size_of_the_copied_image()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        window.AddSession(EditorSession.NewCanvas(320, 200, SKColors.White));
        void Click(string header)
        {
            window.GetLogicalDescendants().OfType<MenuItem>().Single(m => m.Header as string == header).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            for (var i = 0; i < 5; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        }

        Click("Copy Merged");
        Click("New Canvas…");
        var dialog = window.OwnedWindows.Last();
        var design = dialog.GetVisualDescendants().OfType<NewCanvasView>().Single();
        Assert.Equal((320, 200), (design.Options.Width, design.Options.Height));
        dialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, window.Sessions.Count);
        Assert.Equal((320, 200), (window.Sessions[1].Document.Width, window.Sessions[1].Document.Height));
    }

    private static Button Preset(Window dialog, string name) =>
        dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, name));
}
