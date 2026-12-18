using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.VisualTree;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Composa.AI;
using Composa.App.AI;
using Composa.App.Dialogs;
using Composa.Editing;

namespace Composa.App.Tests;

public class ComfyModelSelectionTests
{
    private static string Engines => Path.Combine(AppContext.BaseDirectory, "ai", "engines");
    [Theory]
    [InlineData("ideogram-4.6-dev")]
    [InlineData("nano-banana-3")]
    public void Extended_edit_operations_resolve_to_installed_graphs(string id)
    {
        var catalog = new EngineCatalog(Engines);
        var engine = Assert.Single(catalog.Profiles, p => p.Id == id);
        foreach (var task in new[] { AiTaskKind.RemoveObject, AiTaskKind.GenerativeExpand, AiTaskKind.ChangeBackground, AiTaskKind.Harmonize })
        {
            var binding = engine.Binding(task);
            Assert.NotNull(binding);
            Assert.NotEmpty(catalog.ReadWorkflow(engine, engine.Workflow(binding.Workflow)));
        }
    }

    [Theory]
    [InlineData(AiTaskKind.Upscale, "composa-upscale")]
    [InlineData(AiTaskKind.ObjectSelection, "composa-selection")]
    public void Migrating_utility_graphs_keeps_custom_files_and_does_not_require_flux(AiTaskKind task, string id)
    {
        var catalog = new EngineCatalog(Engines);
        const string old = "flux2-klein-intel-xpu";
        Assert.Null(catalog.Find(old)!.Binding(task));
        var engine = catalog.Find(id)!;
        Assert.NotNull(engine.Binding(task));
        var slot = Assert.Single(catalog.ModelSlots(engine));
        var legacy = slot with { EngineId = old };
        var prefs = new Settings();
        prefs.AiTaskEngineIds[task.ToString()] = old;
        prefs.SetComfyModels(Lan, new Dictionary<string, string> { [legacy.Key] = "custom.safetensors" });
        var migrated = Settings.FromJson(JsonSerializer.Serialize(prefs));
        Assert.Equal(id, migrated.EngineForTask(task));
        Assert.Equal("custom.safetensors", migrated.ComfyModelsFor(Lan)[slot.Key]);
    }

    [Theory]
    [InlineData("ideogram-4.6-dev")]
    [InlineData("z-image-turbo")]
    [InlineData("krea-2-turbo")]
    public void Portable_setup_only_offers_complete_hash_pinned_downloads(string id)
    {
        var catalog = new EngineCatalog(Engines);
        var slots = catalog.ModelSlots(catalog.Find(id)!);
        Assert.NotEmpty(slots);
        foreach (var slot in slots)
        {
            var file = ComfyModelInstallation.KnownDownload(slot, slot.Default);
            Assert.NotNull(file);
            Assert.Equal(64, file.Sha256!.Length);
            Assert.Equal("huggingface.co", file.Source.IdnHost);
            Assert.Equal(slot.Default, file.Identifier);
        }
    }

    private static readonly string Lan = "http://192.168.1.50:8188";

    [AvaloniaFact]
    public async Task Operations_and_model_files_show_every_compatible_weight_from_the_connected_loaders()
    {
        var previousLanguage = Locale.Language;
        Locale.Language = "ru";
        const string upscale = "4x_NMKD-Siax_200k.pth";
        const string mask = "alternate/portrait-mask.safetensors";
        using var handler = new Server();
        handler.Objects["UpscaleModelLoader"]!["input"]!["required"]!["model_name"] =
            new JsonArray(new JsonArray(upscale, "4x-UltraSharpV2.safetensors"), new JsonObject());
        handler.Objects["LoadBackgroundRemovalModel"]!["input"]!["required"]!["bg_removal_name"] =
            new JsonArray("COMBO", new JsonObject { ["options"] = new JsonArray("birefnet_v2_lite_dis5k_bf16.safetensors", mask) });
        using var http = new HttpClient(handler);
        var service = Service(http);
        var settings = new Settings { ComfyServerUrl = Lan };
        await service.TestConnectionAsync(TestContext.Current.CancellationToken);
        var owner = new Window { Width = 1280, Height = 900 };
        owner.Show();
        try
        {
            var pending = AiDialogs.SettingsDialog(owner, settings, service, page: 6, initialOperation: AiTaskKind.Upscale);
            var dialog = Assert.Single(owner.OwnedWindows);
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(),
                button => button.Name is "OperationRelight" or "OperationMatchToScene");
            var upscalePicker = Picker(AiTaskKind.Upscale);
            Assert.Contains(upscalePicker.Items.OfType<ComboBoxItem>(), header => !header.IsEnabled &&
                header.Content is TextBlock label && label.Text == Locale.T("ComfyUI server"));
            Assert.Contains(upscalePicker.Items.OfType<ImageModelChoice>(), choice => choice is { Identifier: upscale, Available: true });
            Assert.True(Assert.IsType<ImageModelChoice>(upscalePicker.SelectedItem).Available);
            Assert.DoesNotContain(upscalePicker.Items.OfType<ImageModelChoice>(), choice => choice.Name == "Topaz Upscale");
            Assert.True(Screenshots.Save(dialog, "studio-settings-operations-catalog"));
            upscalePicker.IsDropDownOpen = true;
            Assert.True(Screenshots.Save(dialog, "studio-settings-upscale-models-ru"));
            upscalePicker.IsDropDownOpen = false;
            var advanced = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.Name == "Advanced");
            advanced.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var reset = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.Name == "ResetEditingModels");
            Assert.True(reset.IsEffectivelyEnabled);
            Assert.Equal(advanced.TranslatePoint(new Point(0, advanced.Bounds.Height / 2), dialog)!.Value.Y,
                reset.TranslatePoint(new Point(0, reset.Bounds.Height / 2), dialog)!.Value.Y, precision: 1);
            Assert.Equal(Picker(AiTaskKind.ImageEdit).TranslatePoint(default, dialog)!.Value.X,
                reset.TranslatePoint(default, dialog)!.Value.X, precision: 1);
            reset.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(Screenshots.Save(dialog, "studio-settings-edit-defaults-ru"));
            var maskPicker = Picker(AiTaskKind.ObjectSelection);
            Assert.Contains(maskPicker.Items.OfType<ImageModelChoice>(), choice => choice is { Identifier: mask, Available: true });
            Assert.DoesNotContain(maskPicker.Items.OfType<ImageModelChoice>(), choice => choice.Route == ImageGenerationRoute.DirectApi);

            Assert.Single(dialog.GetVisualDescendants().OfType<StudioSettingsPages>()).SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            void Category(int index)
            {
                var button = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => b.Name == "ModelCategory" + index);
                Assert.True(button.IsEffectivelyEnabled);
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }
            Category(2);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == "portrait-mask");
            Category(1);
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == "portrait-mask");
            var exactFile = service.Engines.ModelFor(service.Engines.Find("composa-upscale")!, AiTaskKind.Upscale,
                new Dictionary<string, string>());
            var upscaleFile = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button =>
                button.Name == "Files_" + exactFile.SelectionKey);
            upscaleFile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(dialog.GetVisualDescendants().OfType<ComboBox>(), field => field.SelectedItem?.ToString() == upscale);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == Locale.T("Compatible operations"));
            Assert.True(Screenshots.Save(dialog, "studio-settings-model-files-catalog"));
            Assert.Empty(settings.ComfyModelsFor(Lan));
            dialog.Close(true);
            Assert.True(await pending);
            Assert.Contains(upscale, settings.ComfyModelsFor(Lan).Values);

            ComboBox Picker(AiTaskKind task) =>
                Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>(), combo => combo.Name == "DefaultModel" + task);
        }
        finally { owner.Close(); Locale.Language = previousLanguage; }
    }

    [AvaloniaFact]
    public async Task Workflow_visibility_and_file_selection_do_not_depend_on_weight_names()
    {
        const string main = "image/weights-a.safetensors";
        const string encoder = "Encoders/renamed-encoder.safetensors";
        const string int8 = "other-comfy/ideogram_4.6_int8_convrot.safetensors";
        const string lora = "Flux/Klein/lighting.safetensors";
        using var handler = new Server();
        handler.Objects["UNETLoader"]!["input"]!["required"]!["unet_name"] = new JsonArray(new JsonArray(int8), new JsonObject());
        handler.Folders["diffusion_models"] = [main];
        handler.Folders["text_encoders"] = [encoder];
        handler.Folders["vae"] = ["shared/flux2-vae.safetensors"];
        handler.Folders["loras"] = [lora, "Flux/Other/lighting.safetensors"];
        handler.Objects["LoraLoaderModelOnly"] = JsonNode.Parse("""{"input":{"required":{"lora_name":[["old-lighting.safetensors"],{}]}}}""");
        using var http = new HttpClient(handler);
        var service = Service(http);
        var ideogram = service.Engines.Find(IdeogramWorkflow.EngineId)!;
        foreach (var node in ideogram.RequiredNodeTypes)
            if (!handler.Objects.ContainsKey(node)) handler.Objects[node] = new JsonObject();
        await service.TestConnectionAsync(TestContext.Current.CancellationToken);
        var capabilities = service.ServerCapabilities!;
        Assert.Contains(lora, capabilities.ModelChoices["LoraLoaderModelOnly.lora_name"]);
        Assert.Contains("old-lighting.safetensors", capabilities.ModelChoices["LoraLoaderModelOnly.lora_name"]);
        Assert.Null(WorkflowModels.Resolve("lighting.safetensors", capabilities.ModelChoices["LoraLoaderModelOnly.lora_name"]));
        var flux = service.Engines.Find("flux2-klein-intel-xpu")!;
        var withLora = service.Engines.ReadWorkflow(flux, EngineCatalog.WorkflowFor(flux, AiTaskKind.GenerateImage));
        WorkflowExecution.Loras(withLora, flux, [new(lora)], capabilities);
        Assert.Equal(lora, withLora["composa_lora"]!["inputs"]!["lora_name"]!.GetValue<string>());

        var graph = service.Engines.ReadWorkflow(ideogram, ideogram.Workflow("image"));
        Assert.Contains(int8, capabilities.ModelChoices["UNETLoader.unet_name"]);
        Assert.Contains(main, capabilities.ModelChoices["UNETLoader.unet_name"]);
        WorkflowModels.ResolvePaths(graph, capabilities);
        Assert.Equal(int8, graph["unet"]!["inputs"]!["unet_name"]!.GetValue<string>());
        Assert.Equal("shared/flux2-vae.safetensors", graph["vae"]!["inputs"]!["vae_name"]!.GetValue<string>());

        var task = AiTaskKind.GenerateImage;
        var encoderSlot = Assert.Single(WorkflowModels.Slots(
            service.Engines.ReadWorkflow(ideogram, ideogram.Workflow("image")), ideogram.Id),
            slot => slot.Kind == EngineAssetKind.TextEncoder);
        var readyWithInt8 = service.OperationCompatibility(ideogram, task,
            new Dictionary<string, string> { [encoderSlot.Key] = encoder }, new());
        Assert.True(readyWithInt8.IsCompatible, string.Join(", ", readyWithInt8.Missing));

        var settings = new Settings { ComfyServerUrl = Lan };
        var int8Files = new Dictionary<string, string> { [encoderSlot.Key] = encoder };
        var int8Choice = ImageOperationModels.ComfyDefault(service.Engines, task, ideogram, int8Files, settings.Workflows, capabilities);
        Assert.Contains(ImageOperationModels.Choices(service, task, ideogram, int8Files, settings.Workflows, settings,
            connected: true, hasCredits: false, direct: [], current: int8Choice),
            choice => choice.Engine.Id == ideogram.Id && choice.SelectionKey == int8Choice!.SelectionKey);
        Assert.Empty(ImageOperationModels.Choices(service, task, ideogram, int8Files, settings.Workflows, settings,
            connected: false, hasCredits: false, direct: [], current: int8Choice));

        settings.AiTaskEngineIds[task.ToString()] = ideogram.Id;
        var owner = new Window { Width = 1280, Height = 900 };
        owner.Show();
        try
        {
            var pending = AiDialogs.SettingsDialog(owner, settings, service, page: 6, initialOperation: task);
            var dialog = Assert.Single(owner.OwnedWindows);
            Dispatcher.UIThread.RunJobs();
            ComboBox DefaultPicker() => Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>(),
                box => box.Name == "DefaultModel" + task);
            var picker = DefaultPicker();
            var choices = picker.Items.OfType<ImageModelChoice>().ToArray();
            Assert.DoesNotContain(choices, choice => choice.Engine.Id == ideogram.Id);
            Assert.Null(picker.SelectedItem);
            Assert.DoesNotContain(choices, choice => choice.Route is ImageGenerationRoute.LocalCodex or ImageGenerationRoute.RemoteCodex);

            var pages = Assert.Single(dialog.GetVisualDescendants().OfType<StudioSettingsPages>());
            pages.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            StackPanel Catalog() => Assert.Single(dialog.GetVisualDescendants().OfType<StackPanel>(), panel => panel.Name == "ModelCatalog");
            foreach (var category in new[] { 1, 2, 0 })
            {
                var previous = Catalog();
                dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ModelCategory" + category)
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.NotSame(previous, Catalog());
                Assert.NotEmpty(Catalog().Children);
            }
            var ideogramButton = Assert.Single(Catalog().GetVisualDescendants().OfType<Button>(), button =>
                button.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == ideogram.DisplayName));
            ideogramButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            SelectFile("Main model", main);
            SelectFile("Text encoder", encoder);
            Assert.True(Screenshots.Save(dialog, "studio-settings-model-groups"));

            void SelectFile(string label, string name)
            {
                var field = Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>(),
                    combo => AutomationProperties.GetName(combo) == Locale.T(label));
                field.SelectedItem = Assert.Single(field.Items, item => item?.ToString() == name);
                Dispatcher.UIThread.RunJobs();
            }
            pages.SelectedIndex = 6;
            Dispatcher.UIThread.RunJobs();
            picker = DefaultPicker();
            var available = Assert.Single(picker.Items.OfType<ImageModelChoice>(), choice => choice.Engine.Id == ideogram.Id);
            Assert.Equal(main, available.Identifier);
            Assert.True(available.Available);
            Assert.Same(available, picker.SelectedItem);
            dialog.Close(true);
            Assert.True(await pending);
            Assert.Equal(ideogram.Id, settings.EngineForTask(task));
        }
        finally { owner.Close(); }

        var savedFiles = settings.ComfyModelsFor(Lan);
        graph = service.Engines.ReadWorkflow(ideogram, ideogram.Workflow("image"));
        WorkflowModels.ApplyChoices(graph, ideogram.Id, savedFiles);
        WorkflowModels.ResolvePaths(graph, capabilities);
        Assert.Equal(main, graph["unet"]!["inputs"]!["unet_name"]!.GetValue<string>());
        Assert.Equal(encoder, graph["clip"]!["inputs"]!["clip_name"]!.GetValue<string>());

        var window = new MainWindow(null, url => new ComfyClient(url, http)) { Width = 1280, Height = 900 };
        window.Settings.ComfyServerUrl = Lan;
        window.Settings.AiTaskEngineIds[task.ToString()] = ideogram.Id;
        window.Settings.SetComfyModels(Lan, savedFiles);
        window.Show();
        try
        {
            window.AddSession(EditorSession.NewCanvas(160, 120));
            await window.AiTasks.TestConnectionAsync(TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();
            var dock = Assert.Single(window.GetVisualDescendants().OfType<Composa.App.Controls.SideDock>());
            var generation = dock.Section("AI Generation");
            dock.SetVisible(generation, true);
            Dispatcher.UIThread.RunJobs();
            var picker = Assert.Single(generation.Content.GetVisualDescendants().OfType<ComboBox>(),
                box => box.Name == "AiModelPicker" && box.IsEffectivelyVisible);
            Assert.Contains(picker.Items.OfType<ImageModelChoice>(), choice => choice.Available && choice.Engine.Id == ideogram.Id);

            handler.Objects.Remove("Ideogram4Scheduler");
            await window.AiTasks.TestConnectionAsync(TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(picker.Items.OfType<ImageModelChoice>(), choice => choice.Engine.Id == ideogram.Id);
            Assert.Null(picker.SelectedItem);
            Assert.False(picker.IsEffectivelyVisible);
            Assert.Equal(ideogram.Id, window.Settings.EngineForTask(task));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Model_files_replacement_reaches_the_submitted_factory_and_saved_graphs(bool imported)
    {
        const string renamed = "quantized/flux-2-klein-9b-fp8.safetensors";
        const AiTaskKind task = AiTaskKind.GenerateImage;
        using var transport = new AiVariantsTests.PromptCapture();
        var connection = new AiVariantsTests.Connection { Transport = transport,
            ModelChoices = new() { ["UNETLoader.unet_name"] = [renamed, "quantized/flux-2-klein-9b-fp16.safetensors"] } };
        var settings = new Settings { ComfyServerUrl = connection.Address.ToString() };
        var service = new AiTaskService(() => settings.ComfyServerUrl, Engines, _ => connection)
        { ModelSelections = settings.ComfyModelsFor, WorkflowSettings = () => settings.Workflows };
        var engine = service.Engines.Find("flux2-klein-intel-xpu")!;
        service.SelectedEngine = engine;
        foreach (var slot in service.Engines.ModelSlots(engine).Where(slot => slot.Kind is EngineAssetKind.TextEncoder or EngineAssetKind.Vae))
            connection.ModelChoices[slot.LoaderKey] = [slot.Default];
        SavedWorkflow? saved = null;
        if (imported)
        {
            saved = EditableWorkflows.Factory(service.Engines, engine, task) with { Name = "Previously saved Klein" };
            saved.Graph["model"]!["inputs"]!["unet_name"] = "old/previous-custom.safetensors";
            saved.Graph["sampler"]!["inputs"]!["steps"] = 13;
            settings.Workflows.Workflows["imported"] = saved;
            settings.Workflows.Assignments[task] = "imported";
        }
        await service.TestConnectionAsync(TestContext.Current.CancellationToken);
        var owner = new Window { Width = 1280, Height = 900 };
        owner.Show();
        try
        {
            var pending = AiDialogs.SettingsDialog(owner, settings, service, page: 1);
            if (pending.IsFaulted) await pending;
            var dialog = Assert.Single(owner.OwnedWindows);
            Dispatcher.UIThread.RunJobs();
            dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "Files_" + engine.Id)
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var picker = Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>(), field => AutomationProperties.GetName(field) == Locale.T("Main model"));
            picker.SelectedItem = Assert.Single(picker.Items, item => item?.ToString() == renamed);
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<TextBlock>(), label => label.IsEffectivelyVisible &&
                label.Text?.Contains("Unavailable file", StringComparison.Ordinal) == true);
            Assert.True(Screenshots.Save(dialog, "studio-settings-model-files"));
            dialog.Close(true);
            Assert.True(await pending);
        }
        finally { owner.Close(); }

        var compatible = service.OperationCompatibility(engine, task, settings.ComfyModelsFor(settings.ComfyServerUrl), new());
        Assert.True(compatible.IsCompatible, string.Join(", ", compatible.Missing));
        var session = EditorSession.NewCanvas(160, 120);
        await service.RunAsync(new EditorCommandService(session), new AiTaskRequest { Task = task, EngineId = engine.Id, Prompt = "A ceramic cube",
            Settings = new() { Width = 160, Height = 120, Seed = 123 } }, TestContext.Current.CancellationToken);
        var submitted = Assert.Single(transport.Prompts);
        Assert.Equal(renamed, submitted["model"]!["inputs"]!["unet_name"]!.GetValue<string>());
        if (saved != null)
        {
            Assert.Equal(13, submitted["sampler"]!["inputs"]!["steps"]!.GetValue<int>());
            Assert.Equal("old/previous-custom.safetensors", saved.Graph["model"]!["inputs"]!["unet_name"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("flux.safetensors", "shared/flux.safetensors", "shared/flux.safetensors")]
    [InlineData("shared\\flux.safetensors", "shared/flux.safetensors", "shared/flux.safetensors")]
    [InlineData("FLUX.SAFETENSORS", "shared/flux.safetensors", "shared/flux.safetensors")]
    [InlineData("old/flux.safetensors", "new/flux.safetensors", null)]
    [InlineData("flux.safetensors", "shared/other-flux.safetensors", null)]
    public void Paths_use_server_identifiers_and_never_substitute_a_different_model(string requested, string available, string? expected) =>
        Assert.Equal(expected, WorkflowModels.Resolve(requested, [available]));

    [Fact]
    public void Ambiguous_filenames_require_manual_choice()
    {
        string[] choices = ["a/flux.safetensors", "b/flux.safetensors"];
        Assert.Null(WorkflowModels.Resolve("flux.safetensors", choices));
        Assert.Equal(choices[1], WorkflowModels.Resolve(choices[1], choices));
    }

    [Fact]
    public void Shared_loaders_across_tasks_have_one_slot_but_different_loaders_do_not_collide()
    {
        var catalog = new EngineCatalog(Engines);
        var engine = Assert.Single(catalog.Profiles, profile => profile.Id == "flux2-klein-intel-xpu");
        var slots = catalog.ModelSlots(engine);
        Assert.Equal(3, slots.Count);
        Assert.Single(slots, slot => slot.Kind == EngineAssetKind.DiffusionModel);
        Assert.Single(slots, slot => slot.Kind == EngineAssetKind.TextEncoder);
        Assert.Single(slots, slot => slot.NodeId == "model");
        Assert.Equal(slots.Count, slots.Select(slot => slot.Key).Distinct().Count());
    }

    [Fact]
    public void The_workflow_title_stays_visible_with_any_selected_filename()
    {
        var catalog = new EngineCatalog(Engines);
        var engine = Assert.Single(catalog.Profiles, profile => profile.Id == "flux2-klein-intel-xpu");
        var slot = Assert.Single(catalog.ModelSlots(engine), slot => slot.Kind == EngineAssetKind.DiffusionModel);
        var choices = new Dictionary<string, string> { [slot.Key] = "shared/flux-2-klein-9b-int8-convrot.safetensors" };

        foreach (var task in new[] { AiTaskKind.GenerateImage, AiTaskKind.ImageEdit, AiTaskKind.GenerativeFill })
        {
            var model = catalog.ModelFor(engine, task, choices);
            Assert.Equal("FLUX 2 Image Klein 9B", model.Name);
            Assert.Equal(choices[slot.Key], model.Identifier);
            Assert.Equal("server:" + choices[slot.Key], model.ModelKey);
        }

        choices[slot.Key] = "shared/flux-2-klein-4b-fp8.safetensors";
        Assert.Equal("FLUX 2 Image Klein 9B", catalog.ModelFor(engine, AiTaskKind.GenerateImage, choices).Name);
    }

    [Fact]
    public void Settings_round_trip_preserves_subfolders_and_isolates_normalized_servers()
    {
        var settings = new Settings();
        settings.SetComfyModels(Lan + "/", new Dictionary<string, string> { ["slot"] = "shared/flux.safetensors" });
        settings.SetComfyModels("http://192.168.1.51:8188", new Dictionary<string, string> { ["slot"] = "other/flux.safetensors" });
        var loaded = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(settings))!;
        Assert.Equal("shared/flux.safetensors", loaded.ComfyModelsFor(Lan)["slot"]);
        Assert.Equal("other/flux.safetensors", loaded.ComfyModelsFor("http://192.168.1.51:8188/")["slot"]);
        Assert.Empty(loaded.ComfyModelsFor("http://127.0.0.1:8188"));
    }

    [Fact]
    public void Legacy_upscaler_migrates_only_to_the_configured_endpoint_without_overwriting_choices()
    {
        var settings = new Settings { AiUpscalerModel = "4x_NMKD-Siax_200k.pth" };
        var catalog = new EngineCatalog(Engines);
        var slots = catalog.ModelSlots(catalog.Find("composa-upscale")!);
        var slot = Assert.Single(slots, slot => slot.Kind == EngineAssetKind.Upscaler);
        settings.MigrateComfyUpscaler(Lan, slots);
        Assert.Equal("4x_NMKD-Siax_200k.pth", settings.ComfyModelsFor(Lan)[slot.Key]);
        Assert.Empty(settings.ComfyModelsFor("http://192.168.1.51:8188"));
        settings.SetComfyModels(Lan, new Dictionary<string, string> { [slot.Key] = "shared/upscaler.pth" });
        settings.MigrateComfyUpscaler(Lan, slots);
        Assert.Equal("shared/upscaler.pth", settings.ComfyModelsFor(Lan)[slot.Key]);
    }

    [Theory]
    [InlineData("shared/flux-2-klein-9b_int8_convrot.safetensors")]
    [InlineData("shared/flux-2-klein-9b-int8-convrot.safetensors")]
    public async Task Subfolder_models_satisfy_the_pack_without_any_client_files(string model)
    {
        using var handler = new Server();
        handler.Objects["UNETLoader"]!["input"]!["required"]!["unet_name"] = new JsonArray(new JsonArray(model), new JsonObject());
        using var http = new HttpClient(handler);
        var service = Service(http);
        var compatibility = await service.TestConnectionAsync(TestContext.Current.CancellationToken);
        Assert.True(compatibility!.IsCompatible, string.Join(", ", compatibility.Missing));
        Assert.Equal(Lan, service.ConnectedServerUrl);
        Assert.All(handler.Requests, request => Assert.Equal("192.168.1.50", request.Host));
        Assert.Contains(model, service.ServerCapabilities!.ModelChoices["UNETLoader.unet_name"]);
    }

    [Fact]
    public async Task Manual_replacements_update_compatibility_and_the_submitted_graph()
    {
        using var handler = new Server();
        handler.Objects["UNETLoader"]!["input"]!["required"]!["unet_name"] = new JsonArray(new JsonArray("shared/my-klein.safetensors"), new JsonObject());
        using var http = new HttpClient(handler);
        var settings = new Settings();
        var service = Service(http);
        service.ModelSelections = settings.ComfyModelsFor;
        var engine = service.SelectedEngine!;
        var slot = Assert.Single(service.Engines.ModelSlots(engine), slot => slot.Kind == EngineAssetKind.DiffusionModel);
        var before = await service.TestConnectionAsync(TestContext.Current.CancellationToken);
        Assert.False(before!.IsCompatible);
        settings.SetComfyModels(Lan, new Dictionary<string, string> { [slot.Key] = "shared/my-klein.safetensors" });
        Assert.True(service.Compatibility(engine, settings.ComfyModelsFor(Lan)).IsCompatible);
        var binding = engine.Binding(AiTaskKind.GenerateImage)!;
        var graph = service.Engines.ReadWorkflow(engine, engine.Workflow(binding.Workflow));
        WorkflowModels.ApplyChoices(graph, engine.Id, settings.ComfyModelsFor(Lan));
        graph = WorkflowBinder.Bind(graph, binding, new Dictionary<string, object?> { ["prompt"] = "red cube", ["seed"] = 3 });
        WorkflowModels.ResolvePaths(graph, service.ServerCapabilities!);
        Assert.True(EngineCompatibility.CheckWorkflow(graph, service.ServerCapabilities!).IsCompatible);
        using var client = new ComfyClient(Lan, http);
        await client.SubmitAsync(graph, Guid.NewGuid(), TestContext.Current.CancellationToken);
        Assert.Equal("shared/my-klein.safetensors", handler.Submitted!["model"]!["inputs"]!["unet_name"]!.GetValue<string>());
        Assert.Equal("shared/qwen_3_8b_fp8mixed.safetensors", handler.Submitted["clip"]!["inputs"]!["clip_name"]!.GetValue<string>());
        Assert.Equal("red cube", handler.Submitted["prompt"]!["inputs"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Explicit_script_model_overrides_the_saved_upscaler()
    {
        using var handler = new Server();
        using var http = new HttpClient(handler);
        var service = Service(http);
        await service.TestConnectionAsync(TestContext.Current.CancellationToken);
        var engine = service.Engines.Find("composa-upscale")!;
        var binding = engine.Binding(AiTaskKind.Upscale)!;
        var graph = service.Engines.ReadWorkflow(engine, engine.Workflow(binding.Workflow));
        var slot = Assert.Single(WorkflowModels.Slots(graph, engine.Id));
        WorkflowModels.ApplyChoices(graph, engine.Id, new Dictionary<string, string> { [slot.Key] = "shared/4x-UltraSharpV2.safetensors" });
        graph = WorkflowBinder.Bind(graph, binding, new Dictionary<string, object?> { ["upscaleModel"] = "4x_NMKD-Siax_200k.pth" });
        WorkflowModels.ResolvePaths(graph, service.ServerCapabilities!);
        Assert.Equal("4x_NMKD-Siax_200k.pth", graph["model"]!["inputs"]!["model_name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Missing_saved_model_fails_before_upload_or_generation_and_does_not_edit()
    {
        using var handler = new Server();
        using var http = new HttpClient(handler);
        var service = Service(http);
        service.SelectedEngine = service.Engines.Find("composa-upscale");
        var slot = Assert.Single(service.Engines.ModelSlots(service.SelectedEngine!), slot => slot.Kind == EngineAssetKind.Upscaler);
        service.ModelSelections = _ => new Dictionary<string, string> { [slot.Key] = "missing/upscale.pth" };
        var session = EditorSession.NewCanvas(40, 30);
        var history = session.History.Count;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunAsync(new EditorCommandService(session),
            new AiTaskRequest { Task = AiTaskKind.Upscale }, TestContext.Current.CancellationToken));
        Assert.Contains("missing/upscale.pth", error.Message);
        Assert.Contains("ComfyUI Settings", error.Message);
        Assert.DoesNotContain(handler.Requests, request => request.Path == "/upload/image" || request.Path == "/prompt");
        Assert.Equal(history, session.History.Count);
        Assert.Equal((40, 30), (session.Document.Width, session.Document.Height));
        Assert.Equal(AiOperationStatus.Failed, service.Operation!.Status);
    }

    [Fact]
    public async Task Failed_refresh_clears_previous_server_capabilities()
    {
        using var handler = new Server();
        using var http = new HttpClient(handler);
        var service = Service(http);
        await service.TestConnectionAsync(TestContext.Current.CancellationToken);
        handler.Fail = true;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.TestConnectionAsync(TestContext.Current.CancellationToken,
            "http://192.168.1.51:8188"));
        Assert.Contains("192.168.1.51", error.Message);
        Assert.Null(service.ConnectedServerUrl);
        Assert.Null(service.ServerCapabilities);
        Assert.Null(service.ServerInfo);
        Assert.Equal(ComfyConnectionState.Error, service.ConnectionState);
    }

    [Fact]
    public async Task Late_response_from_previous_server_cannot_replace_new_connection()
    {
        using var handler = new Server();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.BeforeSend = async (request, cancellation) =>
        {
            if (request.RequestUri!.Host == "192.168.1.50" && request.RequestUri.AbsolutePath == "/object_info")
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellation);
            }
        };
        using var http = new HttpClient(handler);
        var service = Service(http);
        var first = service.TestConnectionAsync(TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            await service.TestConnectionAsync(TestContext.Current.CancellationToken, "http://192.168.1.51:8188");
        }
        finally { release.TrySetResult(); }
        Assert.Null(await first);
        Assert.Equal("http://192.168.1.51:8188", service.ConnectedServerUrl);
        Assert.Equal(ComfyConnectionState.Connected, service.ConnectionState);
    }

    [AvaloniaFact]
    public async Task Complete_settings_dialog_fits_window_and_has_scrollable_model_choices()
    {
        using var handler = new Server();
        using var http = new HttpClient(handler);
        var service = Service(http);
        await service.TestConnectionAsync(TestContext.Current.CancellationToken);
        var settings = new Settings { ComfyServerUrl = Lan };
        var owner = new Window { Width = 800, Height = 740 };
        owner.Show();
        var task = AiDialogs.SettingsDialog(owner, settings, service);
        var dialog = Assert.Single(owner.OwnedWindows);
        try
        {
            Dispatcher.UIThread.RunJobs();
            var screen = owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary;
            var availableHeight = (screen?.WorkingArea.Height ?? 960) / (screen?.Scaling ?? 1);
            Assert.Equal(Math.Min(1000, availableHeight - 54), dialog.Bounds.Height, precision: 1);
            var tabs = Assert.Single(dialog.GetVisualDescendants().OfType<StudioSettingsPages>());
            tabs.SelectedIndex = 1; Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(dialog.GetVisualDescendants().OfType<ComfyModelPicker>());
            dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "Files_flux2-klein-intel-xpu")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Single(dialog.GetVisualDescendants().OfType<ComfyModelPicker>());
            Assert.True(Screenshots.Save(dialog, "comfy-complete-settings"));
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, Locale.T("Workflows")));
        }
        finally { dialog.Close(false); owner.Close(); }
        Assert.False(await task);
        Assert.Empty(settings.ComfyModelSelections);
    }

    [Fact]
    public void A_new_checkpoint_does_not_invalidate_the_previously_assigned_workflow()
    {
        var service = new AiTaskService(() => Lan, Engines);
        var pack = service.Engines.Find("flux2-klein-intel-xpu")!;
        const AiTaskKind task = AiTaskKind.GenerativeFill;
        var graph = service.Engines.ReadWorkflow(pack, EngineCatalog.WorkflowFor(pack, task));
        var slot = Assert.Single(WorkflowModels.Slots(graph, pack.Id), item => item.Kind == EngineAssetKind.DiffusionModel);
        const string alternate = "local/flux-2-klein-9b-fp8.safetensors";
        Assert.Null(WorkflowModels.ResolveSlot(slot, slot.Default, [alternate, "flux-2-klein-4b-fp8.safetensors"]));
        Assert.Null(WorkflowModels.ResolveSlot(slot, slot.Default, [alternate, "flux-2-klein-9b-fp16.safetensors"]));
        service.EngineIdForTask = _ => pack.Id;
        service.ModelKeyForTask = _ => service.Engines.ModelFor(pack, task, new Dictionary<string, string>()).ModelKey;
        service.ModelSelections = _ => new Dictionary<string, string> { [slot.Key] = alternate };
        Assert.Same(pack, service.EngineFor(task));
        WorkflowModels.ApplyChoices(graph, pack.Id, service.ModelSelections(Lan));
        Assert.Equal(alternate, graph[slot.NodeId]!["inputs"]![slot.Input]!.GetValue<string>());
    }

    [AvaloniaFact]
    public void Workflow_editor_preserves_the_previous_graph_on_error_and_restores_the_factory_route()
    {
        var draft = new WorkflowPreferences();
        var page = new WorkflowSettingsPage(draft, new EngineCatalog(Engines), () => new Dictionary<string, string>(), () => null);
        var window = new Window { Content = new ScrollViewer { Content = page.Content }, Width = 650, Height = 500 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var chooser = page.Content.GetVisualDescendants().OfType<ComboBox>().Single(box => box.Name == "WorkflowPicker");
            var json = page.Content.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "WorkflowJson");
            var status = page.Content.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Name == "WorkflowStatus");
            const AiTaskKind task = AiTaskKind.GenerateImage;
            var id = WorkflowPreferences.FactoryId("flux2-klein-intel-xpu", task);
            chooser.SelectedItem = chooser.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, id));
            var factoryJson = json.Text!;
            var graph = EditableWorkflows.Parse(factoryJson);
            graph["sampler"]!["inputs"]!["steps"] = 12;
            json.Text = graph.ToJsonString();
            Click("Save workflow");
            var saved = draft.Workflows[id];
            Assert.Equal(12, saved.Graph["sampler"]!["inputs"]!["steps"]!.GetValue<int>());
            json.Text = "{ invalid";
            Click("Save workflow");
            Assert.Same(saved, draft.Workflows[id]);
            Assert.Contains("Fix the JSON syntax", status.Text);

            json.Text = graph.ToJsonString();
            Click("Duplicate");
            Assert.Equal(2, draft.Workflows.Count);
            Assert.Contains(draft.Workflows.Values, workflow => workflow.Name.EndsWith("Copy", StringComparison.Ordinal));
            Assert.Throws<InvalidDataException>(() => page.Import("Layout", """{"nodes": []}"""));
            Assert.Equal(2, draft.Workflows.Count);
            page.Import("Imported", factoryJson);
            Assert.Equal(3, draft.Workflows.Count);
            var fill = page.Content.GetVisualDescendants().OfType<ComboBox>().Single(box => box.Name == "WorkflowForGenerativeFill");
            fill.SelectedItem = fill.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Content, "Imported"));
            Assert.Empty(draft.Assignments);
            Assert.Contains("Bind Prompt", status.Text);
            page.Content.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "WorkflowBindingNode").Text = "prompt";
            page.Content.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "WorkflowBindingInput").Text = "text";
            Click("Add binding");
            Click("Save workflow");
            var generate = page.Content.GetVisualDescendants().OfType<ComboBox>().Single(box => box.Name == "WorkflowForGenerateImage");
            generate.SelectedItem = generate.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Content, "Imported"));
            Assert.Equal("Imported", draft.Active(task, "flux2-klein-intel-xpu")!.Name);
            Click("Remove binding");
            Click("Save workflow");
            Assert.Contains("Bind Prompt", status.Text);
            Assert.Contains("prompt", draft.Active(task, "flux2-klein-intel-xpu")!.Bindings.Keys);
            generate.SelectedIndex = 0;

            chooser.SelectedItem = chooser.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, id));
            Click("Restore factory");
            Assert.Null(draft.Active(task, "flux2-klein-intel-xpu"));
            Assert.Equal(factoryJson, json.Text);
        }
        finally { window.Close(); }

        void Click(string label) => page.Content.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, label))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    }

    [AvaloniaFact]
    public void Editing_a_shared_workflow_from_one_operation_preserves_the_other_operations_graph()
    {
        var catalog = new EngineCatalog(Engines);
        var engine = catalog.Find("flux2-klein-intel-xpu")!;
        var shared = EditableWorkflows.Factory(catalog, engine, AiTaskKind.ImageEdit);
        var draft = new WorkflowPreferences
        {
            Workflows = new() { ["shared"] = shared },
            Assignments = new() { [AiTaskKind.ImageEdit] = "shared", [AiTaskKind.GenerateImage] = "shared" }
        };
        var page = new WorkflowSettingsPage(draft, catalog, () => new Dictionary<string, string>(), () => null);
        var window = new Window { Content = page.Content };
        window.Show();
        try
        {
            page.Open("shared", AiTaskKind.ImageEdit);
            Dispatcher.UIThread.RunJobs();
            page.Content.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "WorkflowName").Text = "Image editing only";
            page.Content.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "SaveWorkflow")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("shared", draft.Assignments[AiTaskKind.GenerateImage]);
            Assert.Same(shared, draft.Active(AiTaskKind.GenerateImage, engine.Id));
            Assert.Equal("Image editing only", draft.Active(AiTaskKind.ImageEdit, engine.Id)?.Name);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Ideogram_picker_maps_the_optional_loader_without_requiring_it_for_base_installation()
    {
        using var handler = new Server();
        handler.Objects["LoraLoader"] = JsonNode.Parse("""{"input":{"required":{"lora_name":[["studio/custom-magic.safetensors"],{}]}}}""");
        using var http = new HttpClient(handler);
        var service = Service(http);
        await service.TestConnectionAsync(TestContext.Current.CancellationToken);
        var engine = service.Engines.Find(IdeogramWorkflow.EngineId)!;
        var settings = new Settings();
        var picker = new ComfyModelPicker(settings, service, () => Lan) { WizardLayout = true };
        picker.ShowFilesFor(engine, null);
        Assert.DoesNotContain(IdeogramWorkflow.MagicPromptSlot, ComfyModelPicker.FileSlots(service.Engines, engine, null));
        var combo = Assert.Single(picker.GetLogicalDescendants().OfType<ComboBox>(),
            c => AutomationProperties.GetName(c) == Locale.T("LoRA · only for Magic Prompt"));
        Assert.StartsWith(Locale.T("Unavailable"), combo.SelectedItem?.ToString());
        Assert.True(combo.IsEnabled);
        const string file = "studio/custom-magic.safetensors";
        combo.SelectedItem = Assert.Single(combo.Items, item => item?.ToString() == file);
        picker.Save();
        var choices = settings.ComfyModelsFor(Lan);
        Assert.Equal(file, choices[IdeogramWorkflow.MagicPromptSlot.Key]);
        var graph = service.Engines.ReadWorkflow(engine, EngineCatalog.WorkflowFor(engine, AiTaskKind.GenerateImage));
        IdeogramWorkflow.Bind(graph, new Dictionary<string, string>(), "Orchids", 1, 512, 512, magicPrompt: true, modelFiles: choices);
        Assert.Equal(file, graph["magicPromptLora"]!["inputs"]!["lora_name"]!.GetValue<string>());
    }

    [AvaloniaFact]
    public async Task Picker_saves_only_on_accept_and_never_shows_another_servers_model_list()
    {
        using var handler = new Server();
        handler.Objects["UNETLoader"]!["input"]!["required"]!["unet_name"] = new JsonArray(
            new JsonArray("shared/flux-2-klein-9b_int8_convrot.safetensors", "shared/my-klein.safetensors", "flux-2-klein-4b-fp8.safetensors"),
            new JsonObject());
        using var http = new HttpClient(handler);
        var service = Service(http);
        await service.TestConnectionAsync(TestContext.Current.CancellationToken);
        var settings = new Settings();
        var address = Lan;
        var picker = new ComfyModelPicker(settings, service, () => address);
        var window = new DialogWindow("ComfyUI models", new ScrollViewer { Content = picker, MaxHeight = 620 });
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var combos = FileCombos();
            Assert.Equal(3, combos.Length);
            Assert.All(combos, combo => Assert.True(combo.IsEnabled));
            Assert.StartsWith("shared/flux-2-klein-9b_int8_convrot.safetensors", combos[0].SelectedItem?.ToString());
            Assert.Contains(combos[0].Items, item => item?.ToString() == "flux-2-klein-4b-fp8.safetensors");
            var selected = combos[0].Items.Cast<object>().Single(item => item.ToString() == "shared/my-klein.safetensors");
            combos[0].SelectedItem = selected;
            Assert.Empty(settings.ComfyModelSelections); // Closing without Save is Cancel.
            Assert.Contains("shared/my-klein.safetensors", picker.Choices(Lan).Values);
            Assert.True(Screenshots.Save(window, "comfy-server-model-picker"));
            address = "http://192.168.1.51:8188";
            picker.Refresh();
            Assert.All(FileCombos(), combo => Assert.False(combo.IsEnabled));
            Assert.Empty(picker.Choices(address));
            picker.Save();
            Assert.Contains("shared/my-klein.safetensors", settings.ComfyModelsFor(Lan).Values);
            Assert.Empty(settings.ComfyModelsFor(address));

            ComboBox[] FileCombos() => picker.GetLogicalDescendants().OfType<ComboBox>()
                .Where(combo => AutomationProperties.GetName(combo) != Locale.T("Connection")).ToArray();
        }
        finally { window.Close(); }
    }

    private static AiTaskService Service(HttpClient http) => new(() => Lan, Engines, url => new ComfyClient(url, http));

    [AvaloniaFact]
    public async Task Object_tool_lists_installed_BiRefNet_variants_and_routes_the_chosen_server_identifier()
    {
        using var handler = new Server();
        handler.Objects["LoadBackgroundRemovalModel"]!["input"]!["required"]!["bg_removal_name"] =
            new JsonArray(new JsonArray("birefnet.safetensors", "shared/birefnet-hr.safetensors", "birefnet-matting.safetensors", "isnet-general.safetensors"), new JsonObject());
        using var http = new HttpClient(handler);
        var window = new MainWindow(null, url => new ComfyClient(url, http)); window.Settings.CheckForUpdates = false;
        window.Settings.ComfyServerUrl = Lan; window.Show();
        window.AddSession(EditorSession.NewCanvas(600, 400)); window.SelectTool(Tool.ObjectSelectionAi);
        await window.AiTasks.TestConnectionAsync(TestContext.Current.CancellationToken); Dispatcher.UIThread.RunJobs();
        ComboBox Menu() => window.GetLogicalDescendants().OfType<ComboBox>().Single(c => c.Name == "ObjectSelectionModel");
        Assert.Contains("birefnet.safetensors · ComfyUI", Menu().Items.Cast<string>());
        Assert.Contains("shared/birefnet-hr.safetensors · ComfyUI", Menu().Items.Cast<string>());
        Assert.Contains("birefnet-matting.safetensors · ComfyUI", Menu().Items.Cast<string>());
        Assert.Equal("Automatic · Local", Menu().SelectedItem);
        Assert.Contains("Quick outline · Local", Menu().Items.Cast<string>());
        Assert.DoesNotContain("rembg · CLI", Menu().Items.Cast<string>());
        Assert.DoesNotContain("BiRefNet · fal API", Menu().Items.Cast<string>());
        Assert.Contains("isnet-general.safetensors · ComfyUI", Menu().Items.Cast<string>());
        Assert.Equal(6, Menu().Items.Count);
        Assert.DoesNotContain("ComfyUI", Menu().Items.Cast<string>());
        Menu().SelectedItem = "shared/birefnet-hr.safetensors · ComfyUI";
        Assert.Equal(ObjectSelectionSource.ComfyUI, window.Settings.ObjectSelectionModel);
        var engine = window.AiTasks.EngineFor(AiTaskKind.ObjectSelection)!;
        var graph = window.AiTasks.Engines.ReadWorkflow(engine, engine.Workflow(engine.Binding(AiTaskKind.ObjectSelection)!.Workflow));
        WorkflowModels.ApplyChoices(graph, engine.Id, window.Settings.ComfyModelsFor(Lan));
        Assert.Equal("shared/birefnet-hr.safetensors", graph["model"]!["inputs"]!["bg_removal_name"]!.GetValue<string>());
        Menu().SelectedItem = "Automatic · Local";
        Assert.Equal(ImageGenerationRoute.BuiltIn, window.Settings.ImageRouteFor(AiTaskKind.SelectSubject));
        Assert.Equal("shared/birefnet-hr.safetensors", window.Settings.ObjectSelectionComfyModel);
        Menu().SelectedItem = "shared/birefnet-hr.safetensors · ComfyUI";
        Screenshots.Save(window, "object-model-variants");
        window.Settings.ComfyServerUrl = "http://192.168.1.51:8188";
        window.SelectTool(Tool.Wand); window.SelectTool(Tool.ObjectSelectionAi);
        Assert.DoesNotContain(Menu().Items.Cast<string>(), name => name.Contains("ComfyUI"));
        Assert.Empty(window.Settings.ComfyModelsFor(window.Settings.ComfyServerUrl));
        window.Close();
    }

    private sealed class Server : HttpMessageHandler
    {
        public JsonObject Objects { get; } = new();
        public Dictionary<string, string[]> Folders { get; } = [];
        public List<(string Host, string Path)> Requests { get; } = [];
        public JsonObject? Submitted { get; private set; }
        public bool Fail { get; set; }
        public Func<HttpRequestMessage, CancellationToken, Task>? BeforeSend { get; set; }

        public Server()
        {
            var catalog = new EngineCatalog(Engines);
            foreach (var engine in catalog.Profiles.Where(p => p.Id is "flux2-klein-intel-xpu" or "composa-upscale" or "composa-selection"))
            foreach (var workflow in engine.Workflows)
            {
                var graph = catalog.ReadWorkflow(engine, workflow);
                foreach (var (_, node) in graph)
                    if (node?["class_type"]?.GetValue<string>() is { } type && !Objects.ContainsKey(type)) Objects[type] = new JsonObject();
                foreach (var slot in WorkflowModels.Slots(graph, engine.Id))
                {
                    var node = Objects[slot.NodeType]!.AsObject();
                    if (node["input"] == null) node["input"] = new JsonObject { ["required"] = new JsonObject() };
                    var choices = new JsonArray("shared/" + slot.Default);
                    if (slot.Kind == EngineAssetKind.Upscaler) choices.Add("4x_NMKD-Siax_200k.pth");
                    node["input"]!["required"]![slot.Input] = new JsonArray(choices, new JsonObject());
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.Host, request.RequestUri.AbsolutePath));
            if (BeforeSend != null) await BeforeSend(request, cancellationToken);
            if (Fail) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("Server offline") };
            string body;
            switch (request.RequestUri.AbsolutePath)
            {
                case "/system_stats": body = """{"system":{"comfyui_version":"0.99"},"devices":[]}"""; break;
                case "/object_info": body = Objects.ToJsonString(); break;
                case "/prompt":
                    Submitted = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!["prompt"]!.AsObject();
                    body = """{"prompt_id":"test-prompt"}"""; break;
                default:
                    const string models = "/models/";
                    var path = request.RequestUri.AbsolutePath;
                    body = path.StartsWith(models, StringComparison.Ordinal) && Folders.TryGetValue(path[models.Length..], out var files)
                        ? JsonSerializer.Serialize(files) : "{}";
                    break;
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
