using System.Text.Json;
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
            Press(dialog, "Skip");
            Assert.Equal(["EfficientSAM S", "ViTMatte", "U²-Net lite", "MODNet"], wizard.SelectedGroups.Select(g => g.Name));
            Assert.False(SettingsTransfer.IsBusy);
        }
        finally { dialog.Close(); }
        Assert.Empty(settings.ImageOperationRoutes);
    }
}
