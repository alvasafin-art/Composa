using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class InteractiveFilterUiTests
{
    [AvaloniaFact]
    public async Task Filter_and_effect_panels_can_be_captured_in_their_default_state()
    {
        var session = GridDocument();
        var window = Open(session);
        try
        {
            var source = session.ActiveLayer!.Pixels!;
            var (camera, cameraEditor) = await OpenFilter(window, FilterKind.CameraRaw, smart: false);
            await Await(() => cameraEditor.GetVisualDescendants().OfType<HistogramView>().Single().Histogram != null);
            Assert.True(Screenshots.Save(window, "filter-panels-camera-raw-default"));
            var cameraControls = cameraEditor.GetVisualDescendants();
            var wheel = cameraControls.OfType<CameraRawGradeWheel>().First(w => w.IsEffectivelyVisible);
            wheel.BringIntoView();
            Pump();
            var center = new Avalonia.Point(wheel.Bounds.Width / 2, wheel.Bounds.Height / 2);
            var pick = wheel.TranslatePoint(center + new Avalonia.Vector(21, -13), window)!.Value;
            window.MouseDown(pick, MouseButton.Left);
            window.MouseUp(pick, MouseButton.Left);
            await Await(() => !source.Bytes.SequenceEqual(session.ActiveLayer!.Pixels!.Bytes));
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            await camera;
            Assert.Same(source, session.ActiveLayer!.Pixels);

            var (blur, blurEditor) = await OpenFilter(window, FilterKind.GaussianBlur, smart: false);
            Assert.DoesNotContain(blurEditor.GetVisualDescendants().OfType<Image>(), image => image.Name == "FilterLayerPreview");
            Assert.DoesNotContain(blurEditor.GetVisualDescendants().OfType<CheckBox>(), toggle => Equals(toggle.Content, "Preview"));
            Assert.Empty(window.OwnedWindows);
            await Await(() => !source.Bytes.SequenceEqual(session.ActiveLayer!.Pixels!.Bytes));
            Assert.True(Screenshots.Save(window, "filter-panels-gaussian"));
            Cancel(blurEditor);
            await blur;
            Assert.Same(source, session.ActiveLayer!.Pixels);

            var (effect, effectEditor) = await OpenProperties(window, "NewEffect", [LayerEffectKind.DropShadow]);
            Assert.True(Screenshots.Save(window, "filter-panels-effects"));
            Cancel(effectEditor);
            await effect;
        }
        finally { Close(window, session); }
    }

    [AvaloniaFact]
    public async Task Effect_color_tracks_the_picker_and_commits_only_one_step()
    {
        var session = EditorSession.NewCanvas(180, 120, SKColors.SlateGray);
        var window = Open(session);
        try
        {
            int steps = session.History.Count;
            var (operation, editor) = await OpenProperties(window, "NewEffect", [LayerEffectKind.ColorOverlay]);
            var hex = editor.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "EffectColorHex");
            hex.Focus();
            hex.Text = "#abc";
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal("AABBCC", hex.Text);
            Assert.Equal(new SKColor(0xAA, 0xBB, 0xCC), session.Composite().GetPixel(20, 20));
            Assert.Equal(steps, session.History.Count);
            var start = session.Composite().GetPixel(20, 20);
            var swatch = editor.GetVisualDescendants().OfType<ColorSwatch>().Single();
            async Task<DialogWindow> OpenColor()
            {
                var at = swatch.TranslatePoint(new Point(swatch.Bounds.Width / 2, swatch.Bounds.Height / 2), window)!.Value;
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                await Await(() => window.OwnedWindows.OfType<DialogWindow>().Any());
                return window.OwnedWindows.OfType<DialogWindow>().Single();
            }
            var canceled = await OpenColor();
            var picker = canceled.GetVisualDescendants().OfType<WorkingColorPicker>().Single();
            picker.Set(SKColors.Red);
            Assert.Equal(SKColors.Red, session.Composite().GetPixel(20, 20));
            Assert.Equal(steps, session.History.Count);
            canceled.Close(false);
            await Await(() => session.Composite().GetPixel(20, 20) == start);
            var accepted = await OpenColor();
            picker = accepted.GetVisualDescendants().OfType<WorkingColorPicker>().Single();
            picker.Set(SKColors.Orange);
            picker.Set(SKColors.Cyan);
            Assert.Equal(SKColors.Cyan, session.Composite().GetPixel(20, 20));
            Accept(accepted);
            Pump();
            Assert.Equal(steps, session.History.Count);
            Accept(editor);
            await operation;
            Assert.Equal(steps + 1, session.History.Count);
            session.Undo();
            Assert.Equal(SKColors.SlateGray, session.Composite().GetPixel(20, 20));
        }
        finally { Close(window, session); }
    }

    [AvaloniaFact]
    public async Task Last_filter_reuses_applied_noise_on_another_layer_after_cancel()
    {
        var session = EditorSession.NewCanvas(180, 120, new SKColor(120, 120, 120));
        var window = Open(session);
        try
        {
            var initial = session.ActiveLayer!.Pixels!;
            var (applied, editor) = await OpenFilter(window, FilterKind.AddNoise, smart: false);
            SetField(editor, "Amount", 87);
            Accept(editor);
            await applied;
            var noisy = session.ActiveLayer!.Pixels!.Bytes;
            Assert.NotEqual(initial.Bytes, noisy);
            var (canceled, cancelEditor) = await OpenFilter(window, FilterKind.AddNoise, smart: false);
            SetField(cancelEditor, "Amount", 2);
            Cancel(cancelEditor);
            await canceled;
            var second = session.AddImageLayer("Second", Pixels.Clone(initial), new SKPoint(90, 60), fit: false);
            var steps = session.History.Count;
            InvokeFilterMenu(window, "Last Filter");
            await Await(() => session.History.Count == steps + 1);
            Assert.Equal(noisy, second.Pixels!.Bytes);
            session.Undo();
            Assert.Equal(initial.Bytes, session.ActiveLayer!.Pixels!.Bytes);
            session.Redo();
            Assert.Equal(noisy, session.ActiveLayer!.Pixels!.Bytes);
        }
        finally { Close(window, session); }
    }

    [AvaloniaFact]
    public async Task Camera_Raw_geometry_guide_uses_the_main_canvas_and_compare_restores_the_source()
    {
        var session = GridDocument();
        var source = session.ActiveLayer!.Pixels!;
        var window = Open(session);
        try
        {
            InvokeFilterMenu(window, "Camera Raw Filter…");
            var panel = FindDock(window);
            var clipping = panel.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Single(b => b.Name == "CameraRawHighlightClipping");
            clipping.IsChecked = true;
            await Await(() => source.GetPixel(20, 25) != session.ActiveLayer!.Pixels!.GetPixel(20, 25));
            clipping.IsChecked = false;
            await Await(() => source.Bytes.SequenceEqual(session.ActiveLayer!.Pixels!.Bytes));
            var canvas = window.GetVisualDescendants().OfType<CanvasView>().Single();
            panel.GetVisualDescendants().OfType<Expander>().Single(e => e.Tag is CameraRawGroup.Geometry).IsExpanded = true;
            Pump();
            var clear = panel.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CameraRawClearGuides");
            Assert.False(clear.IsEnabled);
            panel.GetVisualDescendants().OfType<CheckBox>().Single(c => Equals(c.Content, "Draw Guides")).IsChecked = true;
            var start = Screen(canvas, window, new(50, 40));
            var end = Screen(canvas, window, new(60, 190));
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Assert.True(clear.IsEnabled);
            clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(clear.IsEnabled);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            var endPoint = Screen(canvas, window, new(323, 84));
            var fromPoint = Screen(canvas, window, new(150, 91));
            window.MouseDown(fromPoint, MouseButton.Left);
            window.MouseUp(endPoint, MouseButton.Left);
            await Await(() => !source.Bytes.SequenceEqual(session.ActiveLayer!.Pixels!.Bytes));
            var scope = panel.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "CameraRawScope").ContextMenu!;
            scope.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Vectorscope")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            foreach (var expander in panel.GetVisualDescendants().OfType<Expander>().Where(e => e.Tag is CameraRawGroup group && group != CameraRawGroup.Geometry))
                expander.IsExpanded = false;
            Pump();
            Assert.True(Screenshots.Save(window, "filter-parity-camera-raw-grid"));
            var compare = panel.GetVisualAncestors().OfType<DockGroup>().First().GetVisualDescendants()
                .OfType<ToggleButton>().Single(c => c.Name == "CameraRawBefore");
            compare.IsChecked = true;
            await Await(() => source.Bytes.SequenceEqual(session.ActiveLayer!.Pixels!.Bytes));
            var steps = session.History.Count;
            Accept(panel);
            await Await(() => session.History.Count == steps + 1);
            Assert.NotEqual(source.Bytes, session.ActiveLayer!.Pixels!.Bytes);
        }
        finally { Close(window, session); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Camera_Raw_samples_fringes_and_applies_without_the_point_range_preview(bool smart)
    {
        var session = EditorSession.NewCanvas(300, 180, SKColors.White);
        var image = Pixels.NewColor(300, 180);
        using (var drawing = new SKCanvas(image))
        using (var fill = new SKPaint { Color = SKColors.Magenta })
        {
            drawing.Clear(SKColors.Cyan);
            drawing.DrawRect(SKRect.Create(0, 0, 100, 180), fill);
            fill.Color = SKColors.Lime;
            drawing.DrawRect(SKRect.Create(100, 0, 100, 180), fill);
        }
        var layer = session.AddImageLayer("Sample stripes", image, fit: false);
        var window = Open(session);
        try
        {
            var steps = session.History.Count;
            var (operation, editor) = await OpenFilter(window, FilterKind.CameraRaw, smart, layer);
            var optics = ShowCameraSection(editor, CameraRawGroup.Optics);
            var eyedropper = optics.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == "CameraRawDefringePicker");
            eyedropper.IsChecked = true;
            Click(new(50, 90));
            Click(new(150, 90));
            double Value(string name) => optics.GetVisualDescendants().OfType<SliderField>().Single(slider => slider.Label == name).Value;
            Assert.Equal(50, Value("Purple Amount"));
            Assert.Equal(275, Value("Purple Hue Low"));
            Assert.Equal(325, Value("Purple Hue High"));
            Assert.Equal(50, Value("Green Amount"));
            Assert.Equal(95, Value("Green Hue Low"));
            Assert.Equal(145, Value("Green Hue High"));
            await Await(() => layer.Pixels!.GetPixel(50, 90) != SKColors.Magenta && layer.Pixels.GetPixel(150, 90) != SKColors.Lime);
            var mixer = ShowCameraSection(editor, CameraRawGroup.Mixer);
            mixer.GetVisualDescendants().OfType<RadioButton>().Single(button => Equals(button.Content, "Point Color")).IsChecked = true;
            Pump();
            mixer.GetVisualDescendants().OfType<CheckBox>().Single(control => Equals(control.Content, "Sample Point Color")).IsChecked = true;
            Assert.False(eyedropper.IsChecked);
            Click(new(50, 90));
            var beforeRange = layer.Pixels!.Bytes;
            var chosenColor = layer.Pixels.GetPixel(50, 90);
            var unrelatedColor = layer.Pixels.GetPixel(250, 90);
            mixer.GetVisualDescendants().OfType<CheckBox>().Single(control => control.Name == "CameraRawVisualizeRange").IsChecked = true;
            await Await(() => layer.Pixels!.GetPixel(250, 90).Blue < unrelatedColor.Blue / 2);
            Assert.Equal(chosenColor, layer.Pixels!.GetPixel(50, 90));
            Assert.Equal(steps, session.History.Count);
            Accept(editor);
            await operation.WaitAsync(TimeSpan.FromSeconds(12));
            Assert.Equal(beforeRange, layer.Pixels!.Bytes);
            Assert.Equal(steps + 1, session.History.Count);

            void Click(SKPoint position)
            {
                var at = Screen(window.Canvas, window, position);
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                Pump();
            }
        }
        finally { Close(window, session); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Camera_Raw_alt_shows_clipped_channels_and_sharpen_mask_without_committing_the_diagnostics(bool smart)
    {
        var session = GridDocument();
        var layer = session.ActiveLayer!;
        var window = Open(session);
        try
        {
            var (operation, editor) = await OpenFilter(window, FilterKind.CameraRaw, smart, layer);
            var light = ShowCameraSection(editor, CameraRawGroup.Light);
            AltDrag(light, "Exposure", 9);
            await Await(() => layer.Pixels!.GetPixel(35, 35) == SKColors.Black);
            window.KeyReleaseQwerty(PhysicalKey.AltLeft, RawInputModifiers.None);
            await Await(() => layer.Pixels!.GetPixel(35, 35).Blue > 40);
            AltDrag(light, "Blacks", 9);
            await Await(() => layer.Pixels!.GetPixel(35, 35) == SKColors.White);
            window.KeyReleaseQwerty(PhysicalKey.AltLeft, RawInputModifiers.None);
            await Await(() => layer.Pixels!.GetPixel(35, 35).Blue > layer.Pixels.GetPixel(35, 35).Red);
            var grade = layer.Pixels!.Bytes;
            var detail = ShowCameraSection(editor, CameraRawGroup.Detail);
            AltDrag(detail, "Masking", 9);
            await Await(() =>
            {
                var flat = layer.Pixels!.GetPixel(35, 35);
                var edge = layer.Pixels.GetPixel(20, 36);
                return flat == SKColors.Black && edge.Red > flat.Red && edge.Red == edge.Blue;
            });
            Accept(editor);
            await operation.WaitAsync(TimeSpan.FromSeconds(12));
            window.KeyReleaseQwerty(PhysicalKey.AltLeft, RawInputModifiers.None);
            Assert.Equal(grade, layer.Pixels!.Bytes);

            void AltDrag(Expander section, string label, double delta)
            {
                var field = section.GetVisualDescendants().OfType<SliderField>().Single(slider => slider.Label == label);
                field.BringIntoView();
                Pump();
                var start = field.TranslatePoint(new Avalonia.Point(130, field.Bounds.Height / 2), window)!.Value;
                var end = start + new Avalonia.Vector(delta, 0);
                window.KeyPressQwerty(PhysicalKey.AltLeft, RawInputModifiers.Alt);
                window.MouseDown(start, MouseButton.Left, RawInputModifiers.Alt);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton | RawInputModifiers.Alt);
                window.MouseUp(end, MouseButton.Left, RawInputModifiers.Alt);
            }
        }
        finally { Close(window, session); }
    }

    private static Expander ShowCameraSection(Control editor, CameraRawGroup group)
    {
        var sections = editor.GetVisualDescendants().OfType<Expander>().ToArray();
        foreach (var section in sections) section.IsExpanded = Equals(section.Tag, group);
        Pump();
        var expanded = sections.Single(section => section.IsExpanded);
        expanded.BringIntoView();
        Pump();
        return expanded;
    }

    [AvaloniaFact]
    public async Task Progressive_Blur_handles_move_on_canvas_and_save_the_applied_render()
    {
        var session = GridDocument();
        var source = session.ActiveLayer!.Pixels!;
        var window = Open(session);
        try
        {
            InvokeFilterMenu(window, "Progressive Blur…");
            var panel = FindDock(window);
            var canvas = window.GetVisualDescendants().OfType<CanvasView>().Single();
            var start = Screen(canvas, window, new(180, 84));
            var end = Screen(canvas, window, new(75, 110));
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            await Await(() => !source.Bytes.SequenceEqual(session.ActiveLayer!.Pixels!.Bytes));
            SetField(panel, "To", 14);
            await Await(() => session.ActiveLayer!.Pixels!.GetPixel(180, 216) != source.GetPixel(180, 216));
            Assert.True(Screenshots.Save(window, "filter-parity-progressive-blur"));
            var steps = session.History.Count;
            Accept(panel);
            await Await(() => session.History.Count == steps + 1);
            using var project = new MemoryStream();
            Composa.IO.ProjectFile.Write(session.Document, project);
            project.Position = 0;
            Assert.Equal(session.ActiveLayer!.Pixels!.Bytes, Composa.IO.ProjectFile.Read(project).ActiveLayer!.Pixels!.Bytes);
        }
        finally { Close(window, session); }
    }

    private static EditorSession GridDocument()
    {
        var session = EditorSession.NewCanvas(360, 240, SKColors.MidnightBlue);
        var image = Pixels.NewColor(360, 240);
        using (var canvas = new SKCanvas(image))
        using (var paint = new SKPaint { Color = SKColors.White, IsAntialias = true, StrokeWidth = 2 })
        {
            canvas.Clear(SKColors.MidnightBlue);
            for (var x = 20; x < 360; x += 20) canvas.DrawLine(x, 0, x, 240, paint);
            for (var y = 20; y < 240; y += 20) canvas.DrawLine(0, y, 360, y, paint);
            paint.Color = SKColors.Gold;
            canvas.DrawCircle(115, 90, 28, paint);
            paint.Color = SKColors.OrangeRed;
            canvas.DrawCircle(230, 137, 36, paint);
            paint.Color = SKColors.Turquoise;
            canvas.DrawCircle(275, 65, 15, paint);
        }
        session.AddImageLayer("Color and geometry grid", image, fit: false);
        return session;
    }

    private static Avalonia.Point Screen(CanvasView canvas, MainWindow window, SKPoint point) =>
        canvas.TranslatePoint(canvas.ToScreen(point), window)!.Value;

    private static Grid FindDock(MainWindow window)
    {
        Pump();
        return window.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Name == "FilterWorkspace");
    }

    private static void InvokeFilterMenu(MainWindow window, string label)
    {
        var menu = window.GetVisualDescendants().OfType<Menu>().First();
        var filters = menu.Items.OfType<MenuItem>().Single(item => item.Header?.ToString()?.Replace("_", "") == "Filter");
        filters.Items.OfType<MenuItem>().Single(item => Equals(item.Header, label)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Camera_Raw_canvas_preview_includes_selection_and_preceding_smart_filters(bool smart, bool editExisting)
    {
        var session = EditorSession.NewCanvas(144, 90, new SKColor(100, 100, 100));
        var layer = session.ActiveLayer!;
        SmartFilter? existing = null;
        if (!smart) session.SelectRect(new SKRect(0, 0, 72, 90));
        else
        {
            session.AddSmartFilter(layer, new FilterSettings { Kind = FilterKind.CameraRaw, CameraRaw = new() { Exposure = 1 } });
            if (editExisting)
            {
                session.AddSmartFilter(layer, new FilterSettings { Kind = FilterKind.CameraRaw, CameraRaw = new() { Exposure = .25 } });
                existing = layer.SmartFilters[^1];
            }
        }
        var window = Open(session);
        try
        {
            var (operation, editor) = await OpenFilter(window, FilterKind.CameraRaw, smart, layer, existing);
            SetField(editor, "Exposure", 1);
            var expected = (Left: smart ? 189 : 138, Right: smart ? 189 : 100);
            await Await(() => Shades(session.Composite()) == expected);
            Accept(editor);
            await operation.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(expected, Shades(session.Composite()));

        }
        finally { Close(window, session); }

        static (int, int) Shades(SKBitmap bitmap) => (bitmap.GetPixel(bitmap.Width / 4, bitmap.Height / 2).Red,
            bitmap.GetPixel(bitmap.Width * 3 / 4, bitmap.Height / 2).Red);
    }

    [AvaloniaFact]
    public async Task Editing_auto_temperature_updates_white_balance_mode()
    {
        var session = EditorSession.NewCanvas(144, 90, new SKColor(140, 112, 94));
        var window = Open(session);
        try
        {
            var (operation, dialog) = await OpenFilter(window, FilterKind.CameraRaw, smart: true);
            var balance = dialog.GetVisualDescendants().OfType<ComboBox>().Single(box => box.Items.Cast<object>().Contains("Custom") && box.Items.Cast<object>().Contains("Auto"));
            balance.SelectedIndex = 1;
            SetField(dialog, "Temperature", 22);
            Assert.Equal("Custom", balance.SelectedItem);
            Accept(dialog);
            await operation.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(CameraRawWhiteBalance.Custom, session.ActiveLayer!.SmartFilters.Single().Settings.CameraRaw.WhiteBalance);
        }
        finally { Close(window, session); }
    }

    [AvaloniaTheory]
    [InlineData(FilterKind.Sharpen, "Amount")]
    [InlineData(FilterKind.AddNoise, "Amount")]
    [InlineData(FilterKind.Vignette, "Amount")]
    [InlineData(FilterKind.BloomGlow, "Amount")]
    [InlineData(FilterKind.TonalContrast, "Amount")]
    [InlineData(FilterKind.LensCorrection, "Remove Distortion")]
    [InlineData(FilterKind.CameraRaw, "Exposure")]
    public async Task Apply_retains_a_neutral_edit_of_an_existing_smart_filter(FilterKind kind, string field)
    {
        var session = EditorSession.NewCanvas(180, 120, SKColors.CornflowerBlue);
        var layer = session.ActiveLayer!;
        var source = layer.Pixels!;
        session.AddSmartFilter(layer, new FilterSettings { Kind = kind, Amount = 60, Distortion = 40, CameraRaw = new() { Exposure = 1 } });
        var existing = layer.SmartFilters.Single();
        var window = Open(session);
        try
        {
            var (operation, dialog) = await OpenFilter(window, kind, smart: true, layer, existing);
            SetField(dialog, field, 0);
            Accept(dialog);
            await operation.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            var updated = session.ActiveLayer!.SmartFilters.Single();
            Assert.True(updated.Settings.IsIdentity);
            Assert.Equal(existing.Id, updated.Id);
            Assert.Same(source, session.ActiveLayer.Pixels);
            session.Undo(); Assert.Equal(existing, session.ActiveLayer!.SmartFilters.Single());
            session.Redo(); Assert.Equal(updated, session.ActiveLayer!.SmartFilters.Single());
        }
        finally { Close(window, session); }
    }

    [AvaloniaTheory]
    [InlineData(AdjustmentKind.BrightnessContrast, "Brightness", 1)]
    [InlineData(AdjustmentKind.HueSaturation, "Hue", 1)]
    [InlineData(AdjustmentKind.Levels, "Gamma", .02)]
    [InlineData(AdjustmentKind.Exposure, "Exposure", .01)]
    public async Task Direct_adjustments_render_during_a_stream_of_slider_changes(AdjustmentKind kind, string label, double increment)
    {
        var session = EditorSession.NewCanvas(180, 120, SKColors.CornflowerBlue);
        var window = Open(session);
        try
        {
            var history = session.History.Count;
            (Task operation, Control dialog) = kind is AdjustmentKind.HueSaturation or AdjustmentKind.Levels
                ? await OpenProperties(window, "Adjust", [kind]) : await OpenDialog(window, "Adjust", [kind]);
            var start = kind == AdjustmentKind.Levels ? (double)LevelField(dialog, label).Value!.Value
                : dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == label).Value;
            var last = session.ActiveLayer!.Pixels;
            var frames = 0;
            for (var i = 1; i <= 64; i++)
            {
                if (kind == AdjustmentKind.Levels) LevelField(dialog, label).Value = (decimal)(start + i * increment);
                else SetField(dialog, label, start + i * increment);
                await Task.Delay(8, TestContext.Current.CancellationToken);
                Pump();
                if (ReferenceEquals(last, session.ActiveLayer.Pixels)) continue;
                last = session.ActiveLayer.Pixels;
                frames++;
            }
            Assert.True(frames >= 8, $"Only {frames} previews published during 64 slider changes.");
            Accept(dialog);
            await operation.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(history + 1, session.History.Count);
        }
        finally { Close(window, session); }
    }

    [AvaloniaFact]
    public async Task Levels_displays_the_clamped_inputs_before_apply()
    {
        var session = EditorSession.NewCanvas(180, 120, SKColors.CornflowerBlue);
        var window = Open(session);
        try
        {
            var (operation, dialog) = await OpenProperties(window, "NewAdjustmentLayer", [AdjustmentKind.Levels]);
            LevelField(dialog, "Input white").Value = 65;
            LevelField(dialog, "Input black").Value = 100;
            Assert.Equal(63, LevelField(dialog, "Input black").Value);
            LevelField(dialog, "Input white").Value = 10;
            Assert.Equal(65, LevelField(dialog, "Input white").Value);
            Accept(dialog);
            await operation.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            var levels = Assert.IsType<LevelsAdjustment>(session.ActiveLayer!.Adjustment);
            Assert.Equal((63d, 65d), (levels.Ranges[0].InputBlack, levels.Ranges[0].InputWhite));
        }
        finally { Close(window, session); }
    }

    [AvaloniaTheory]
    [InlineData(FilterKind.CameraRaw, "Exposure", false)]
    [InlineData(FilterKind.CameraRaw, "Exposure", true)]
    [InlineData(FilterKind.GaussianBlur, "Radius", false)]
    [InlineData(FilterKind.MotionBlur, "Distance", true)]
    public async Task Frequent_input_updates_the_draft_and_apply_commits_the_latest_exact_settings(FilterKind kind, string label, bool smart)
    {
        var session = EditorSession.NewCanvas(302, 200, SKColors.CornflowerBlue, ColorDepth.Sixteen);
        session.AssignColorProfile(RgbProfile.DisplayP3);
        var source = Pixels.Clone(session.ActiveLayer!.Pixels!);
        using (var canvas = new SKCanvas(source))
        using (var paint = new SKPaint { Color = SKColors.Goldenrod }) canvas.DrawRect(90, 65, 65, 87, paint);
        session.ActiveLayer.Pixels = source;
        var history = session.History.Count;
        var reference = new EditorSession(session.Document.Clone());
        var window = new MainWindow { Width = 1280, Height = 820 }; window.Show(); window.AddSession(session);
        try
        {
            var (operation, dialog) = await OpenFilter(window, kind, smart);
            var image = dialog.GetVisualDescendants().OfType<Image>().SingleOrDefault(i => i.Name is "CameraRawPreview" or "FilterLayerPreview");
            var field = dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == label);
            var set = typeof(SliderField).GetMethod("SetFromUser", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var frames = 0;
            object? previous = image != null ? image.Source : session.ActiveLayer.Pixels;
            var token = TestContext.Current.CancellationToken;
            for (var i = 1; i <= 40; i++)
            {
                set.Invoke(field, [kind == FilterKind.CameraRaw ? i * .05 : 8d + i]);
                await Task.Delay(8, token); Pump();
                object? current = image != null ? image.Source : session.ActiveLayer.Pixels;
                if (current != null && !ReferenceEquals(current, previous)) { previous = current; frames++; }
            }
            Assert.True(frames >= 2, $"{kind}: received {frames} drafts while changing the value.");
            Accept(dialog);
            await operation.WaitAsync(TimeSpan.FromSeconds(20), token);
            var settings = new FilterSettings { Kind = kind, Radius = field.Value, CameraRaw = new() { Exposure = field.Value } };
            if (smart) reference.AddSmartFilter(reference.ActiveLayer!, settings);
            else reference.ApplyFilter(settings);
            Assert.Equal(history + 1, session.History.Count);
            Assert.Equal(reference.ActiveLayer!.Pixels!.Bytes, session.ActiveLayer!.Pixels!.Bytes);
            Assert.Equal(ColorDepth.Sixteen, Pixels.DepthOf(session.ActiveLayer.Pixels));
            Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(session.ActiveLayer.Pixels));
            session.Undo(); Assert.Same(source, session.ActiveLayer!.Pixels);
            session.Redo(); Assert.Equal(reference.ActiveLayer.Pixels.Bytes, session.ActiveLayer!.Pixels!.Bytes);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            session.MarkSaved("interactive-filter.cmps", session.History.CurrentId); window.Close();
        }
    }

    [AvaloniaFact]
    public async Task A_stale_exact_request_cannot_publish_after_input_changes_or_a_session_switch()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new List<double>();
        var currentSession = true;
        var queue = new FilterPreviewQueue(async (value, current) =>
        {
            started.Add(value.Radius);
            await gate.Task;
            return current();
        }, () => currentSession);
        var original = queue.Render(new() { Radius = 2 });
        var superseded = queue.Render(new() { Radius = 10 });
        var latest = queue.Render(new() { Radius = 30 });
        Assert.False(await superseded);
        gate.SetResult();
        Assert.False(await original);
        Assert.True(await latest);
        Assert.Equal([2, 30], started);
        currentSession = false;
        Assert.False(await queue.Render(new() { Radius = 40 }));
        Assert.Equal([2, 30], started);
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static MainWindow Open(EditorSession session)
    {
        var window = new MainWindow { Width = 1280, Height = 820 };
        window.Show(); window.AddSession(session); Pump();
        return window;
    }

    private static async Task<(Task Task, Control Editor)> OpenProperties(MainWindow window, string method, object?[] args)
    {
        var task = (Task)typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args)!;
        await Await(() => window.GetVisualDescendants().OfType<Grid>().Any(grid => grid.Name == "FilterWorkspace"));
        return (task, FindDock(window));
    }

    private static async Task<(Task Task, DialogWindow Dialog)> OpenDialog(MainWindow window, string method, object?[] args)
    {
        var task = (Task)typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args)!;
        await Await(() => window.OwnedWindows.OfType<DialogWindow>().Any());
        Pump();
        return (task, window.OwnedWindows.OfType<DialogWindow>().Single());
    }

    private static async Task<(Task Task, Control Editor)> OpenFilter(MainWindow window, FilterKind kind, bool smart,
        Layer? layer = null, SmartFilter? existing = null) =>
        await OpenProperties(window, smart ? "SmartFilter" : "Filter", smart ? [kind, layer, existing] : [kind]);

    private static void Cancel(Control panel) => panel.GetVisualDescendants().OfType<Button>()
        .Single(button => Equals(button.Content, "Cancel")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static NumericUpDown LevelField(Control panel, string name) => panel.GetVisualDescendants().OfType<NumericUpDown>()
        .Single(field => field.Name == "Levels" + name.Replace(" ", ""));

    private static void SetField(Control dialog, string label, double value)
    {
        var field = dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == label);
        typeof(SliderField).GetMethod("SetFromUser", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(field, [value]);
    }

    private static void Accept(Control dialog) => dialog.GetVisualDescendants().OfType<Button>()
        .Single(b => dialog is DialogWindow ? b.IsDefault : Equals(b.Content, "Apply") || Equals(b.Content, "OK")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Close(MainWindow window, EditorSession session)
    {
        foreach (var modal in window.OwnedWindows.ToArray()) modal.Close();
        session.MarkSaved("interactive-filters.cmps", session.History.CurrentId);
        window.Close();
    }

    private static async Task Await(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (!predicate())
        {
            Assert.True(DateTime.UtcNow < deadline, "No matching preview was published.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
            Pump();
        }
    }
}
