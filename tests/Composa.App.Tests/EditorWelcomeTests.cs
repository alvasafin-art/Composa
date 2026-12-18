using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Rendering;

namespace Composa.App.Tests;

public sealed class EditorWelcomeTests
{
    [AvaloniaFact]
    public void Returning_profiles_and_workspaces_cannot_restore_the_old_AI_panel()
    {
        var defaults = Settings.FromJson("""{"EditorWelcomeSeen":true,"AiToolbar":false,"Theme":1}""");
        Assert.Equal(EditorTheme.Classic, defaults.Theme);
        Assert.True(defaults.AiToolbar);
        Assert.True(defaults.Dock["Layers"].Left);
        Assert.False(defaults.Dock["Properties"].Left);
        Assert.Equal("Bottom", defaults.ToolsPosition);
        var old = Settings.FromJson("""
            {"Theme":2,"AiToolbar":false,"AiFloatingCollapsed":true,"ToolsPosition":"Right",
             "Dock":{"AI Generation":{"Visible":true,"IconOnly":true},"Layers":{"Left":false,"Height":373}}}
            """);
        Assert.Equal(EditorTheme.LightNeutral, old.Theme);
        Assert.True(old.AiToolbar);
        Assert.False(old.Dock["AI Generation"].Visible);
        Assert.Equal(373, old.Dock["Layers"].Height);
        Assert.Equal("Right", old.ToolsPosition);
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            var legacy = MainWindow.BuiltinLayout(EditorLayoutPreset.Modern, sideAi: true);
            window.ApplyWorkspace(legacy);
            Pump();
            Assert.True(legacy.Panels["AI Generation"].Visible);
            Assert.False(window.Settings.Dock["AI Generation"].Visible);
            Assert.Equal(AiPanelPlacement.Toolbar, window.ReadEditorSetup().AiPanel);
            Assert.DoesNotContain(window.GetLogicalDescendants().OfType<MenuItem>(),
                item => Equals(item.Header, Locale.T("AI Generation")));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Accent_options_preview_the_combined_toolbar()
    {
        var app = (App)Avalonia.Application.Current!;
        var original = (Locale.Language, app.CurrentTheme, app.CurrentAccent);
        var owner = new Window();
        owner.Show();
        try
        {
            Locale.Language = "en";
            foreach (var theme in EditorSetup.Themes)
            {
                app.ApplyTheme(theme, "neutral");
                var dialog = new EditorWelcomeWindow(owner, new(theme, "en", EditorWelcomeWindow.ToolPlacement.Bottom));
                dialog.Show();
                foreach (var key in new[] { "neutral", "blue", "mint", "lilac", "terracotta" })
                {
                    Press(dialog, "Accent_" + key);
                    Assert.Equal(key, app.CurrentAccent);
                    Assert.True(Screenshots.Save(dialog, $"welcome-{theme}-{key}"));
                }
                dialog.Close();
            }
        }
        finally
        {
            Locale.Language = original.Language;
            app.ApplyTheme(original.CurrentTheme, original.CurrentAccent);
            owner.Close();
        }
    }

    [AvaloniaFact]
    public async Task Welcome_back_retains_choices_and_setup_is_remembered_for_the_profile()
    {
        var app = Assert.IsType<App>(Application.Current);
        var language = Locale.Language;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            var show = window.ShowEditorWelcome();
            Pump();
            var dialog = Assert.Single(window.OwnedWindows.OfType<EditorWelcomeWindow>());
            var preview = dialog.GetVisualDescendants().OfType<Image>().Single(image => image.Name == "WelcomePreview");
            var originalPreview = preview.Source;
            Assert.Equal(2, Options(dialog).Length);
            Assert.Contains(Options(dialog), option => Equals(option.Tag, EditorWelcomeWindow.ToolPlacement.Bottom) && option.IsChecked == true);
            Assert.True(Screenshots.Save(dialog, "studio-settings-welcome-bottom-ru"));
            Choose(dialog, EditorWelcomeWindow.ToolPlacement.Side);
            Assert.NotSame(originalPreview, preview.Source);
            var themes = dialog.GetVisualDescendants().OfType<RadioButton>().Where(b => b.Tag is EditorTheme).ToArray();
            Assert.Equal(2, themes.Length);
            themes.Single(b => Equals(b.Tag, EditorTheme.LightNeutral)).IsChecked = true;
            Assert.True(Screenshots.Save(dialog, "studio-settings-02-welcome-ru"));

            foreach (var name in new[] { "WelcomeSkip", "WelcomeNext" })
                Assert.True(dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name).Bounds.Height >= 32);
            Press(dialog, "WelcomeNext");
            Pump();
            var connections = Assert.Single(window.OwnedWindows.OfType<StudioSettingsWindow>());
            Assert.True(Screenshots.Save(connections, "studio-settings-03-first-run-ru"));
            Assert.DoesNotContain(connections.GetVisualDescendants().OfType<Button>(), b => b.Name == "Quick");
            Press(connections, "Start_comfy");
            Assert.Equal(AiSetupWizard.CanInstall, connections.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "Tab_install"));
            Press(connections, "Back");
            Press(connections, "Start_none");
            Press(connections, "Next");
            Assert.Contains(connections.GetVisualDescendants().OfType<Button>(), b => b.Name == "Finish");
            Press(connections, "Back");
            Press(connections, "Back");
            Press(connections, "Back");
            dialog = Assert.Single(window.OwnedWindows.OfType<EditorWelcomeWindow>());
            Assert.Contains(Options(dialog), option => Equals(option.Tag, EditorWelcomeWindow.ToolPlacement.Side) && option.IsChecked == true);
            Press(dialog, "WelcomeNext");
            Assert.Single(window.OwnedWindows.OfType<StudioSettingsWindow>()).Close(false);
            await show.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(new EditorSetup(EditorTheme.LightNeutral, EditorLayoutPreset.Modern, AiPanelPlacement.Toolbar), window.ReadEditorSetup());
            var dock = window.GetVisualDescendants().OfType<SideDock>().Single();
            var layers = dock.Section("Layers").State;
            Assert.True(layers.Left);
            Assert.NotNull(layers.TabGroup);
            Assert.Equal(layers.TabGroup, dock.Section("Resources").State.TabGroup);
            Assert.False(dock.Section("Properties").State.Left);
            Assert.False(dock.Section("AI Generation").State.Visible);
            Assert.True(window.Settings.AiToolbar);
            Assert.Equal("Left", window.Settings.ToolsPosition);
            var saved = Settings.FromJson(JsonSerializer.Serialize(window.Settings));
            Assert.True(saved.EditorWelcomeSeen);
            Assert.True(saved.AiToolbar);
            Assert.Equal(EditorTheme.LightNeutral, saved.Theme);
            Assert.Equal("Left", saved.ToolsPosition);
            Assert.Equal(layers, saved.Dock["Layers"]);

            await window.ShowEditorWelcome().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(window.OwnedWindows);
            Assert.Equal(IconStyle.Outline, window.Settings.IconStyle);
            Assert.Equal(EditorLayoutPreset.Modern, window.ReadEditorSetup().Layout);
        }
        finally
        {
            Locale.Language = language;
            app.ApplyTheme(EditorTheme.Classic);
            window.Close();
        }
    }

    [Theory]
    [InlineData("""{"SeenWelcomeVersions":["17.7.0-preview.4"]}""", true)]
    [InlineData("""{"SeenWelcomeVersions":[]}""", false)]
    [InlineData("""{"SeenWelcomeVersions":null}""", false)]
    [InlineData("""{"SeenWelcomeVersions":["", " "]}""", false)]
    [InlineData("""{"EditorWelcomeSeen":true}""", true)]
    [InlineData("{}", false)]
    public void Welcome_seen_migrates_from_any_previous_build(string json, bool seen)
    {
        var settings = Settings.FromJson(json);
        Assert.Equal(seen, settings.EditorWelcomeSeen);
        Assert.Equal(seen, Settings.FromJson(JsonSerializer.Serialize(settings)).EditorWelcomeSeen);
    }

    [AvaloniaFact]
    public async Task Editor_preferences_keep_AI_in_tools_and_preserve_explicit_gpu_choices()
    {
        var defaults = Settings.FromJson("{}");
        Assert.Equal(GpuAcceleration.CanEnable, defaults.UseEditorGpu);
        Assert.Equal(GpuAcceleration.CanEnable, defaults.UseRasterFilterGpu);
        Assert.True(defaults.UseSelectionGpu);
        var disabled = Settings.FromJson("""{"UseEditorGpu":false,"UseRasterFilterGpu":false}""");
        Assert.False(disabled.UseEditorGpu);
        Assert.False(disabled.UseRasterFilterGpu);

        var window = new MainWindow { Width = 1280, Height = 820 };
        window.Show();
        try
        {
            var pending = AiDialogs.SettingsDialog(window, window.Settings, window.AiTasks, page: 3);
            Pump();
            if (pending.IsFaulted) await pending;
            var dialog = Assert.Single(window.OwnedWindows);
            var pickers = dialog.GetVisualDescendants().OfType<ComboBox>().ToArray();
            ComboBox Picker(string name) => pickers.Single(box => box.Name == name);
            double Left(string name) => Picker(name).TranslatePoint(default, dialog)!.Value.X;
            Assert.Equal(Left("EditorLanguagePicker"), Left("EditorLayoutPicker"), 1);
            Assert.DoesNotContain(pickers, box => box.Name == "EditorAiPanelPicker");
            Assert.True(Left("EditorIconStylePicker") > Left("EditorThemePicker"));
            Assert.Equal((int)IconStyle.Outline, Picker("EditorIconStylePicker").SelectedIndex);
            Assert.True(Screenshots.Save(dialog, "editor-icon-style-settings"));
            Picker("EditorIconStylePicker").SelectedIndex = (int)IconStyle.Filled;
            pickers.Single(box => box.Name == "EditorLayoutPicker").SelectedIndex = (int)EditorLayoutPreset.Modern;
            dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, Locale.T("Save settings")))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(EditorLayoutPreset.Modern, window.ReadEditorSetup().Layout);
            Assert.Equal(IconStyle.Filled, Settings.FromJson(JsonSerializer.Serialize(window.Settings)).IconStyle);
            Assert.Equal(AiPanelPlacement.Toolbar, window.ReadEditorSetup().AiPanel);
            Assert.False(window.Settings.Dock["AI Generation"].Visible);
            Assert.Equal(window.Settings.Dock["Layers"].TabGroup, window.Settings.Dock["Resources"].TabGroup);
        }
        finally
        {
            (Application.Current as App)?.ApplyIconStyle(IconStyle.Outline);
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Both_icon_packs_render_and_switch_on_attached_controls()
    {
        var app = (App)Application.Current!;
        var assets = Avalonia.Platform.AssetLoader.GetAssets(new Uri("avares://composa/Assets/Icons/outline/"), null)
            .Select(uri => Path.GetFileNameWithoutExtension(uri.AbsolutePath)).ToArray();
        var filledAssets = Avalonia.Platform.AssetLoader.GetAssets(new Uri("avares://composa/Assets/Icons/filled/"), null)
            .Select(uri => Path.GetFileNameWithoutExtension(uri.AbsolutePath));
        Assert.Equal(assets.Order(), filledAssets.Order());
        Assert.Contains("models", assets);
        Assert.Contains("vector-bend", assets);
        Assert.Contains("vector-cut", assets);
        var icons = assets.Select(name => (Viewbox)Icons.Create(Icons.Packed(name))).ToArray();
        var window = new Window { Content = new WrapPanel(), Width = 360, Height = 240 };
        ((WrapPanel)window.Content).Children.AddRange(icons);
        window.Show();
        try
        {
            var brush = Assert.IsAssignableFrom<Panel>(icons[Array.IndexOf(assets, "brush")].Child);
            var outline = Assert.IsType<Avalonia.Controls.Shapes.Path>(Assert.Single(brush.Children));
            Assert.True(outline.StrokeThickness > 0);
            app.ApplyIconStyle(IconStyle.Filled);
            Pump();
            var filled = Assert.IsType<Avalonia.Controls.Shapes.Path>(Assert.Single(brush.Children));
            Assert.NotNull(filled.Fill);
            Assert.NotSame(outline.Data, filled.Data);
            Assert.All(icons, icon => Assert.NotEmpty(Assert.IsAssignableFrom<Panel>(icon.Child).Children));
        }
        finally { app.ApplyIconStyle(IconStyle.Outline); window.Close(); }
    }

    [AvaloniaFact]
    public async Task Performance_preferences_show_devices_and_keep_the_master_switch_in_sync()
    {
        var window = new MainWindow { Width = 1280, Height = 820 };
        var defaults = Settings.FromJson("{}");
        window.Show();
        try
        {
            var pending = AiDialogs.SettingsDialog(window, defaults, window.AiTasks, page: 7);
            Pump();
            if (pending.IsFaulted) await pending;
            var dialog = Assert.Single(window.OwnedWindows);
            var elements = dialog.GetVisualDescendants().ToArray();
            var master = elements.OfType<ToggleSwitch>().Single(control => control.Name == "UseHardwareAcceleration");
            var engines = elements.OfType<ComboBox>().Where(control =>
                control.Name is "OnnxGeometryBackend" or "MoGe3Backend" or "MarigoldBackend").ToArray();
            Assert.Equal(3, engines.Length);
            Assert.All(engines, engine =>
            {
                Assert.NotNull(engine.SelectedItem);
                Assert.Contains(Locale.T("CPU"), engine.Items.Cast<string>());
                Assert.DoesNotContain(Locale.T("Auto"), engine.Items.Cast<string>());
            });
            var options = elements.OfType<CheckBox>().Where(control => control.Name is "UseEditorGpu" or "UseRasterFilterGpu" or "UseSelectionGpu").ToArray();
            Assert.Equal(3, options.Length);
            var supported = options.Where(control => control.IsEnabled).ToArray();
            Assert.Equal(supported.Length != 0, master.IsChecked);
            Assert.All(supported, option => Assert.True(option.IsChecked));

            var devices = elements.OfType<TextBlock>().Where(control => control.Name is "CanvasPreviewDevice" or "CanvasCompositeDevice"
                or "BrushCoverageDevice" or "BrushBlendingDevice" or "LayerBlurDevice" or "LayerStrokeDevice" or "Rgb16BlurDevice"
                or "SelectionModelDevice" or "MattingModelDevice").ToArray();
            Assert.Equal(9, devices.Length);
            Assert.All(devices, device => Assert.False(string.IsNullOrWhiteSpace(device.Text)));

            if (supported.Length > 0)
            {
                master.IsChecked = false;
                Assert.All(supported, option => Assert.False(option.IsChecked));
                if (supported.Any(option => option.Name == "UseSelectionGpu"))
                    Assert.All(engines, engine =>
                    {
                        Assert.Equal(Locale.T("CPU"), engine.SelectedItem);
                        Assert.False(engine.IsEnabled);
                    });
                supported[0].IsChecked = true;
                Assert.True(master.IsChecked);
                Assert.All(supported.Skip(1), option => Assert.False(option.IsChecked));
                supported[0].IsChecked = false;
                Assert.False(master.IsChecked);
            }
            dialog.Close();
            Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(GpuAcceleration.CanEnable, defaults.UseEditorGpu);
            Assert.Equal(GpuAcceleration.CanEnable, defaults.UseRasterFilterGpu);
            Assert.True(defaults.UseSelectionGpu);
        }
        finally { window.Close(); }
    }

    private static RadioButton[] Options(Window dialog) => dialog.GetVisualDescendants().OfType<RadioButton>().Where(b => b.Tag is EditorWelcomeWindow.ToolPlacement).ToArray();
    private static void Choose(Window dialog, object choice) => Options(dialog).Single(radio => Equals(radio.Tag, choice)).IsChecked = true;
    private static void Press(Window dialog, string name)
    {
        dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Name == name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }
    [AvaloniaFact]
    public async Task Reopen_initial_setup_from_editor_settings_after_welcome()
    {
        var language = Locale.Language;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1280, Height = 850 };
        window.Show();
        try
        {
            var settings = new Settings { EditorWelcomeSeen = true };
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var pending = AiDialogs.SettingsDialog(window, settings, window.AiTasks, page: 6);
                Pump();
                var dialog = Assert.Single(window.OwnedWindows);
                var restart = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => b.Name == "RunInitialSetup");
                Assert.True(restart.IsEffectivelyVisible);
                if (attempt == 0) Assert.True(Screenshots.Save(dialog, "studio-settings-restart"));
                restart.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for (var i = 0; i < 20 && !window.OwnedWindows.Any(); i++) { await Task.Delay(10); Pump(); }
                Pump();
                var wizard = Assert.Single(window.OwnedWindows);
                Assert.NotSame(dialog, wizard);
                Assert.Equal(4, wizard.GetVisualDescendants().OfType<Button>().Count(b => b.Name?.StartsWith("Start_") == true));
                Assert.DoesNotContain(wizard.GetVisualDescendants().OfType<Button>(), b => b.Name == "Skip");
                if (attempt == 0) Assert.True(Screenshots.Save(wizard, "studio-settings-reopened-setup"));
                wizard.Close(false);
                Assert.True(await pending);
                Assert.True(settings.EditorWelcomeSeen);
            }
        }
        finally { window.Close(); Locale.Language = language; }
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
}
