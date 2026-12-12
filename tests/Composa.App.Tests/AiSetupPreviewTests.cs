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
            if (full || name is "04-models" or "09-tools" or "14-library" or "19-api")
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
            Find<CheckBox>("NMKD").IsChecked = true;
            Find<CheckBox>("BiRefNet").IsChecked = true;
            Click("Next");
            Shot("08-local");
            Find<CheckBox>("Light").IsChecked = true;
            Pump();
            Assert.True(Find<CheckBox>("Fog").IsChecked);
            Assert.False(Find<CheckBox>("Fog").IsEnabled);
            Shot("09-tools");
            Find<CheckBox>("Light").IsChecked = false;
            Assert.False(Find<CheckBox>("Fog").IsChecked);
            Find<CheckBox>("Fog").IsChecked = true;
            Find<CheckBox>("Light").IsChecked = true;
            Find<CheckBox>("Light").IsChecked = false;
            Assert.True(Find<CheckBox>("Fog").IsChecked);
            Find<CheckBox>("Light").IsChecked = true;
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
            Find<CheckBox>("Select_ideogram-4.6-dev").IsChecked = true;
            Assert.False(Find<Button>("Tab_API").IsEnabled);
            Click("Tab_Composa");
            Shot("15-built-in");
            pages.SelectedIndex = AiDialogs.GenerationsPageIndex;
            Shot("16-generations");
            pages.SelectedIndex = 7;
            Shot("17-performance");
            pages.SelectedIndex = 0;
            Click("Connect_API");
            Shot("18-settings-api");
            Click("ClosePreview");
            view = wizard;
            for (var i = 0; i < 5; i++) Click("Back");
            Click("Start_api");
            Click("AddById");
            Shot("19-api");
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
            Click("Next");
            Shot("22-no-ai");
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
