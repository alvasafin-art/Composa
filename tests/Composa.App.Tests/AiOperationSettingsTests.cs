using Composa.App.AI;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.AI;
using Composa.App.Dialogs;

namespace Composa.App.Tests;

public class AiOperationSettingsTests
{
    [AvaloniaTheory]
    [InlineData("Krea 2 Turbo", "one cohesive natural-language paragraph", "quotation marks")]
    [InlineData("Z-Image", "Return only the positive prompt", "straight double quotes")]
    [InlineData("Z-Image Turbo", "positive visual constraints", "straight double quotes")]
    public async Task Text_to_image_enhancer_shows_only_the_generation_instructions(string model, string guidance, string lettering)
    {
        var window = new MainWindow(null, _ => new PartnerImageTests.Connection());
        window.Settings.CheckForUpdates = false;
        window.Show();
        try
        {
            var pending = window.ShowAiSettings(page: 2);
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(window.OwnedWindows);
            dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CustomizeInstructions")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            void SelectModel(string name)
            {
                var row = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button =>
                    button.IsEffectivelyVisible && button.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == name));
                row.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }
            var generate = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(), box => box.Name == "EnhancerInstructions");
            var edit = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(), box => box.Name == "EnhancerEditInstructions");
            SelectModel(model);
            Assert.True(generate.IsEffectivelyVisible);
            Assert.Contains(guidance, generate.Text);
            Assert.Contains(lettering, generate.Text);
            Assert.False(edit.IsEffectivelyVisible);
            Assert.Equal("", edit.Text);
            SelectModel("FLUX 3 Image Klein");
            var editTab = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => b.Name == "Tab_EditPrompt");
            editTab.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(edit.IsEffectivelyVisible);
            Assert.False(string.IsNullOrWhiteSpace(edit.Text));
            dialog.Close(false);
            await pending;
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Text_to_image_packs_appear_in_model_files_and_the_generate_picker()
    {
        var window = new MainWindow();
        window.Settings.CheckForUpdates = false;
        window.Show();
        try
        {
            string[] names = ["Krea 2 Turbo", "Z-Image", "Z-Image Turbo"];
            var settings = window.ShowAiSettings(page: 1);
            Dispatcher.UIThread.RunJobs();
            var settingsDialog = Assert.Single(window.OwnedWindows);
            var labels = settingsDialog.GetVisualDescendants().OfType<TextBlock>().Select(label => label.Text).ToArray();
            foreach (var name in names) Assert.Contains(name, labels);
            settingsDialog.Close(false);
            await settings;

            var referenceView = new StackPanel();
            var references = new AiReferenceEditor(referenceView, () => 1, _ => Task.CompletedTask,
                () => Task.CompletedTask, () => [new AiImageMention(1)]);
            var pending = AiDialogs.Prompt(window, AiTaskKind.GenerateImage, window.Settings, 512, 512,
                service: window.AiTasks, references: references, preferredEngine: "krea-2-turbo");
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(window.OwnedWindows);
            var picker = Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>(),
                control => control.Items.OfType<ImageModelChoice>().Any());
            var choices = picker.Items.OfType<ImageModelChoice>().ToArray();
            foreach (var name in names) Assert.Contains(choices, choice => choice.Name == name);
            var attach = Assert.Single(dialog.GetLogicalDescendants().OfType<Button>(), button => button.Name == "AiAddReference");
            Assert.False(attach.IsVisible);
            Assert.False(referenceView.IsVisible);
            picker.SelectedItem = choices.Single(choice => choice.Engine.Id == Flux);
            Dispatcher.UIThread.RunJobs();
            Assert.True(attach.IsVisible);
            Assert.True(referenceView.IsVisible);
            dialog.Close(false);
            Assert.Null(await pending);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false, "816 × 624 px", "1168 × 880 px")]
    [InlineData(true, "832 × 640 px", "384 × 288 px")]
    public async Task Fill_size_tooltip_reports_the_request_in_both_modes_without_a_permanent_output_section(
        bool pixelPerfect, string megapixels, string original)
    {
        var window=new MainWindow(); window.Settings.CheckForUpdates=false; window.Show();
        try
        {
            window.Settings.AiAlignMaskedEdits = pixelPerfect;
            window.Settings.SetOperation(Flux,AiTaskKind.GenerativeFill,window.Settings.OperationFor(Flux,AiTaskKind.GenerativeFill)
                with { OriginalSize=false,Megapixels=0.5,MaskGrow=4,MaskBlend=8,MaskBlur=4,MaskContext=1.2 });
            var before=JsonSerializer.Serialize(window.Settings);
            var pending=AiDialogs.Prompt(window,AiTaskKind.GenerativeFill,window.Settings,264,176,"Replace the plant with a ceramic vase.\nKeep the light and shadows.",service:window.AiTasks,
                hasSelection:true,sourceCanvas:new(0,0,1537,991),selectionBounds:new(600,350,864,526));
            Dispatcher.UIThread.RunJobs(); var dialog=Assert.Single(window.OwnedWindows);
            var prompt = dialog.GetVisualDescendants().OfType<TextBox>().Single(b => b.AcceptsReturn);
            Assert.Equal(2, prompt.MinLines);
            var scroller = prompt.GetVisualDescendants().OfType<ScrollViewer>().Single();
            Assert.True(scroller.Extent.Height <= scroller.Viewport.Height + 1);
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Expander>(), e => Equals(e.Header, "Output details"));
            var more = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AiMore");
            var flyout = Assert.IsType<Flyout>(more.Flyout);
            Assert.False(flyout.IsOpen);
            flyout.ShowAt(more);
            Dispatcher.UIThread.RunJobs();
            var size = Assert.IsType<StackPanel>(flyout.Content).GetVisualDescendants().OfType<ComboBox>().Single(c => c.Items.OfType<string>().Contains("Original size"));
            Assert.True(flyout.IsOpen);
            Assert.Contains(megapixels, Assert.IsType<string>(ToolTip.GetTip(size)));
            size.SelectedItem="Original size"; Dispatcher.UIThread.RunJobs();
            Assert.Contains(original, Assert.IsType<string>(ToolTip.GetTip(size)));
            size.SelectedItem=AiDimensions.Label(0.5); Dispatcher.UIThread.RunJobs();
            flyout.Hide();
            Assert.True(Screenshots.Save(dialog,"flux-selection-resolution-and-context"));
            dialog.Close(false); Assert.Null(await pending); Assert.Equal(before,JsonSerializer.Serialize(window.Settings));
        }
        finally { window.Close(); }
    }
    [AvaloniaTheory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Advanced_uses_operation_settings_without_showing_legacy_presets(bool accept, bool assigned)
    {
        var owner = new MainWindow();
        owner.Show();
        try
        {
            var pack = owner.AiTasks.Engines.Find(Flux)!;
            owner.AiTasks.SelectedEngine = pack;
            owner.AiTasks.SetConnectedForTests(new() { ModelChoices = new() { ["LoraLoaderModelOnly.lora_name"] = ["style.safetensors"] } });
            var settings = new Settings();
            var operation = assigned ? AiTaskKind.GenerateImage : AiTaskKind.GenerativeFill;
            if (assigned)
            {
                var workflow = EditableWorkflows.Factory(owner.AiTasks.Engines, pack, operation) with { Name = "FLUX.2 · ComfyUI workflow" };
                workflow.Bindings["width"] = new() { NodeId = "latent", Input = "width" };
                workflow.Bindings["height"] = new() { NodeId = "latent", Input = "height" };
                owner.AiTasks.WorkflowSettings = () => new WorkflowPreferences
                {
                    Assignments = new() { [operation] = "flux" }, Workflows = new() { ["flux"] = workflow }
                };
            }
            var legacy = new AiOperationSettings { Seed = 41, AlignPixels = false, Loras = [new("style.safetensors")] };
            settings.GenerationPresets[$"{pack.Id}/{operation}"] = new() { ["Proof"] = legacy };
            var pending = AiDialogs.Advanced(owner, settings, owner.AiTasks, operation, legacy);
            var dialog = Assert.Single(owner.OwnedWindows);
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Expander>(), item => Equals(item.Header, "Presets"));
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<CheckBox>(), b => Equals(b.Content, "Align pixels"));
            Assert.All(dialog.GetVisualDescendants().OfType<ComboBox>(), item =>
            {
                Assert.Equal(Palette.FieldRadius, item.CornerRadius);
                Assert.Equal(new Avalonia.Thickness(12, 0), item.Padding);
            });
            var loraSwitch = Assert.Single(dialog.GetVisualDescendants().OfType<ToggleSwitch>(),
                item => Avalonia.Automation.AutomationProperties.GetName(item) == Locale.T("Enable LoRAs"));
            var weight = Assert.Single(dialog.GetVisualDescendants().OfType<NumericUpDown>(), item => item.Name == "LoraWeight1");
            Assert.False(weight.IsEffectivelyEnabled);
            Assert.False(weight.ShowButtonSpinner);
            Assert.Equal(Palette.FieldRadius, weight.CornerRadius);
            Assert.Equal(new Avalonia.Thickness(12, 0), weight.Padding);
            loraSwitch.IsChecked = true;
            Assert.True(weight.IsEffectivelyEnabled);
            weight.Text = 0.65m.ToString("0.00", weight.NumberFormat);
            Assert.Equal(0.65m, weight.Value);
            if (accept)
            {
                await Task.Delay(200, TestContext.Current.CancellationToken);
                Assert.True(Screenshots.Save(dialog, assigned ? "assigned-comfyui-lora-settings" : "flux-lora-settings"));
            }
            dialog.Close(accept);
            Assert.Equal(accept, await pending);
            if (accept)
            {
                var saved = settings.OperationFor(pack.Id, operation);
                Assert.Equal(41, saved.Seed);
                Assert.False(saved.AlignPixels);
                Assert.Equal(1, saved.Variants);
                Assert.False(settings.AiAlignMaskedEdits);
                Assert.True(saved.LorasEnabled);
                Assert.Equal(0.65, Assert.Single(saved.Loras).Strength);
            }
            else Assert.Empty(settings.AiOperations);
            Assert.Same(legacy, settings.GenerationPresets[$"{pack.Id}/{operation}"]["Proof"]);
        }
        finally { owner.Close(); }
    }

    [Fact]
    public void Model_picker_shows_the_configured_checkpoint_and_keeps_its_workflow_route()
    {
        var catalog = new EngineCatalog(Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        var engine = catalog.Find(Flux)!;
        var task = AiTaskKind.GenerativeFill;
        var graph = catalog.ReadWorkflow(engine, engine.Workflow(engine.Binding(task)!.Workflow));
        var slot = WorkflowModels.Slots(graph, engine.Id).First(s => s.Kind == EngineAssetKind.DiffusionModel);
        var choices = new Dictionary<string, string> { [slot.Key] = "project/retouch-v2.safetensors" };
        var model = catalog.ImageModels(task, engine, choices).Single(m => m.Engine.Id == Flux);
        Assert.Equal(engine.ModelName, model.Name);
        Assert.Equal(choices[slot.Key], model.Identifier);
        Assert.Same(engine, model.Engine);
    }

    [Fact]
    public void Operation_readiness_only_requires_the_nodes_in_the_executed_graph()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "ai", "engines");
        var service = new AiTaskService(() => "http://localhost:8188", root);
        var pack = service.Engines.Find(QwenImageWorkflow.EngineId)!;
        var nodes = pack.RequiredNodeTypes.ToHashSet();
        nodes.Remove("PixelDriftFix");
        var capabilities = new ComfyServerCapabilities { Version = "0.43.0", NodeTypes = nodes };
        service.SetConnectedForTests(capabilities);
        var profile = new AiOperationSettings();
        var edit = service.OperationCompatibility(pack, AiTaskKind.GenerativeFill, new Dictionary<string,string>(), profile);
        Assert.True(edit.IsCompatible, string.Join(", ", edit.Missing));
        nodes.Remove("SetLatentNoiseMask");
        edit = service.OperationCompatibility(pack, AiTaskKind.GenerativeFill, new Dictionary<string,string>(), profile);
        Assert.Contains("node SetLatentNoiseMask", edit.Missing);
        Assert.True(service.OperationCompatibility(pack, AiTaskKind.GenerateImage, new Dictionary<string,string>(), profile).IsCompatible);
    }

    [Fact]
    public void A_saved_workflow_follows_the_weight_configured_for_its_slot()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "ai", "engines");
        var service = new AiTaskService(() => "http://localhost:8188", root);
        var pack = service.Engines.Find(Flux)!;
        var task = AiTaskKind.GenerativeFill;
        var slot = WorkflowModels.Slots(service.Engines.ReadWorkflow(pack, EngineCatalog.WorkflowFor(pack, task)), pack.Id)
            .First(s => s.Kind == EngineAssetKind.DiffusionModel);
        var files = new Dictionary<string,string> { [slot.Key] = "retouch.safetensors" };
        service.ModelSelections = _ => files;
        service.EngineIdForTask = _ => pack.Id;
        service.ModelKeyForTask = _ => "server:retouch.safetensors";
        Assert.Same(pack, service.EngineFor(task));
        files[slot.Key] = "another.safetensors";
        Assert.Same(pack, service.EngineFor(task));
        Assert.Same(pack, service.EngineFor(task, pack.Id));
    }

    private const string Flux = "flux2-klein-intel-xpu";
    private const string Gpt = "chatgpt-image-2.5";

    [Fact]
    public void Legacy_preferences_seed_independent_task_and_workflow_profiles_without_loss()
    {
        var settings = Settings.FromJson("""{"AiDefaultsRevision":1,"AiOriginalSize":false,"AiMegapixels":2,"AiReferenceMegapixels":null,"AiMaskGrow":12,"AiMaskBlend":24,"AiMaskBlur":3,"AiMaskContext":2.5,"AiColorMatch":"off","AiSeed":123,"AiVariants":3,"AiVariantMode":1,"AiGptMaskGrow":6,"AiGptMaskBlend":10,"AiGptContextPadding":13,"AiFluxFillMaskGrow":7,"AiFluxFillMaskBlend":9,"AiFluxFillMaskBlur":5,"AiFluxFillMaskContext":1.4,"AiLorasEnabled":true,"AiLoras":[{"Name":"style.safetensors","Strength":0.7}]}""");
        var fill = settings.OperationFor(Flux,AiTaskKind.GenerativeFill);
        Assert.Equal((7,9,5,1.4),(fill.MaskGrow,fill.MaskBlend,fill.MaskBlur,fill.MaskContext));
        var remove = settings.OperationFor(Flux,AiTaskKind.RemoveObject);
        Assert.Equal((12,24,3,2.5),(remove.MaskGrow,remove.MaskBlend,remove.MaskBlur,remove.MaskContext));
        Assert.Equal((false,2.0,(double?)null,123L,3,true),(remove.OriginalSize,remove.Megapixels,remove.ReferenceMegapixels,remove.Seed,remove.Variants,remove.LorasEnabled));
        Assert.Equal("style.safetensors",Assert.Single(remove.Loras).Name);
        var gpt = settings.OperationFor(Gpt,AiTaskKind.GenerativeExpand,true);
        Assert.Equal((6,10,13),(gpt.MaskGrow,gpt.MaskBlend,gpt.GptContextPadding));
        var expand = settings.OperationFor(Flux,AiTaskKind.GenerativeExpand);
        Assert.Equal((true,(double?)1,AiVariantMode.List,16,48,16,2.0,"subtle",-1L),
            (expand.OriginalSize,expand.ReferenceMegapixels,expand.VariantMode,expand.MaskGrow,expand.MaskBlend,expand.MaskBlur,expand.MaskContext,expand.ColorMatch,expand.Seed));
        settings.SetOperation(Flux,AiTaskKind.GenerativeExpand,expand with { MaskBlend=32, ColorMatch="strong", Seed=42, Variants=2, ReferenceMegapixels=0.5, Loras=[] });
        Assert.Equal(JsonSerializer.Serialize(fill),JsonSerializer.Serialize(settings.OperationFor(Flux,AiTaskKind.GenerativeFill)));
        Assert.Equal(JsonSerializer.Serialize(remove),JsonSerializer.Serialize(settings.OperationFor(Flux,AiTaskKind.RemoveObject)));
        Assert.Equal(JsonSerializer.Serialize(gpt),JsonSerializer.Serialize(settings.OperationFor(Gpt,AiTaskKind.GenerativeExpand,true)));
        var saved = JsonSerializer.SerializeToNode(settings)!;
        saved[nameof(Settings.AiOperations)]![$"{Flux}/{AiTaskKind.GenerativeExpand}"]!["FluxMemory"] = "reduced";
        var loaded = Settings.FromJson(saved.ToJsonString());
        Assert.DoesNotContain("FluxMemory", JsonSerializer.Serialize(loaded));
        Assert.Equal((32,"strong",42L,2,(double?)0.5),(loaded.OperationFor(Flux,AiTaskKind.GenerativeExpand).MaskBlend,
            loaded.OperationFor(Flux,AiTaskKind.GenerativeExpand).ColorMatch,loaded.OperationFor(Flux,AiTaskKind.GenerativeExpand).Seed,
            loaded.OperationFor(Flux,AiTaskKind.GenerativeExpand).Variants,loaded.OperationFor(Flux,AiTaskKind.GenerativeExpand).ReferenceMegapixels));
        Assert.Equal(JsonSerializer.Serialize(remove),JsonSerializer.Serialize(loaded.OperationFor(Flux,AiTaskKind.RemoveObject)));
    }

    [AvaloniaFact]
    public async Task Expand_advanced_matches_requested_defaults_and_accept_does_not_modify_fill()
    {
        var window = new MainWindow { Width=1280,Height=900 }; window.Settings.CheckForUpdates=false; window.Show();
        try
        {
            window.AiTasks.SelectedEngine=window.AiTasks.Engines.Find(Flux);
            var fillBefore=JsonSerializer.Serialize(window.Settings.OperationFor(Flux,AiTaskKind.GenerativeFill));
            var pending=AiDialogs.Advanced(window,window.Settings,window.AiTasks,AiTaskKind.GenerativeExpand); Dispatcher.UIThread.RunJobs();
            var dialog=Assert.Single(window.OwnedWindows);
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<TextBlock>(),text=>text.Text?.StartsWith("Mask ")==true || text.Text=="Color match");
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<ComboBox>(), c => c.Items.OfType<string>().Contains("Lower VRAM"));
            Assert.Contains(dialog.GetVisualDescendants().OfType<ComboBox>(),c=>c.SelectedItem as string=="Original size");
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<ComboBox>(), c => c.Items.OfType<string>().Any(item => item.StartsWith("List ·")));
            Assert.True(Screenshots.Save(dialog,"flux-expand-independent-advanced"));
            dialog.Close(true); Assert.True(await pending);
            Assert.Equal("subtle",window.Settings.OperationFor(Flux,AiTaskKind.GenerativeExpand).ColorMatch); // retained only for older versions
            Assert.Equal(fillBefore,JsonSerializer.Serialize(window.Settings.OperationFor(Flux,AiTaskKind.GenerativeFill)));
            Assert.Equal("off",window.Settings.AiColorMatch);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Switching_workflows_restores_their_own_dialog_drafts_and_cancel_changes_nothing()
    {
        var window = new MainWindow(); window.Settings.CheckForUpdates=false; window.Show();
        try
        {
            var settings = new Settings();
            settings.SetOperation(Flux,AiTaskKind.ImageEdit,settings.OperationFor(Flux,AiTaskKind.ImageEdit) with { OriginalSize=false,Megapixels=0.75,Variants=2 });
            settings.SetOperation(Gpt,AiTaskKind.ImageEdit,settings.OperationFor(Gpt,AiTaskKind.ImageEdit,true) with { OriginalSize=true,Variants=3 });
            const string qwen="qwen-image-2.1-turbo";
            settings.SetOperation(qwen,AiTaskKind.ImageEdit,settings.OperationFor(qwen,AiTaskKind.ImageEdit) with {OriginalSize=false,Megapixels=1.5,Variants=1});
            var before=JsonSerializer.Serialize(settings);
            var pending=AiDialogs.Prompt(window,AiTaskKind.ImageEdit,settings,800,600,service:window.AiTasks); Dispatcher.UIThread.RunJobs();
            var dialog=Assert.Single(window.OwnedWindows);
            var picker=Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>(),c=>c.Items.OfType<ImageModelChoice>().Any());
            var more = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AiMore");
            var fields = Assert.IsType<StackPanel>(Assert.IsType<Flyout>(more.Flyout).Content);
            var size=Assert.Single(fields.GetVisualDescendants().OfType<ComboBox>(),c=>c.Items.OfType<string>().Contains("Original size"));
            Assert.Equal(AiDimensions.Label(0.75),size.SelectedItem);
            picker.SelectedItem=picker.Items.OfType<ImageModelChoice>().Single(m => m.Engine.Id == qwen);Dispatcher.UIThread.RunJobs();Assert.Equal(AiDimensions.Label(1.5),size.SelectedItem);
            picker.SelectedItem=picker.Items.OfType<ImageModelChoice>().Single(m => m.Engine.Id == Gpt); Dispatcher.UIThread.RunJobs(); Assert.Equal("Original size",size.SelectedItem);
            size.SelectedIndex=3; picker.SelectedItem=picker.Items.OfType<ImageModelChoice>().Single(m => m.Engine.Id == Flux); Dispatcher.UIThread.RunJobs(); Assert.Equal(AiDimensions.Label(0.75),size.SelectedItem);
            dialog.Close(false); Assert.Null(await pending); Assert.Equal(before,JsonSerializer.Serialize(settings));
        }
        finally { window.Close(); }
    }
}
