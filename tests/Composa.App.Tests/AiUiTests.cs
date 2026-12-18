using Composa.App.AI;
using Avalonia.Controls;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Composa.AI;
using Composa.Editing;
using SkiaSharp;

namespace Composa.App.Tests;

public class AiUiTests
{
    [AvaloniaFact]
    public void Workflow_picker_and_variant_buttons_follow_the_selected_pack()
    {
        var window = new MainWindow { Width = 1280, Height = 900 }; window.Settings.CheckForUpdates = false; window.Settings.AiToolbar = false; window.Show();
        var catalog = window.AiTasks.Engines;
        var nodeTypes = catalog.Profiles.SelectMany(pack => pack.Workflows.SelectMany(workflow => catalog.ReadWorkflow(pack, workflow)))
            .Select(pair => pair.Value?["class_type"]?.GetValue<string>()).OfType<string>().ToHashSet();
        nodeTypes.UnionWith(catalog.Profiles.SelectMany(pack => pack.RequiredNodeTypes));
        window.AiTasks.ApiKey = () => "test-only";
        window.AiTasks.SetConnectedForTests(PartnerImageTests.Capabilities() with { NodeTypes = nodeTypes });
        var session = EditorSession.NewCanvas(640, 420, SKColors.White); window.AddSession(session); session.SelectRect(new SKRect(100, 50, 250, 120));
        var align = Assert.Single(window.AiFloatingPanel.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>(),
            button => button.Name == "AiPixelAlignment");
        Assert.True(align.IsChecked);
        Assert.Equal("Pixel Perfect", Avalonia.Automation.AutomationProperties.GetName(align));
        Assert.True(window.Settings.AiAlignMaskedEdits);
        var combos = window.AiFloatingPanel.GetVisualDescendants().OfType<ComboBox>().ToArray();
        var panel = window.AiFloatingPanel;
        var variants = Assert.IsAssignableFrom<MenuFlyout>(panel.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AiRunVariants").Flyout);
        foreach (var count in new[] { 2, 3 })
            Assert.Single(variants.Items.OfType<MenuItem>(), item => item.Name == $"AiVariants{count}");
        var enhance = panel.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "AiEnhancePrompt");
        var advanced = panel.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "AiAdvanced");
        Assert.True(enhance.IsEnabled);
        Dispatcher.UIThread.RunJobs();
        Assert.True(enhance.TranslatePoint(new Point(enhance.Bounds.Width, 0), panel)!.Value.X
            <= advanced.TranslatePoint(new Point(0, 0), panel)!.Value.X);
        var engines = Assert.Single(combos, combo => combo.Items.OfType<ImageModelChoice>().Any());
        Assert.All(engines.Items.OfType<ImageModelChoice>(), model => Assert.True(model.Available));
        var defaultEngine = window.AiTasks.SelectedEngine;
        var defaultFill = window.AiTasks.EngineFor(AiTaskKind.GenerativeFill);
        engines.SelectedItem = engines.Items.OfType<ImageModelChoice>().Single(m => m.Engine.Id == "qwen-image-2.1-turbo"); Assert.Equal("qwen-image-2.1-turbo", Assert.IsType<ImageModelChoice>(engines.SelectedItem).Engine.Id);
        engines.SelectedItem = engines.Items.OfType<ImageModelChoice>().Single(m => m.Engine.Id == "chatgpt-image-2.5"); Assert.True(Assert.IsType<ImageModelChoice>(engines.SelectedItem).Engine.PaidApi);
        Assert.Same(defaultFill, window.AiTasks.EngineFor(AiTaskKind.GenerativeFill));
        Assert.Same(defaultEngine, window.AiTasks.SelectedEngine);
        Assert.True(window.AiTasks.EngineFor(AiTaskKind.GenerateImage)!.PaidApi);
        Assert.DoesNotContain("Variants", window.AiFloatingPanel.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text));
        Assert.True(Screenshots.Save(window, "ai-gpt-pack-compact-panel")); window.Close();
    }

    [AvaloniaFact]
    public void Floating_panel_anchors_below_selection_follows_zoom_and_can_be_dragged()
    {
        var window = new MainWindow { Width = 1280, Height = 900 }; window.Settings.AiToolbar = false; window.Show();
        window.AiTasks.SetConnectedForTests();
        var session = EditorSession.NewCanvas(640, 420, SKColors.White); window.AddSession(session);
        session.SelectRect(new SKRect(120, 60, 280, 130));
        var prompt = window.AiFloatingPanel.GetVisualDescendants().OfType<TextBox>().Single(b => b.AcceptsReturn);
        Dispatcher.UIThread.RunJobs();
        var initialHeight = prompt.Bounds.Height;
        prompt.Text = "Place a ceramic vase on the table.\nKeep the original lighting.\nKeep the rest of the scene as it is.";
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(initialHeight, prompt.Bounds.Height);
        var scroller = prompt.GetVisualDescendants().OfType<ScrollViewer>().Single();
        Assert.True(scroller.Extent.Height <= scroller.Viewport.Height + 1);
        Assert.True(Screenshots.Save(window, "ai-panel-below-selection"));
        var panel = window.AiFloatingPanel;
        Assert.Equal(window.Canvas.ToScreen(new SKPoint(280, 130)).Y + 10, Canvas.GetTop(panel), 1);
        window.Canvas.ZoomTo(0.5); Dispatcher.UIThread.RunJobs();
        Assert.Equal(window.Canvas.ToScreen(new SKPoint(280, 130)).Y + 10, Canvas.GetTop(panel), 1);
        var at = panel.TranslatePoint(new Point(panel.Bounds.Width / 2, 4), window)!.Value;
        var original = new Point(Canvas.GetLeft(panel), Canvas.GetTop(panel));
        window.MouseDown(at, MouseButton.Left); window.MouseMove(at + new Vector(30, -25), RawInputModifiers.LeftMouseButton); window.MouseUp(at + new Vector(30, -25), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(original.Y - 25, Canvas.GetTop(panel), 1); Assert.Equal(original.X + 30, Canvas.GetLeft(panel), 1);
        var pinned = new Point(Canvas.GetLeft(panel), Canvas.GetTop(panel));
        session.SelectRect(new SKRect(320, 210, 400, 290)); Dispatcher.UIThread.RunJobs();
        Assert.Equal(pinned.X, Canvas.GetLeft(panel), 1); Assert.Equal(pinned.Y, Canvas.GetTop(panel), 1);
        panel.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, null!));
        session.SelectRect(new SKRect(100, 10, 200, 70)); Dispatcher.UIThread.RunJobs();
        Assert.Equal(pinned.X, Canvas.GetLeft(panel), 1); Assert.Equal(pinned.Y, Canvas.GetTop(panel), 1);
        Assert.True(window.Settings.AiFloatingCollapsed);
        Assert.True(Screenshots.Save(window, "ai-panel-dragged")); window.Close();
    }

    [AvaloniaFact]
    public void Reference_image_icon_is_centered_and_clicking_a_thumbnail_opens_a_preview()
    {
        var window = new MainWindow { Width = 1280, Height = 900 };
        window.Show();
        window.AiTasks.ApiKey = () => "test-only";
        window.AiTasks.SetConnectedForTests(PartnerImageTests.Capabilities());
        var session = EditorSession.NewCanvas(640, 420); window.AddSession(session); session.SelectRect(new SKRect(100, 60, 200, 130));
        var panel = GenerationDockTests.OpenEditPrompt(window);
        var reference = new SKBitmap(80, 40); reference.Erase(SKColors.CornflowerBlue); window.AddAiReferenceForTests(reference);
        Assert.True(Screenshots.Save(window, "ai-reference-thumbnails"));
        var add = Assert.Single(panel.GetVisualDescendants().OfType<Button>(), button => button.Name == "AiAddReference" && button.IsEffectivelyVisible);
        Assert.Equal(30, add.Width);
        Assert.Equal(28, add.Height);
        var model = Assert.Single(panel.GetVisualDescendants().OfType<ComboBox>(), combo => combo.IsEffectivelyVisible);
        var prompt = Assert.Single(panel.GetVisualDescendants().OfType<TextBox>(), box => box.AcceptsReturn);
        var promptStart = prompt.TranslatePoint(default, panel)!.Value.Y;
        Assert.True(add.TranslatePoint(new Point(0, add.Bounds.Height), panel)!.Value.Y < promptStart);
        Assert.True(model.TranslatePoint(default, panel)!.Value.Y > promptStart);
        Assert.DoesNotContain(panel.GetVisualDescendants().OfType<Button>(), button => Equals(ToolTip.GetTip(button), "Add another reference image"));
        Assert.Equal(0, add.MinWidth); Assert.Equal(HorizontalAlignment.Center, add.HorizontalContentAlignment); Assert.Equal(VerticalAlignment.Center, add.VerticalContentAlignment);
        var previewButton = window.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button)?.ToString() == "image 2 · Test reference");
        previewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs();
        var preview = Assert.Single(window.OwnedWindows); Assert.Equal("Test reference", preview.Title);
        Assert.True(Screenshots.Save(preview, "ai-reference-preview")); preview.Close(); window.Close();
    }

    [AvaloniaFact]
    public void Connected_floating_ai_and_compact_tool_bar_render()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Settings.AiToolbar = false; window.Show();
        window.AiTasks.SelectedEngine = new EngineProfile
        {
            Id = "ui-test", DisplayName = "UI Test Engine",
            Workflows = [new EngineWorkflow { Id = "edit", File = "edit.json" }],
            Tasks =
            [
                new EngineTaskBinding { Task = AiTaskKind.GenerativeFill, Workflow = "edit" },
                new EngineTaskBinding { Task = AiTaskKind.RemoveObject, Workflow = "edit" },
                new EngineTaskBinding { Task = AiTaskKind.ChangeBackground, Workflow = "edit" }
            ]
        };
        window.AiTasks.SetConnectedForTests();
        var session = EditorSession.NewCanvas(640, 420, SKColors.White);
        window.AddSession(session);
        session.SelectRect(new SKRect(120, 90, 420, 300));
        window.SelectTool(Tool.SelectionBrush);

        var text = window.GetVisualDescendants().OfType<TextBlock>().Select(item => item.Text).Where(value => value != null).ToList();
        var actions = window.AiFloatingPanel.GetVisualDescendants().OfType<Button>().Select(button => button.Name).ToArray();
        Assert.Contains("AiRun", actions); Assert.Contains("AiMore", actions); Assert.Contains("AiAdvanced", actions);
        Assert.Contains("Selection Brush", text);
        Assert.DoesNotContain("References (0/6)", text);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<ComboBox>(), combo => combo.SelectedItem?.ToString() == "1 MP");
        Assert.Contains(window.GetVisualDescendants().OfType<TextBox>(), box => box.PlaceholderText == "Describe the edit…");
        Assert.True(Screenshots.Save(window, "ai-platform-selection-brush"));
    }

    [AvaloniaFact]
    public void Selection_brush_keeps_floating_ai_hidden_and_reference_remove_button_works()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        window.AiTasks.SelectedEngine = new EngineProfile
        {
            Id = "ui-test", DisplayName = "UI Test Engine",
            Workflows = [new EngineWorkflow { Id = "edit", File = "edit.json" }],
            Tasks = [new EngineTaskBinding { Task = AiTaskKind.GenerativeFill, Workflow = "edit" }]
        };
        window.AiTasks.SetConnectedForTests();
        var session = EditorSession.NewCanvas(640, 420, SKColors.White);
        window.AddSession(session);
        window.SelectTool(Tool.SelectionBrush);

        session.BeginSelectionBrush(new SKPoint(100, 100));
        Assert.False(window.AiFloatingVisible);
        session.ContinueSelectionBrush(new SKPoint(180, 150));
        Assert.False(window.AiFloatingVisible);
        session.EndSelectionBrush();
        Assert.False(window.AiFloatingVisible);

        var panel = GenerationDockTests.OpenEditPrompt(window);
        var reference = new SKBitmap(32, 24);
        reference.Erase(SKColors.CornflowerBlue);
        window.AddAiReferenceForTests(reference);
        Assert.Equal(1, window.AiReferenceCount);
        var remove = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button => ToolTip.GetTip(button)?.ToString() == "Remove reference");
        remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(0, window.AiReferenceCount);
        Assert.Contains(panel.GetVisualDescendants().OfType<Button>(), button => ToolTip.GetTip(button)?.ToString()?.StartsWith("Add reference image") == true);
        window.Close();
    }
}
