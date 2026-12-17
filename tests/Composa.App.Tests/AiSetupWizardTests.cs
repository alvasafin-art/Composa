using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.AI;
using Composa.App.AI;
using Composa.App.Dialogs;

namespace Composa.App.Tests;

public class AiSetupWizardTests
{
    private static AiSetupWizard Wizard(Settings settings) =>
        new(settings, new AiTaskService(() => settings.ComfyServerUrl, Path.Combine(AppContext.BaseDirectory, "ai", "engines")), null);

    private static T Find<T>(Window window, string id) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => c.Name == id);

    private static void Press(Window window, string id)
    {
        Find<Button>(window, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    [AvaloniaTheory]
    [InlineData("ru", EditorTheme.LightNeutral)]
    [InlineData("ru", EditorTheme.DarkNeutral)]
    [InlineData("en", EditorTheme.Classic)]
    public async Task Narrow_settings_keep_categories_aligned_and_disabled_models_in_place(string language, EditorTheme theme)
    {
        var app = Assert.IsType<App>(Avalonia.Application.Current);
        var previousTheme = app.CurrentTheme;
        var previousLanguage = Locale.Language;
        var owner = new Window();
        owner.Show();
        var settings = new Settings();
        var engine = new AiTaskService(() => settings.ComfyServerUrl, Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        try
        {
            Locale.Language = language;
            app.ApplyTheme(theme);
            var pending = AiDialogs.SettingsDialog(owner, settings, engine, page: 1);
            var dialog = Assert.Single(owner.OwnedWindows);
            dialog.Width = 820;
            dialog.Height = 640;
            Dispatcher.UIThread.RunJobs();
            Press(dialog, "Details_ideogram-4.6-dev");
            var category = Find<Button>(dialog, "ModelCategory0");
            var title = Find<Button>(dialog, "Files_ideogram-4.6-dev");
            var card = title.GetVisualAncestors().OfType<Border>().First(b => b.Child is StackPanel);
            Assert.Equal(category.TranslatePoint(default, dialog)!.Value.Y, card.TranslatePoint(default, dialog)!.Value.Y, 1);
            var toggle = card.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Name == "ShowImageModel");
            Assert.True(toggle.TranslatePoint(default, dialog)!.Value.X + toggle.Bounds.Width < dialog.Width);
            toggle.IsChecked = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(Find<Button>(dialog, "Files_ideogram-4.6-dev").GetVisualAncestors().OfType<Border>()
                .First(b => b.Child is StackPanel).GetVisualDescendants().OfType<CheckBox>().Single(c => c.Name == "ShowImageModel").IsChecked);
            Assert.True(Screenshots.Save(dialog, "studio-narrow-models-" + theme));
            Assert.Single(dialog.GetVisualDescendants().OfType<StudioSettingsPages>()).SelectedIndex = 6;
            Dispatcher.UIThread.RunJobs();
            Press(dialog, "Advanced");
            Assert.True(Screenshots.Save(dialog, "studio-narrow-operations-" + theme));
            Assert.Single(dialog.GetVisualDescendants().OfType<StudioSettingsPages>()).SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            Press(dialog, "Tab_Composa");
            var weightTerms = Find<StackPanel>(dialog, "MoGeWeightTerms");
            var copy = Assert.Single(weightTerms.Children.OfType<TextBlock>()).Text!;
            Assert.Contains("CC BY-NC-SA 4.0", copy);
            Assert.Contains(language == "ru" ? "для некоммерческого использования" : "for non-commercial use", copy);
            Assert.Equal(2, weightTerms.GetVisualDescendants().OfType<Button>().Count());
            weightTerms.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            Assert.True(weightTerms.IsVisible);
            Assert.True(weightTerms.Bounds.Width > 0);
            Assert.InRange(weightTerms.TranslatePoint(default, dialog)!.Value.X + weightTerms.Bounds.Width, 0, dialog.Width);
            Assert.True(Screenshots.Save(dialog, "studio-narrow-moge-terms-" + theme));
            Find<ToggleButton>(dialog, "LocalObjectSelection").IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            var vitMatteTerms = Find<StackPanel>(dialog, "VitMatteWeightTerms");
            Assert.Contains(language == "ru" ? "только для некоммерческого использования" : "for non-commercial use only",
                Assert.Single(vitMatteTerms.Children.OfType<TextBlock>()).Text!);
            var adobe = Assert.Single(vitMatteTerms.Children.OfType<Button>());
            Assert.Contains("adobe-research/Deep_Image_Matting_Dataset", ToolTip.GetTip(adobe)?.ToString());
            vitMatteTerms.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vitMatteTerms.IsEffectivelyVisible);
            Assert.InRange(vitMatteTerms.TranslatePoint(default, dialog)!.Value.X + vitMatteTerms.Bounds.Width, 0, dialog.Width);
            Assert.True(Screenshots.Save(dialog, "studio-narrow-vitmatte-terms-" + theme));
            dialog.Close(true);
            Assert.True(await pending);
            Assert.Single(settings.HiddenImageModels);
        }
        finally { owner.Close(); Locale.Language = previousLanguage; app.ApplyTheme(previousTheme); }
    }

    [AvaloniaFact]
    public async Task Reopening_api_retains_catalog_roles_and_keeps_credentials_out_of_fields()
    {
        var settings = new Settings { ImageGenerationApiUrl = "https://example.org/v1", ImageApiDisplayName = "Studio" };
        var scope = DirectImageGenerator.From(settings).Api.CredentialEndpoint.AbsoluteUri;
        settings.ImageApiCatalogs[scope] = new() { ["art"] = "Art", ["detail"] = "Detail" };
        settings.ImageApiUpscalers[scope] = ["detail"];
        var owner = new Window();
        owner.Show();
        try
        {
            var dialog = Wizard(settings).CreateWindow(owner);
            var result = dialog.Ask(owner);
            Dispatcher.UIThread.RunJobs();
            Press(dialog, "Start_api");
            Assert.Equal("Studio", Find<TextBox>(dialog, "ImageServiceName").Text);
            Assert.True(string.IsNullOrEmpty(Find<TextBox>(dialog, "ImageServiceKey").Text));
            Find<TextBox>(dialog, "ImageServiceKey").Text = "test-secret";
            Dispatcher.UIThread.RunJobs();
            Press(dialog, "Next");
            Press(dialog, "Next");
            Press(dialog, "Finish");
            Assert.True(await result.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(2, settings.ImageApiCatalogs[scope].Count);
            Assert.Contains("detail", settings.ImageApiUpscalers[scope]);
            Assert.Equal("detail", settings.ImageOperationApiModels[AiTaskKind.Upscale]);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task Api_is_blank_until_configured_and_only_applied_after_review()
    {
        Assert.False(Settings.Persist);
        var settings = new Settings();
        var owner = new Window();
        owner.Show();
        try
        {
            var dialog = Wizard(settings).CreateWindow(owner);
            var result = dialog.Ask(owner);
            Dispatcher.UIThread.RunJobs();
            Press(dialog, "Start_api");
            Assert.True(string.IsNullOrEmpty(Find<TextBox>(dialog, "ImageServiceKey").Text));
            Assert.False(Find<ToggleSwitch>(dialog, "EnablePromptApi").IsChecked);
            Press(dialog, "Next");
            Find<TextBox>(dialog, "ImageServiceName").Text = "Studio";
            Find<TextBox>(dialog, "ImageServiceUrl").Text = "https://example.org/v1";
            Find<TextBox>(dialog, "ImageServiceKey").Text = "test-secret";
            Find<ToggleSwitch>(dialog, "EnablePromptApi").IsChecked = true;
            Find<TextBox>(dialog, "PromptModelId").Text = "text-id";
            Press(dialog, "AddById");
            Find<TextBox>(dialog, "ApiAlias").Text = "Test";
            Find<TextBox>(dialog, "ApiId").Text = "image-id";
            Press(dialog, "AddModel");
            Press(dialog, "Next");
            Press(dialog, "Next");
            Assert.Empty(settings.ImageGenerationApiUrl);
            Press(dialog, "Finish");
            Assert.True(await result.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal("Test", ImageOperationModels.ApiCatalog(settings)["image-id"]);
            Assert.Equal("image-id", settings.ImageOperationApiModels[AiTaskKind.ImageEdit]);
            Assert.Equal(ImageGenerationRoute.DirectApi, settings.ImageRouteFor(AiTaskKind.GenerateImage));
            Assert.Equal(ImageGenerationRoute.BuiltIn, settings.ImageRouteFor(AiTaskKind.ObjectSelection));
            Assert.Equal("text-id", settings.EnhancerApiModel);
            Assert.Equal(settings.ImageGenerationApiUrl, settings.EnhancerApiUrl);
            Assert.DoesNotContain("test-secret", JsonSerializer.Serialize(settings));
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public void ReviewShowsThatOptionalRuntimeAddsToDiskEstimate()
    {
        var language = Locale.Language;
        Locale.Language = "en";
        var dialog = Wizard(new Settings()).CreateWindow();
        dialog.Show();
        try
        {
            Press(dialog, "Start_none");
            Find<ComboBox>(dialog, "BuiltIn_Light").SelectedIndex = 1;
            Assert.True(Find<StackPanel>(dialog, "VitMatteWeightTerms").IsEffectivelyVisible);
            Press(dialog, "Next");
            Assert.True(Find<StackPanel>(dialog, "VitMatteWeightTerms").IsEffectivelyVisible);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(),
                block => block.Text?.Contains("outside this estimate") == true);
        }
        finally { dialog.Close(); Locale.Language = language; }
    }

    [AvaloniaFact]
    public void Setup_shows_moge_weight_terms_when_choosing_and_reviewing_download()
    {
        var dialog = Wizard(new Settings()).CreateWindow();
        dialog.Show();
        try
        {
            Press(dialog, "Start_none");
            Find<ComboBox>(dialog, "BuiltIn_Geometry").SelectedIndex = 1;
            var terms = Find<StackPanel>(dialog, "MoGeWeightTerms");
            Assert.Contains(terms.GetVisualDescendants().OfType<Button>(),
                link => ToolTip.GetTip(link)?.ToString()?.Contains("/microsoft/moge-3-vitl") == true);
            Press(dialog, "Next");
            Assert.True(Find<StackPanel>(dialog, "MoGeWeightTerms").IsVisible);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public void Skip_keeps_only_base_selection_and_cancelling_leaves_profile_untouched()
    {
        var settings = new Settings();
        var wizard = Wizard(settings);
        var dialog = wizard.CreateWindow();
        dialog.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Press(dialog, "Start_none");
            Find<ToggleSwitch>(dialog, "Light").IsChecked = true;
            Assert.Contains(wizard.SelectedGroups, group => group.Name.StartsWith("Metric3D"));
            Assert.False(Find<ToggleSwitch>(dialog, "Fog").IsEnabled);
            Press(dialog, "Back");
            Assert.Contains("external services", Find<Button>(dialog, "Skip").Content?.ToString());
            Press(dialog, "Skip");
            Assert.True(Find<StackPanel>(dialog, "VitMatteWeightTerms").IsEffectivelyVisible);
            Assert.Equal(["EfficientSAM S", "ViTMatte", "U²-Net lite", "MODNet"], wizard.SelectedGroups.Select(g => g.Name));
            Assert.False(SettingsTransfer.IsBusy);
        }
        finally { dialog.Close(); }
        Assert.Empty(settings.ImageOperationRoutes);
    }
}
