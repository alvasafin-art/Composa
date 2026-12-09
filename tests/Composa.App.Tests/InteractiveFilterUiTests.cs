using System.Reflection;
using Avalonia;
using Avalonia.Controls;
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
            Assert.True(Screenshots.Save(window, "filter-panels-camera-raw-default"));
            var cameraControls = cameraEditor.GetVisualDescendants();
            var wheel = cameraControls.OfType<CameraRawGradeWheel>().First(w => w.IsEffectivelyVisible);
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
            var preview = blurEditor.GetVisualDescendants().OfType<CheckBox>().Single(checkbox => Equals(checkbox.Content, "Preview"));
            Assert.True(preview.IsChecked);
            await Await(() => !source.Bytes.SequenceEqual(session.ActiveLayer!.Pixels!.Bytes));
            SaveFloating(window, (DialogWindow)blurEditor, "filter-panels-gaussian");
            preview.IsChecked = false;
            Assert.Equal(source.Bytes, session.ActiveLayer!.Pixels!.Bytes);
            ((Window)blurEditor).Close(false);
            await blur;

            var (effect, effectEditor) = await OpenDialog(window, "NewEffect", [LayerEffectKind.DropShadow]);
            SaveFloating(window, effectEditor, "filter-panels-effects");
            effectEditor.Close(false);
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
            var (operation, editor) = await OpenDialog(window, "NewEffect", [LayerEffectKind.ColorOverlay]);
            var hex = editor.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "EffectColorHex");
            hex.Focus();
            hex.Text = "#abc";
            editor.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal("AABBCC", hex.Text);
            Assert.Equal(new SKColor(0xAA, 0xBB, 0xCC), session.Composite().GetPixel(20, 20));
            Assert.Equal(steps, session.History.Count);
            var start = session.Composite().GetPixel(20, 20);
            var swatch = editor.GetVisualDescendants().OfType<ColorSwatch>().Single();
            async Task<DialogWindow> OpenColor()
            {
                var at = swatch.TranslatePoint(new Point(swatch.Bounds.Width / 2, swatch.Bounds.Height / 2), editor)!.Value;
                editor.MouseDown(at, MouseButton.Left);
                editor.MouseUp(at, MouseButton.Left);
                await Await(() => editor.OwnedWindows.OfType<DialogWindow>().Any());
                return editor.OwnedWindows.OfType<DialogWindow>().Single();
            }
            var canceled = await OpenColor();
            var picker = canceled.GetVisualDescendants().OfType<ColorView>().Single();
            picker.Color = Avalonia.Media.Colors.Red;
            Assert.Equal(SKColors.Red, session.Composite().GetPixel(20, 20));
            Assert.Equal(steps, session.History.Count);
            canceled.Close(false);
            await Await(() => session.Composite().GetPixel(20, 20) == start);
            var accepted = await OpenColor();
            picker = accepted.GetVisualDescendants().OfType<ColorView>().Single();
            picker.Color = Avalonia.Media.Colors.Orange;
            picker.Color = Avalonia.Media.Colors.Cyan;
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
            ((DialogWindow)cancelEditor).Close(false);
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
            panel.GetVisualDescendants().OfType<CheckBox>().Single(c => Equals(c.Content, "Draw Guides")).IsChecked = true;
            var start = Screen(canvas, window, new(50, 40));
            var end = Screen(canvas, window, new(60, 190));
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
            var compare = panel.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Name == "CameraRawPreviewToggle");
            compare.IsChecked = false;
            await Await(() => source.Bytes.SequenceEqual(session.ActiveLayer!.Pixels!.Bytes));
            var steps = session.History.Count;
            Accept(panel);
            await Await(() => session.History.Count == steps + 1);
            Assert.NotEqual(source.Bytes, session.ActiveLayer!.Pixels!.Bytes);
        }
        finally { Close(window, session); }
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
            var panel = window.OwnedWindows.OfType<DialogWindow>().Single();
            var canvas = window.GetVisualDescendants().OfType<CanvasView>().Single();
            var start = Screen(canvas, window, new(180, 84));
            var end = Screen(canvas, window, new(75, 110));
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            await Await(() => !source.Bytes.SequenceEqual(session.ActiveLayer!.Pixels!.Bytes));
            SetField(panel, "To", 14);
            await Await(() => session.ActiveLayer!.Pixels!.GetPixel(180, 216) != source.GetPixel(180, 216));
            SaveFloating(window, panel, "filter-parity-progressive-blur");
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
    public async Task Camera_Raw_thumbnail_matches_selection_and_preceding_smart_filters(bool smart, bool editExisting)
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
            var image = editor.GetVisualDescendants().OfType<Image>().SingleOrDefault(i => i.Name == "CameraRawPreview");
            SetField(editor, "Exposure", 1);
            var expected = (Left: smart ? 189 : 138, Right: smart ? 189 : 100);
            await Await(() => (smart ? Thumbnail() : Shades(session.Composite())) == expected);
            Accept(editor);
            await operation.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(expected, Shades(session.Composite()));

            (int, int) Thumbnail()
            {
                if (image?.Source is not Bitmap bitmap) return (-1, -1);
                using var stream = new MemoryStream();
                bitmap.Save(stream);
                stream.Position = 0;
                using var rendered = SKBitmap.Decode(stream);
                return Shades(rendered);
            }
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
            var (operation, dialog) = await OpenDialog(window, "SmartFilter", [FilterKind.CameraRaw, null, null]);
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
            var (operation, dialog) = await OpenDialog(window, "SmartFilter", [kind, layer, existing]);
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
    [InlineData(AdjustmentKind.Levels, "Midtones", .02)]
    [InlineData(AdjustmentKind.Exposure, "Exposure", .01)]
    public async Task Direct_adjustments_render_during_a_stream_of_slider_changes(AdjustmentKind kind, string label, double increment)
    {
        var session = EditorSession.NewCanvas(180, 120, SKColors.CornflowerBlue);
        var window = Open(session);
        try
        {
            var history = session.History.Count;
            var (operation, dialog) = await OpenDialog(window, "Adjust", [kind]);
            var field = dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == label);
            var start = field.Value;
            var last = session.ActiveLayer!.Pixels;
            var frames = 0;
            for (var i = 1; i <= 64; i++)
            {
                SetField(dialog, label, start + i * increment);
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
            var (operation, dialog) = await OpenDialog(window, "NewAdjustmentLayer", [AdjustmentKind.Levels]);
            SetField(dialog, "Input white", 65);
            SetField(dialog, "Input black", 100);
            Assert.Equal(63, dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == "Input black").Value);
            SetField(dialog, "Input white", 10);
            Assert.Equal(65, dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == "Input white").Value);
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

    private static void SaveFloating(Window owner, DialogWindow panel, string name)
    {
        Assert.True(Screenshots.Save(owner, name + "-window"));
        Assert.True(Screenshots.Save(panel, name + "-panel"));
        var canvas = owner.GetVisualDescendants().OfType<CanvasView>().Single();
        var position = DialogWindow.CenterOnCanvasEdge(owner, canvas, panel.ClientSize);
        File.WriteAllText(Path.Combine(Screenshots.Folder, name + "-position.txt"), $"{(int)position.X},{(int)position.Y}");
    }

    private static async Task<(Task Task, DialogWindow Dialog)> OpenDialog(MainWindow window, string method, object?[] args)
    {
        var task = (Task)typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args)!;
        await Await(() => window.OwnedWindows.OfType<DialogWindow>().Any());
        Pump();
        return (task, window.OwnedWindows.OfType<DialogWindow>().Single());
    }

    private static async Task<(Task Task, Control Editor)> OpenFilter(MainWindow window, FilterKind kind, bool smart,
        Layer? layer = null, SmartFilter? existing = null)
    {
        if (smart || kind != FilterKind.CameraRaw)
        {
            var (task, dialog) = await OpenDialog(window, smart ? "SmartFilter" : "Filter", smart ? [kind, layer, existing] : [kind]);
            return (task, dialog);
        }
        var result = (Task)typeof(MainWindow).GetMethod("Filter", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [kind])!;
        await Await(() => window.GetVisualDescendants().OfType<Grid>().Any(grid => grid.Name == "FilterWorkspace"));
        return (result, FindDock(window));
    }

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
