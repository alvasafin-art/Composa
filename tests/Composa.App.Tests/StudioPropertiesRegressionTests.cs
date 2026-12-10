using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.AI;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class StudioPropertiesRegressionTests
{
    [AvaloniaFact]
    public async Task Every_filter_and_effect_places_its_actions_after_its_properties()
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
            var actions = panel.GetVisualDescendants().OfType<StackPanel>().Single(row => row.Name == "PropertiesEditorActions");
            var rows = Assert.IsType<StackPanel>(actions.Parent);
            Assert.Same(actions, rows.Children[^1]);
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
                await Check("NewEffect", kind);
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
            var footer = panel.GetVisualDescendants().OfType<StackPanel>().Single(row => row.Name == "PropertiesEditorActions");
            var rows = Assert.IsType<StackPanel>(footer.Parent);
            Assert.InRange(footer.Bounds.Top - rows.Children[0].Bounds.Bottom, 0, 12);
            var reset = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "AdjustmentReset");
            Assert.Contains(reset.GetVisualAncestors().OfType<Grid>(), grid => grid.Name == "DockTabStrip");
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
            var panel = PropertiesTest.Open(window);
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
            panel = PropertiesTest.Open(window);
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
            await Until(() => PropertiesTest.Find(window) == null);
            var sources = Sources();
            Assert.Equal(secondColor.ToAvalonia(), SourceColor(sources));
            Assert.True(Screenshots.Save(window, "scene-light-source-color"));
            sources.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(firstColor, SourceColor(Assert.IsType<ComboBoxItem>(sources.ContainerFromIndex(0))));
            Assert.Equal(secondColor.ToAvalonia(), SourceColor(Assert.IsType<ComboBoxItem>(sources.ContainerFromIndex(1))));
            Assert.True(Screenshots.Save(window, "scene-light-source-list"));
            sources.IsDropDownOpen = false;
            Click(window, "DepthCancelProperties");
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
            var header = Assert.IsType<DockGroup>(section.Frame).Header;
            await Until(() => header.GetVisualDescendants().OfType<StackPanel>()
                .Any(row => row.Name == "AiCreditEstimate" && row.IsEffectivelyVisible));
            var controls = section.Content.GetVisualDescendants().ToArray();
            var badge = header.GetVisualDescendants().OfType<StackPanel>().Single(row => row.Name == "AiCreditEstimate");
            Assert.Equal("≈15526 RUB", badge.Children.OfType<TextBlock>().Single().Text);
            Assert.Contains("15525", Assert.IsType<string>(ToolTip.GetTip(badge)));
            Assert.True(badge.Children[0].IsEffectivelyVisible);
            var model = controls.OfType<ComboBox>().Single(combo => combo.Name == "AiModelPicker");
            var run = controls.OfType<Button>().Single(button => button.Name == "AiRun");
            window.UpdateLayout();
            Assert.Equal(Palette.Capsule, model.CornerRadius);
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

    private static EditorSession Photo(MainWindow window, int width = 0)
    {
        using var photo = SKBitmap.Decode(Path.Combine(Screenshots.Folder, "../../docs/design/auto-layout-library/assets/coffee.jpg"));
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
