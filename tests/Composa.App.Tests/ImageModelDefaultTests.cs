using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.AI;
using Composa.App.AI;
using Composa.Editing;

namespace Composa.App.Tests;

public class ImageModelDefaultTests
{
    [Theory]
    [InlineData(AiTaskKind.GenerateImage)]
    [InlineData(AiTaskKind.ImageEdit)]
    [InlineData(AiTaskKind.GenerativeFill)]
    public void Available_models_follow_the_default_order_and_a_saved_choice_wins(AiTaskKind task)
    {
        static ImageModelChoice Local(string id) => new(id, id, new EngineProfile { Id = id });
        ImageModelChoice Api(string model) => ImageOperationModels.DirectChoice(
            new(ImageGenerationRoute.DirectApi, "", "https://example.test/v1", model) { Task = task });
        var qwen = Local(QwenImageWorkflow.EngineId);
        var ideogram = Local(IdeogramWorkflow.EngineId);
        var gpt = Api("openai/gpt-image-2.5-sunburst");
        var nano = Api(GeminiImageProfile.GatewayModel);
        Assert.Same(nano, ImageOperationModels.PreferredChoice(task, [qwen, ideogram, gpt, nano], gpt, false));
        Assert.Same(gpt, ImageOperationModels.PreferredChoice(task, [qwen, ideogram, gpt], null, false));
        Assert.Same(ideogram, ImageOperationModels.PreferredChoice(task, [qwen, ideogram], null, false));
        Assert.Same(qwen, ImageOperationModels.PreferredChoice(task, [qwen], null, false));
        Assert.Same(qwen, ImageOperationModels.PreferredChoice(task, [qwen, nano], qwen, true));
    }

    [AvaloniaTheory]
    [InlineData("en", EditorTheme.Classic, 1280)]
    [InlineData("ru", EditorTheme.LightNeutral, 820)]
    public void Direct_api_create_keeps_a_visible_disabled_button_until_the_prompt_is_entered(
        string language, EditorTheme theme, int width)
    {
        var previousKey = Environment.GetEnvironmentVariable("COMPOSA_IMAGE_API_KEY");
        var previousLanguage = Locale.Language;
        var app = Assert.IsType<App>(Application.Current);
        var previousTheme = app.CurrentTheme;
        var window = new MainWindow { Width = width, Height = 760 };
        try
        {
            Environment.SetEnvironmentVariable("COMPOSA_IMAGE_API_KEY", "fixture");
            Locale.Language = language;
            app.ApplyTheme(theme);
            window.Settings.CheckForUpdates = false;
            window.Settings.ImageGenerationApiUrl = "https://example.test/v1";
            var scope = DirectImageGenerator.Endpoint(window.Settings.ImageGenerationApiUrl).AbsoluteUri;
            window.Settings.ImageApiCatalogs[scope] = new() { ["gpt-image-2.5-sunburst"] = "GPT Image 2.5" };
            window.Show();
            window.AddSession(EditorSession.NewCanvas(160, 120));
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Toolbar);
            if (width < 1000) window.ApplyWorkspace(window.CaptureWorkspace() with { ToolsPosition = "Left" });
            Dispatcher.UIThread.RunJobs();
            Click("AiToolsToggle");
            var button = Find("AiRun");
            Assert.False(button.IsEffectivelyEnabled);
            Assert.Equal(Palette.Selected, button.Background);
            var arrow = Find("AiRunVariants");
            Assert.False(arrow.IsEffectivelyEnabled);
            var arrowFace = Assert.IsType<Border>(arrow.Content);
            Assert.Equal(Palette.Selected, arrowFace.Background);
            Assert.True(arrowFace.Child!.IsEffectivelyVisible);
            Assert.Equal(1, arrowFace.Child.Opacity);
            var composer = Assert.IsType<Border>(arrow.GetVisualAncestors().First(element => element is Border { Name: "AiComposer" }));
            Assert.True(arrow.TranslatePoint(new Point(arrow.Bounds.Width, 0), composer)!.Value.X <= composer.Bounds.Width);
            Assert.True(Screenshots.Save(window, $"ai-create-empty-{language}"));
            var prompt = Assert.Single(window.GetVisualDescendants().OfType<AiPromptField>(), field => field.IsEffectivelyVisible);
            prompt.Text = "A leaf";
            Dispatcher.UIThread.RunJobs();
            Assert.Same(button, Find("AiRun"));
            Assert.True(button.IsEffectivelyEnabled);
        }
        finally
        {
            window.Close();
            Environment.SetEnvironmentVariable("COMPOSA_IMAGE_API_KEY", previousKey);
            Locale.Language = previousLanguage;
            app.ApplyTheme(previousTheme);
        }

        Button Find(string name) => Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            button => button.Name == name && button.IsEffectivelyVisible);
        void Click(string name)
        {
            Find(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
    }
}
