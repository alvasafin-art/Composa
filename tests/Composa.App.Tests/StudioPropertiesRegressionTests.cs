using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.AI;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Filters;
using Composa.IO;
using Composa.Model;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class StudioPropertiesRegressionTests
{
    [AvaloniaFact]
    public async Task Every_preview_has_visible_commands_and_effects_edit_directly()
    {
        var window = new MainWindow { Width = 1150, Height = 850 };
        window.Show();
        var session = EditorSession.NewCanvas(128, 96, SKColors.CornflowerBlue);
        window.AddSession(session);
        var token = TestContext.Current.CancellationToken;
        var history = session.History.CurrentId;
        async Task Check(string entry, params object?[] args)
        {
            var pending = Invoke(window, entry, args);
            var panel = PropertiesTest.Open(window);
            Assert.Empty(window.OwnedWindows);
            var actions = PropertiesTest.Actions(panel);
            window.UpdateLayout();
            var scroll = panel.GetVisualDescendants().OfType<ScrollViewer>().Single(c => c.Name == "PropertiesEditorScroll");
            if (panel.IsVisualAncestorOf(actions))
            {
                Assert.InRange(actions.Bounds.Top - scroll.Bounds.Bottom, 0, 12);
                Assert.True(actions.Bounds.Bottom <= panel.Bounds.Height + .5, entry);
            }
            else
            {
                Assert.Contains(actions.GetVisualAncestors().OfType<Grid>(), grid => grid.Name == "PreviewOptions");
                Assert.True(actions.TranslatePoint(default,window)!.Value.Y < scroll.TranslatePoint(default,window)!.Value.Y);
            }
            Assert.True(actions.IsEffectivelyVisible && actions.Bounds.Height >= 26, entry);
            Assert.Contains(actions.Children.OfType<Button>(), button => Equals(button.Content, Locale.T("Apply")));
            foreach (var button in actions.Children.OfType<Button>())
            {
                Assert.Equal(Avalonia.Layout.VerticalAlignment.Center, button.VerticalContentAlignment);
                var text = button.GetVisualDescendants().OfType<ContentPresenter>().Single();
                Assert.Equal(Avalonia.Layout.VerticalAlignment.Center, text.VerticalContentAlignment);
            }
            PropertiesTest.Press(panel, "Cancel");
            await pending.WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.Equal(history, session.History.CurrentId);
        }
        try
        {
            foreach (var kind in Enum.GetValues<FilterKind>())
            {
                await Check("Filter", kind);
                await Check("SmartFilter", kind, null, null);
            }
            foreach (var kind in Enum.GetValues<LayerEffectKind>())
            {
                await Invoke(window, "NewEffect", kind);
                Dispatcher.UIThread.RunJobs();
                Assert.Null(PropertiesTest.Find(window));
                Assert.False(session.HasPendingEdit);
                Assert.True(session.ActiveLayer!.Effects!.Contains(kind));
                var controls = window.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "LayerEffectProperties");
                Assert.NotEmpty(controls.GetVisualDescendants().OfType<SliderField>());
                Assert.DoesNotContain(controls.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, Locale.T("Apply")));
                session.Undo();
                Assert.Equal(history, session.History.CurrentId);
                Assert.Null(session.ActiveLayer!.Effects);
            }
            foreach (var kind in Enum.GetValues<AdjustmentKind>().Where(kind => kind != AdjustmentKind.Invert))
            {
                await Check("Adjust", kind);
                await Check("NewAdjustmentLayer", kind);
            }
            await Check("Liquify");
        }
        finally { Close(window, session); }
    }

    [AvaloniaTheory]
    [InlineData(AdjustmentKind.Curves, "i3-curves")]
    [InlineData(AdjustmentKind.BlackAndWhite, "i4-black-and-white")]
    [InlineData(AdjustmentKind.ChannelMixer, "i5-channel-mixer")]
    public async Task Adjustments_fit_the_properties_column_and_keep_actions_under_the_settings(AdjustmentKind kind, string screenshot)
    {
        var previous = Locale.Language;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1280, Height = 940 };
        var session = Photo(window);
        try
        {
            var state = session.History.CurrentId;
            var edit = Invoke(window, "Adjust", kind);
            var panel = PropertiesTest.Open(window);
            window.UpdateLayout();
            Assert.Empty(window.OwnedWindows);
            var sliders = panel.GetVisualDescendants().OfType<SliderField>().Where(field => field.IsEffectivelyVisible).ToArray();
            Assert.NotEmpty(sliders);
            Assert.All(sliders, field => Assert.Equal(sliders[0].Bounds.Width, field.Bounds.Width, 1));
            var footer = PropertiesTest.Actions(panel);
            Assert.True(footer.IsEffectivelyVisible && footer.Bounds.Height >= 26);
            Assert.Contains(footer.GetVisualAncestors().OfType<Grid>(), grid => grid.Name == "PreviewOptions");
            Assert.True(footer.TranslatePoint(default, window)!.Value.Y < panel.TranslatePoint(default, window)!.Value.Y);
            var reset = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "AdjustmentReset");
            Assert.Contains(reset.GetVisualAncestors().OfType<Grid>(), grid => grid.Name == "PreviewOptions");
            Assert.IsAssignableFrom<Control>(reset.Content);
            if (kind == AdjustmentKind.Curves)
                Assert.DoesNotContain(panel.GetVisualDescendants().OfType<TextBlock>(), label =>
                    label.Text == Locale.T("Drag a point · arrows adjust (Shift: 10) · Ctrl-click or Delete removes it."));
            Assert.True(Screenshots.Save(window, screenshot));
            PropertiesTest.Press(panel, "Cancel");
            await edit;
            Assert.Equal(state, session.History.CurrentId);
        }
        finally { Close(window, session); Locale.Language = previous; }
    }

    [AvaloniaFact]
    public async Task Foreground_and_scene_light_colors_show_in_properties_and_leave_room_for_the_panel_menu()
    {
        var previous = Locale.Language;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1280, Height = 960 };
        var session = Photo(window);
        try
        {
            var pending = Invoke(window, "PickColor", true);
            var panel = PropertiesTest.Color(window);
            Assert.Empty(window.OwnedWindows);
            Assert.True(Screenshots.Save(window, "i2-foreground"));
            PropertiesTest.Press(panel, "Cancel");
            await pending;

            var light = window.StartSceneDepth(SceneDepthKind.SceneLight, analyze: false, newLight: true)!;
            Assert.True(light.DirectionalLight);
            const int w = 64, h = 48;
            var depth = Enumerable.Range(0, w * h).Select(index => 1f + (index % w) / (float)w).ToArray();
            var normals = Enumerable.Range(0, w * h * 3).Select(index => index % 3 == 2 ? -1f : 0f).ToArray();
            Assert.True(light.Adopt(light.CaptureInput(), new MoGeMap(w, h, 60, depth, normals)));
            Assert.True(await window.WaitSceneLight());
            window.UpdateLayout();
            var compare = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "DepthBefore");
            var header = compare.GetVisualAncestors().OfType<Grid>().First(grid => grid.Name == "DockTabStrip");
            var menu = header.Children.OfType<Button>().Single(button => button.Name == "DockPanelMenu");
            var compareRight = compare.TranslatePoint(new Point(compare.Bounds.Width, 0), header);
            var menuLeft = menu.TranslatePoint(default, header);
            Assert.True(menu.IsEffectivelyVisible && menu.IsEnabled);
            Assert.True(compareRight.HasValue && menuLeft.HasValue && compareRight.Value.X <= menuLeft.Value.X);
            Assert.True(Screenshots.Save(window, "i8-scene-light-header"));

            ComboBox Sources() => window.GetVisualDescendants().OfType<ComboBox>()
                .Single(combo => combo.Name == "SceneLightSources");
            Color SourceColor(Control host) => Assert.IsType<SolidColorBrush>(host.GetVisualDescendants().OfType<ColorSwatch>()
                .Single(swatch => swatch.Name == "SceneLightSourceSwatch").Background).Color;
            var addLight = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "SceneLightAdd");
            Assert.Equal(addLight.Bounds.Height, Sources().Bounds.Height);
            Assert.Equal(addLight.CornerRadius, Sources().CornerRadius);
            var firstColor = Color.FromUInt32(light.Controls.LightAt(0).Color);
            Assert.Equal(firstColor, SourceColor(Sources()));
            Click(window, "SceneLightAdd");
            Assert.Equal(1, Sources().SelectedIndex);

            Click(window, "SceneLightColor");
            panel = PropertiesTest.Color(window);
            Assert.Empty(window.OwnedWindows);
            var picker = panel.GetVisualDescendants().OfType<WorkingColorPicker>().Single();
            Click(window, "ColorPaletteToggle");
            Dispatcher.UIThread.RunJobs();
            var swatches = picker.GetVisualDescendants().OfType<Button>().Where(button => button.Name == "ColorPaletteSwatch").ToArray();
            Assert.NotEmpty(swatches);
            var paletteHeading = picker.GetVisualDescendants().OfType<TextBlock>().Single(label => label.Name == "ColorPaletteHeading");
            var spectrum = picker.GetVisualDescendants().OfType<Control>().Single(control => control.Name == "ColorSquare");
            Assert.Equal(spectrum.TranslatePoint(default, window)!.Value.X, paletteHeading.TranslatePoint(default, window)!.Value.X, 1);
            Assert.Equal(spectrum.TranslatePoint(default, window)!.Value.X, swatches[0].TranslatePoint(default, window)!.Value.X, 1);
            swatches.First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(Screenshots.Save(window, "i7-scene-light-palette"));
            var secondColor = new SKColor(82, 158, 250);
            picker.Set(secondColor);
            PropertiesTest.Press(panel, "Apply");
            await Until(() => PropertiesTest.FindColor(window) == null);
            var sources = Sources();
            Assert.Equal(secondColor.ToAvalonia(), SourceColor(sources));
            Assert.True(Screenshots.Save(window, "scene-light-source-color"));
            sources.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(firstColor, SourceColor(Assert.IsType<ComboBoxItem>(sources.ContainerFromIndex(0))));
            Assert.Equal(secondColor.ToAvalonia(), SourceColor(Assert.IsType<ComboBoxItem>(sources.ContainerFromIndex(1))));
            Assert.True(Screenshots.Save(window, "scene-light-source-list"));
            sources.IsDropDownOpen = false;
            Click(window, "DepthCancel");
        }
        finally { Close(window, session); Locale.Language = previous; }
    }

    [AvaloniaFact]
    public async Task Large_api_ranges_leave_the_model_and_run_buttons_inside_the_dock()
    {
        const string variable = "COMPOSA_IMAGE_API_KEY";
        var key = Environment.GetEnvironmentVariable(variable);
        var previous = Locale.Language;
        Locale.Language = "ru";
        Environment.SetEnvironmentVariable(variable, "test-only");
        var window = new MainWindow { Width = 1100, Height = 920 };
        window.Settings.ImageGenerationRoute = ImageGenerationRoute.DirectApi;
        window.Settings.ImageGenerationApiUrl = "http://127.0.0.1:1/v1";
        window.Settings.ImageGenerationApiModel = "Studio Image";
        var endpoint = DirectImageGenerator.Endpoint(window.Settings.ImageGenerationApiUrl).AbsoluteUri;
        window.Settings.ImageApiRates[endpoint] = new() { ["Studio Image"] = new ImageApiRate(2.7m, 15525.27m, "RUB") };
        var session = Photo(window);
        try
        {
            var dock = window.GetVisualDescendants().OfType<SideDock>().Single();
            var section = dock.Section("AI Generation");
            dock.SetVisible(section, true);
            dock.Activate(section);
            await Until(() => section.Content.GetVisualDescendants().OfType<StackPanel>()
                .Any(row => row.Name == "AiCreditEstimate" && row.IsEffectivelyVisible));
            var controls = section.Content.GetVisualDescendants().ToArray();
            var badge = controls.OfType<StackPanel>().Single(row => row.Name == "AiCreditEstimate");
            Assert.Equal("≈15526 RUB", badge.Children.OfType<TextBlock>().Single().Text);
            Assert.Contains("15525", Assert.IsType<string>(ToolTip.GetTip(badge)));
            Assert.True(badge.Children[0].IsEffectivelyVisible);
            var model = controls.OfType<ComboBox>().Single(combo => combo.Name == "AiModelPicker");
            var run = controls.OfType<Button>().Single(button => button.Name == "AiRun");
            window.UpdateLayout();
            Assert.Equal(Palette.FieldRadius, model.CornerRadius);
            Assert.InRange(model.Bounds.Width, 70, section.Content.Bounds.Width);
            var right = run.TranslatePoint(new Point(run.Bounds.Width, 0), section.Content)!.Value.X;
            Assert.InRange(right, 0, section.Content.Bounds.Width);
            Assert.InRange(run.TranslatePoint(new Point(0, run.Bounds.Height), window)!.Value.Y, 0, window.ClientSize.Height - 26);
            Assert.True(Screenshots.Save(window, "i1-ai-cost"));
        }
        finally
        {
            Close(window, session);
            Locale.Language = previous;
            Environment.SetEnvironmentVariable(variable, key);
        }
    }

    [AvaloniaFact]
    public async Task Vulkan_installs_from_performance_with_no_file_picker()
    {
        if (!MoGeVulkanInstallation.IsSupported || Environment.GetEnvironmentVariable("COMPOSA_REVIEW_VULKAN") != "1") return;
        var previous = Locale.Language;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1280, Height = 850 };
        window.Show();
        try
        {
            var settings = new Settings { UseSelectionGpu = true };
            var pending = AiDialogs.SettingsDialog(window, settings, window.AiTasks, page: 7);
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(window.OwnedWindows);
            var button = dialog.GetVisualDescendants().OfType<Button>().Single(control => control.Name == "InstallMoGeVulkan");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Equals(button.Content, Locale.T("Reinstall Vulkan")));
            Assert.Empty(dialog.OwnedWindows);
            var selection = dialog.GetVisualDescendants().OfType<ComboBox>().Single(control => control.Name == "MoGe3Backend");
            Assert.Contains("Vulkan", Assert.IsType<string>(selection.SelectedItem));
            Assert.True(Screenshots.Save(dialog, "i6-vulkan-installed"));
            dialog.Close(true);
            Assert.True(await pending);
            Assert.True(File.Exists(settings.MoGe3VulkanRunner));
            Assert.Equal(GeometryBackend.Vulkan, settings.MoGe3Backend);
        }
        finally { window.Close(); Locale.Language = previous; }
    }

    [AvaloniaFact]
    public async Task Local_upscale_can_be_cancelled_from_properties_while_processing()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_REVIEW_UPSCALE") != "1") return;
        Assert.True(ModelRunner.CanRun(SiaxUpscaler.Model));
        var previous = Locale.Language;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1280, Height = 860 };
        var session = Photo(window, 288);
        try
        {
            var state = session.History.CurrentId;
            var pending = Invoke(window, "UpscaleLocal", (object?)null);
            Click(window, "Upscale2");
            await Until(() => PropertiesTest.Find(window)?.GetVisualDescendants().OfType<ProgressBar>()
                .Any(bar => bar.Name == "UpscaleProgress" && !bar.IsIndeterminate && bar.Value is >= .45 and < 1) == true);
            var panel = PropertiesTest.Open(window);
            Assert.Empty(window.OwnedWindows);
            Assert.True(Screenshots.Save(window, "i9-upscale-progress"));
            PropertiesTest.Press(panel, "Cancel");
            await pending;
            Assert.Same(session, Assert.Single(window.Sessions));
            Assert.Equal(state, session.History.CurrentId);
        }
        finally { Close(window, session); Locale.Language = previous; }
    }

    [AvaloniaFact]
    public void The_brush_uses_the_live_properties_color_only_on_editable_raster_layers()
    {
        var previous = Locale.Language;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1280, Height = 920 };
        var session = Photo(window);
        try
        {
            window.SelectTool(Tool.Brush);
            var picker = VisibleControls<WorkingColorPicker>(window).Single();
            Assert.Null(PropertiesTest.Find(window));
            var history = session.History.CurrentId;
            var hex = picker.GetVisualDescendants().OfType<PaintValueField>().Single(field => field.Name == "ColorHex");
            Assert.True(hex.Focus());
            hex.Text = "2A90ED";
            Dispatcher.UIThread.RunJobs();
            var color = new SKColor(0x2A, 0x90, 0xED);
            Assert.Equal(color, session.Foreground);
            Assert.Equal(history, session.History.CurrentId);
            var point = new SKPoint(session.Document.Width * .32f, session.Document.Height * .64f);
            ClickAt(window, CanvasPoint(window, point));
            Assert.Equal(color, session.SampleColor((int)point.X, (int)point.Y));
            Click(window, "ColorPaletteToggle");
            Assert.True(Screenshots.Save(window, "brush-live-color"));
            session.SetLayerLocks(session.ActiveLayer!, LayerLocks.Pixels);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(VisibleControls<WorkingColorPicker>(window));
        }
        finally { Close(window, session); Locale.Language = previous; }
    }

    [AvaloniaFact]
    public async Task Text_color_fields_preview_on_the_canvas_before_apply_and_cancel_restores_the_pixels()
    {
        var previous = Locale.Language;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1280, Height = 920 };
        var session = Photo(window);
        try
        {
            var original = new SKColor(0xFF, 0xF1, 0xD4);
            var selected = new SKColor(0x66, 0xDD, 0xBB);
            session.AddText(new SKPoint(session.Document.Width * .25f, session.Document.Height * .28f), session.TextDefaults with
            {
                Text = "Свежий кофе", Size = session.Document.Width / 13d, Color = (uint)original
            });
            window.SelectTool(Tool.Text);
            var swatch = VisibleControls<ColorSwatch>(window).First(control => Equals(ToolTip.GetTip(control), Locale.T("Text color")));
            ClickAt(window, swatch.TranslatePoint(new Point(10, 10), window)!.Value);
            var panel = PropertiesTest.Color(window);
            var hex = panel.GetVisualDescendants().OfType<PaintValueField>().Single(field => field.Name == "ColorHex");
            Assert.True(hex.Focus());
            hex.Text = "66DDBB";
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(selected, session.Composite().Pixels);
            Assert.True(Screenshots.Save(window, "text-live-color"));
            PropertiesTest.Press(panel, "Cancel");
            await Until(() => PropertiesTest.FindColor(window) == null);
            Assert.DoesNotContain(selected, session.Composite().Pixels);
            Assert.Contains(original, session.Composite().Pixels);
        }
        finally { Close(window, session); Locale.Language = previous; }
    }

    [AvaloniaFact]
    public void Gradient_layers_edit_live_and_survive_undo_reselection_and_project_round_trip()
    {
        var previous = Locale.Language;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1280, Height = 920 };
        var session = Photo(window);
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.cmps");
        try
        {
            var photo = session.ActiveLayer!;
            var original = photo.Pixels;
            var top = session.AddBlankLayer();
            session.SelectLayer(photo.Id);
            session.GradientRamp = GradientRamp.Presets["Sunset"];
            session.GradientOpacity = .48;
            window.SelectTool(Tool.Gradient);
            var from = new SKPoint(session.Document.Width * .22f, session.Document.Height * .12f);
            var to = new SKPoint(session.Document.Width * .77f, session.Document.Height * .78f);
            ClickAt(window, CanvasPoint(window, from));
            Assert.Same(photo, session.ActiveLayer);
            DragGradient(from, to);

            var gradient = session.ActiveLayer!;
            Assert.NotNull(gradient.PlacedGradient?.Endpoints);
            Assert.Single(VisibleControls<Control>(window), control => control.Name == "EditableGradientBadge");
            Assert.Same(original, photo.Pixels);
            Assert.Equal(new[] { photo.Id, gradient.Id, top.Id }, session.Document.Layers.TakeLast(3).Select(layer => layer.Id));
            Assert.False(session.HasPendingEdit);
            Assert.Empty(window.OwnedWindows);
            Assert.Null(PropertiesTest.Find(window));
            var editor = VisibleControls<GradientEditor>(window).Single();
            Assert.DoesNotContain(editor.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, Locale.T("Apply")));
            var remove = editor.GetVisualDescendants().OfType<Button>()
                .Where(button => Equals(ToolTip.GetTip(button), Locale.T("Remove gradient stop")) && button.IsEnabled).Last();
            var oldRow = Assert.IsType<Grid>(remove.Parent);
            var detachedSize = oldRow.Children.OfType<NumericUpDown>().First();
            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            detachedSize.Value = 12;
            Assert.Equal(new[] { 0d, .45 }, gradient.PlacedGradient!.Ramp.Colors.Select(stop => stop.Position));

            var hex = editor.GetVisualDescendants().OfType<PaintValueField>().First(field => field.Name == "GradientStopHex");
            Assert.True(hex.Focus());
            hex.Text = "005AA6";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0xFF005AA6u, gradient.PlacedGradient.Ramp.Colors[0].Color);
            Assert.True(Screenshots.Save(window, "gradient-live-properties"));
            var endpoints = gradient.PlacedGradient.Endpoints;
            DragGradient(to, new SKPoint(to.X, to.Y * .6f));
            Assert.NotEqual(endpoints, gradient.PlacedGradient!.Endpoints);
            session.Undo();
            Assert.Equal(endpoints, session.ActiveLayer!.PlacedGradient!.Endpoints);
            session.Redo();
            gradient = session.ActiveLayer!;
            window.SelectTool(Tool.Move);
            session.SelectLayer(photo.Id);
            Assert.Empty(VisibleControls<GradientEditor>(window));
            session.SelectLayer(gradient.Id);
            Dispatcher.UIThread.RunJobs();
            Assert.Single(VisibleControls<GradientEditor>(window));
            ProjectFile.Save(session.Document, path);
            var reopened = ProjectFile.Load(path);
            var restored = reopened.Find(gradient.Id)!;
            Assert.Equal(gradient.PlacedGradient, restored.PlacedGradient);
            Assert.Equal(gradient.Opacity, restored.Opacity);
            Assert.Equal(gradient.Pixels!.GetPixel(10, 10), restored.Pixels!.GetPixel(10, 10));
            var reopenedSession = new EditorSession(reopened);
            window.AddSession(reopenedSession);
            Dispatcher.UIThread.RunJobs();
            Assert.Single(VisibleControls<Control>(window), control => control.Name == "EditableGradientBadge");
            reopenedSession.RasterizeShape(restored);
            Assert.DoesNotContain(VisibleControls<Control>(window), control => control.Name == "EditableGradientBadge");
            reopenedSession.Undo();
            Assert.Single(VisibleControls<Control>(window), control => control.Name == "EditableGradientBadge");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            Close(window, session);
            Locale.Language = previous;
        }

        void DragGradient(SKPoint start, SKPoint end)
        {
            var press = CanvasPoint(window, start);
            var release = CanvasPoint(window, end);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(release, RawInputModifiers.LeftMouseButton);
            window.MouseUp(release, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static IEnumerable<T> VisibleControls<T>(MainWindow window) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Where(control => control.IsEffectivelyVisible);

    private static Point CanvasPoint(MainWindow window, SKPoint point) =>
        window.Canvas.TranslatePoint(window.Canvas.ToScreen(point), window)!.Value;

    private static void ClickAt(MainWindow window, Point point)
    {
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static EditorSession Photo(MainWindow window, int width = 0)
    {
        using var photo = Assert.IsType<SKBitmap>(SKBitmap.Decode(Path.Combine(Screenshots.Root, "docs/design/auto-layout-library/assets/coffee.jpg")));
        using var scaled = width == 0 ? null : photo.Resize(new SKImageInfo(width, 224), new SKSamplingOptions(SKFilterMode.Linear));
        var bitmap = (scaled ?? photo).Copy();
        var session = EditorSession.NewCanvas(bitmap.Width, bitmap.Height);
        session.AddImageLayer(Locale.T("Photo"), bitmap, fit: false);
        window.Show();
        window.AddSession(session);
        Dispatcher.UIThread.RunJobs();
        return session;
    }

    private static void Close(MainWindow window, EditorSession session)
    {
        session.MarkSaved("properties-review.cmps", session.History.CurrentId);
        window.Close();
    }

    private static void Click(MainWindow window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == name)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static Task Invoke(MainWindow window, string name, params object?[] args) =>
        (Task)typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args)!;

    private static async Task Until(Func<bool> predicate)
    {
        for (var i = 0; i < 1200 && !predicate(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.True(predicate());
    }
}
