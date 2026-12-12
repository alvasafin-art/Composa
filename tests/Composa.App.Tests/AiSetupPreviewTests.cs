#if DEBUG
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Dialogs;

namespace Composa.App.Tests;

public sealed class AiSetupPreviewTests
{
    [AvaloniaFact]
    public void Native_setup_and_settings()
    {
        var app = Assert.IsType<App>(Application.Current);
        var language = Locale.Language;
        var theme = app.CurrentTheme;
        try
        {
            foreach (var variant in Enum.GetValues<EditorTheme>())
            foreach (var lang in new[] { "ru", "en" })
            {
                Locale.Language = lang;
                app.ApplyTheme(variant);
                Run(variant == EditorTheme.Classic && lang == "ru", lang + "-" + variant);
            }
        }
        finally
        {
            Locale.Language = language;
            app.ApplyTheme(theme);
        }
    }

    private static void Run(bool full, string variant)
    {
        var wizard = new AiSetupPreview().CreateWindow();
        if (!full) { wizard.Width = 820; wizard.Height = 650; }
        wizard.Show();
        Window view = wizard;
        void Pump() => Dispatcher.UIThread.RunJobs();
        T Find<T>(string name) where T : Control =>
            Assert.Single(view.GetVisualDescendants().OfType<T>(), c => c.Name == name);
        void Click(string id)
        {
            Pump();
            Find<Button>(id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }
        void Shot(string name)
        {
            Pump();
            if (full || name is "01-start" or "02-address" or "04-models" or "09-tools" or "14-library" or "19-api")
                Assert.True(Screenshots.Save(view, "native-" + (full ? "" : variant + "-") + name));
        }
        try
        {
            Shot("01-start");
            Click("Start_comfy");
            Shot("02-address");
            Click("Tab_install");
            Shot("03-install");
            Click("Next");
            Shot("04-models");
            Click("Help_flux3-image-klein");
            Shot("05-help");
            var scroll = wizard.GetVisualDescendants().OfType<ScrollViewer>().First();
            scroll.ScrollToEnd();
            Shot("24-more-models");
            scroll.ScrollToHome();
            Click("Tab_paid");
            Shot("06-paid");
            Click("Next");
            Shot("07-upscale");
            Find<ToggleButton>("NMKD").IsChecked = true;
            Find<ToggleButton>("BiRefNet").IsChecked = true;
            Click("Next");
            Shot("08-local");
            Find<ToggleButton>("Light").IsChecked = true;
            Pump();
            Assert.True(Find<ToggleButton>("Fog").IsChecked);
            Assert.False(Find<ToggleButton>("Fog").IsEnabled);
            Shot("09-tools");
            Find<ToggleButton>("Light").IsChecked = false;
            Assert.False(Find<ToggleButton>("Fog").IsChecked);
            Find<ToggleButton>("Fog").IsChecked = true;
            Find<ToggleButton>("Light").IsChecked = true;
            Find<ToggleButton>("Light").IsChecked = false;
            Assert.True(Find<ToggleButton>("Fog").IsChecked);
            Find<ToggleButton>("Light").IsChecked = true;
            Click("Next");
            Shot("10-review");
            Click("Settings");
            view = Assert.Single(wizard.OwnedWindows);
            view.Width = full ? 1090 : 820;
            view.Height = full ? 800 : 650;
            Pump();
            var pages = Assert.Single(view.GetVisualDescendants().OfType<StudioSettingsPages>());
            Shot("11-operations");
            Click("Advanced");
            Shot("12-advanced");
            pages.SelectedIndex = 0;
            Shot("13-connections");
            pages.SelectedIndex = 1;
            Shot("14-library");
            Click("Details_flux3-image-klein");
            Shot("23-model-details");
            Click("Files_flux3-image-klein");
            var file = view.GetVisualDescendants().OfType<ComboBox>().First(box => box.Name?.StartsWith("File_") == true);
            Assert.True(file.IsEnabled);
            file.SelectedIndex = 1;
            Click("Region_Overlay");
            Shot("25-files");
            pages.SelectedIndex = 1;
            Click("Files_flux3-image-klein");
            Assert.Equal(1, Find<ComboBox>(file.Name!).SelectedIndex);
            Assert.Equal(Palette.Selected, Find<Button>("Region_Overlay").Background);
            Click("Region_Coordinates");
            Shot("26-coordinates");
            pages.SelectedIndex = 1;
            Pump();
            Find<ToggleButton>("Select_ideogram-4.6-dev").IsChecked = true;
            Assert.False(Find<Button>("Tab_API").IsEnabled);
            Click("Tab_Composa");
            var light = Find<ComboBox>("BuiltIn_Light");
            Assert.Equal(3, light.ItemCount);
            light.SelectedIndex = 1;
            Pump();
            Find<ComboBox>("BuiltIn_Geometry").SelectedIndex = 2;
            Pump();
            Assert.True(Find<ToggleButton>("Geometry").IsChecked);
            Assert.False(Find<ToggleButton>("Fog").IsEnabled);
            Shot("15-built-in");
            pages.SelectedIndex = 6;
            Click("PromptSettings");
            Assert.Equal(2, pages.SelectedIndex);
            Find<ComboBox>("TextEnhancerRoute");
            Shot("27-enhancer");
            pages.SelectedIndex = 0;
            Click("Connect_CLI");
            Assert.Equal(11, pages.SelectedIndex);
            Shot("28-cli");
            Find<ComboBox>("PreviewCliLocation").SelectedIndex = 1;
            Shot("33-cli-server");
            Find<ComboBox>("PreviewCliLocation").SelectedIndex = 0;
            pages.SelectedIndex = 1;
            Pump();
            Assert.Equal(1, Find<ComboBox>("BuiltIn_Light").SelectedIndex);
            Assert.Equal(2, Find<ComboBox>("BuiltIn_Geometry").SelectedIndex);
            Click("Tab_CLI");
            Shot("29-cli-library");
            pages.SelectedIndex = AiDialogs.GenerationsPageIndex;
            Shot("16-generations");
            pages.SelectedIndex = 7;
            Shot("17-performance");
            pages.SelectedIndex = 0;
            Click("Connect_API");
            Shot("18-settings-api");
            Click("Apply_API");
            pages.SelectedIndex = 1;
            Click("Tab_API");
            Shot("30-api-library");
            Click("ApiRegions_0");
            Click("Region_Coordinates");
            Shot("34-api-regions");
            pages.SelectedIndex = 1;
            Click("ApiAdd");
            Assert.Equal(0, pages.SelectedIndex);
            Assert.True(Find<TextBox>("ApiAlias").IsEffectivelyVisible);
            Click("AddModel");
            Click("EditApi_1");
            Find<TextBox>("ApiAlias").Text = "Studio 4×";
            Find<TextBox>("ApiId").Text = "studio/detail-4x";
            Find<ComboBox>("ApiRole").SelectedIndex = 2;
            Shot("31-edit-api");
            Click("AddModel");
            Click("Apply_API");
            Assert.Equal(1, pages.SelectedIndex);
            Pump();
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Studio 4×");
            Shot("32-updated-api");
            Click("ClosePreview");
            view = wizard;
            for (var i = 0; i < 5; i++) Click("Back");
            Click("Start_api");
            Shot("35-api-start");
            Click("AddById");
            Shot("19-api");
            Find<TextBox>("ApiId").Text = "studio/image-v2";
            Click("AddModel");
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("studio/image-v2") == true);
            Click("Back");
            Click("Start_cli");
            Shot("20-codex");
            Click("Back");
            Click("Start_comfy");
            Click("Tab_cloud");
            Shot("21-cloud");
            Click("Back");
            Click("Skip");
            Shot("22-no-ai");
            Click("Edit_local");
            Click("Next");
            Click("Settings");
            view = Assert.Single(wizard.OwnedWindows);
            Pump();
            var localPages = Assert.Single(view.GetVisualDescendants().OfType<StudioSettingsPages>());
            localPages.SelectedIndex = 1;
            Pump();
            Assert.False(Find<Button>("Tab_ComfyUI").IsEnabled);
            Click("ClosePreview");
        }
        finally { wizard.Close(); }
    }
}
#endif
