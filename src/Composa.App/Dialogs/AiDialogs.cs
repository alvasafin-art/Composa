using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Composa.AI;
using Composa.App.AI;
using SkiaSharp;
using Composa.Model;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

public sealed record AiPromptResult(string Prompt, int Width, int Height, long Seed, string? EngineId = null, int Variants = 1);

public static partial class AiDialogs
{
    private sealed record ModelFileProfile(EngineProfile Engine, AiTaskKind? Tool, string Name, ImageModelChoice? File = null, string? DeliveryKey = null);

    private static Border Section(string title, params Control[] controls) => new()
    {
        Background = Palette.Panel, CornerRadius = Palette.SettingsCardRadius, Padding = new Thickness(10),
        Child = Ui.Column(8, new Control[] { Ui.Label(Locale.T(title), weight: Avalonia.Media.FontWeight.SemiBold) }.Concat(controls).ToArray())
    };
    public static async Task<IReadOnlyList<string>?> LayerTags(Window owner, Layer layer, Settings settings)
    {
        var box = new TextBox { Text = string.Join(", ", layer.Tags.Order()), Width = 390, PlaceholderText = Locale.T("title, product, hero-image") };
        var suggestions = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var tag in Composa.Model.LayerTags.Standard.Concat(settings.CustomLayerTags).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var button = Ui.TextButton(tag, () =>
            {
                var values = (box.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                if (!values.Contains(tag, StringComparer.OrdinalIgnoreCase)) values.Add(tag);
                box.Text = string.Join(", ", values);
                box.CaretIndex = box.Text.Length;
            }, translate: false);
            button.MinWidth = 0;
            button.Margin = new Thickness(0, 0, 5, 5);
            suggestions.Children.Add(button);
        }
        var note = Ui.Label(Locale.T("Tags are optional metadata for templates, scripts and the future Assistant."), Palette.Secondary);
        note.MaxWidth = 390;
        note.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var dialog = new DialogWindow("Layer Tags", Ui.Column(10, box, suggestions, note));
        dialog.Opened += (_, _) => box.Focus();
        if (!await dialog.Ask(owner)) return null;
        var tags = (box.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Composa.Model.LayerTags.Normalize).Where(tag => tag != null).Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var tag in tags.Except(Composa.Model.LayerTags.Standard, StringComparer.OrdinalIgnoreCase))
            if (!settings.CustomLayerTags.Contains(tag, StringComparer.OrdinalIgnoreCase)) settings.CustomLayerTags.Add(tag);
        settings.Save();
        return tags;
    }

    internal static Button EnhanceButton(TextBox prompt, Settings settings, AiTaskService service, Func<AiTaskKind> operation,
        Func<EngineProfile?> engine, Func<int> referenceCount)
    {
        var button = AiGenerationControls.IconAction(Icons.EnhancePrompt, "AiEnhancePrompt", "Enhance prompt", () => { });
        string ProviderHint() => "Enhance prompt · " + AiTaskService.Providers.GetValueOrDefault(settings.EffectiveEnhancerProvider());
        var label = ProviderHint();

        Locale.Tip(button, label);
        Avalonia.Automation.AutomationProperties.SetName(button, label);
        var promptSettings = new MenuItem { Header = Locale.T("Prompt enhancer") };
        promptSettings.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(button) is MainWindow window)
                await window.ShowAiSettings(2, operation: operation());
        };
        button.ContextMenu = new ContextMenu { Items = { promptSettings } };
        CancellationTokenSource? running = null;
        void RefreshButton() => button.IsEnabled = running != null || prompt.IsEnabled;
        button.DetachedFromVisualTree += (_, _) =>
        {
            if (running is not { } pending) return;
            // A switch between the dock and canvas reattaches this same editor during layout.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(running, pending) && TopLevel.GetTopLevel(button) == null) pending.Cancel();
            });
        };
        prompt.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty || e.Property == InputElement.IsEnabledProperty) RefreshButton(); };
        RefreshButton();
        button.Click += async (_, _) =>
        {
            if (running != null) { running.Cancel(); return; }
            if (string.IsNullOrWhiteSpace(prompt.Text)) { prompt.Focus(); return; }
            if (engine() is not { } selected || prompt.Text is not { Length: > 0 } original) return;
            var task = operation();
            var references = referenceCount();
            using var request = new CancellationTokenSource();
            running = request;
            var started = System.Diagnostics.Stopwatch.StartNew();
            void Progress()
            {
                var tip = $"Stop waiting · {started.Elapsed:m\\:ss}. A submitted server request may still be billed.";
                Locale.Tip(button, tip);
                Avalonia.Automation.AutomationProperties.SetName(button, tip);
            }
            var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) => Progress();
            AiGenerationControls.ShowBusy(button, true); Progress(); timer.Start(); RefreshButton();
            try
            {
                var enhanced = await service.EnhanceAsync(settings, selected, task, original, request.Token, referenceCount: references);
                request.Token.ThrowIfCancellationRequested();
                if (TopLevel.GetTopLevel(button) != null && prompt.Text == original && engine() is { } current &&
                    current.Id == selected.Id && current.ApiModel == selected.ApiModel && operation() == task && referenceCount() == references)
                {
                    prompt.SelectAll();
                    prompt.SelectedText = enhanced;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (TopLevel.GetTopLevel(button) is Window window) await Prompts.Alert(window, "Enhance prompt", error.Message);
            }
            finally
            {
                timer.Stop(); running = null; AiGenerationControls.ShowBusy(button, false);
                Locale.Tip(button, ProviderHint());
                Avalonia.Automation.AutomationProperties.SetName(button, ProviderHint());
                RefreshButton();
            }
        };
        return button;
    }

    internal const int GenerationsPageIndex = 12;

    public static async Task<bool> SettingsDialog(Window owner, Settings settings, AiTaskService service, int page = 0,
        string? focusField = null, AiTaskKind? initialOperation = null, bool firstRun = false, Action? firstRunBack = null)
    {
        const string contextPaddingLabel = "Selection context padding";
        var live = service;
        service = live.SettingsPreview();
        using var lifetime = new CancellationTokenSource();
        DialogWindow? settingsDialog = null;
        bool restartSetup = false, launchSetup = false;
        var showContext = new Controls.EditorSwitch { Content = Locale.T("Show AI context bounds after selection"), IsChecked = settings.AiShowContextBounds };
        var contextPercent = Ui.Number(settings.AiSelectionContextPercent, AutomaticAiMask.MinimumContextPercent,
            AutomaticAiMask.MaximumContextPercent, _ => { }, step: 5, width: 130);
        contextPercent.Name = "AiSelectionContextPercent";
        contextPercent.CornerRadius = Palette.FieldRadius;
        contextPercent.Padding = GenerationCapsulePadding;
        contextPercent.VerticalAlignment = VerticalAlignment.Center;
        Avalonia.Automation.AutomationProperties.SetName(contextPercent, Locale.T(contextPaddingLabel));
        var resetContext = Ui.TextButton("Reset padding", () => contextPercent.Value = AutomaticAiMask.DefaultContextPercent);
        resetContext.CornerRadius = Palette.Capsule;
        resetContext.Padding = new Thickness(12, 4);
        resetContext.VerticalAlignment = VerticalAlignment.Center;
        var referenceSize = settings.AiReferenceMegapixels;
        var execution = settings.AiVariantMode;
        var referencePicker = Ui.Combo(GenerationSizes, referenceSize is { } size ? ClosestMegapixels(size) : null,
            GenerationSizeLabel, value => referenceSize = value, 280);
        referencePicker.Name = "AiReferenceResolution";
        referencePicker.HorizontalAlignment = HorizontalAlignment.Left;
        var executionPicker = Ui.Combo(Enum.GetValues<AiVariantMode>(), execution,
            value => value == AiVariantMode.Batch ? "Batch · grouped" : "List · one variant at a time", value => execution = value, 280);
        executionPicker.Name = "AiExecutionMode";
        executionPicker.HorizontalAlignment = HorizontalAlignment.Left;
        var hiddenModels = new HashSet<string>(settings.HiddenImageModels);
        var taskDrafts = new Dictionary<string, string>(settings.AiTaskEngineIds);
        var cameraRepairModelKey = settings.SceneCameraRepairModelKey;
        var url = new TextBox { Text = settings.ComfyServerUrl };
        var checkToken = lifetime.Token;
        var preview = false;
#if DEBUG
        preview = owner.DataContext is AiSetupWizard;
        if (preview) checkToken = new CancellationToken(canceled: true);
#endif
        var imageConnection = new ImageConnectionFields(settings, service, url, checkToken, firstRun);
        var timeout = Ui.Number(settings.ComfyConnectionTimeoutSeconds, 1, 120, _ => { }, 1, "0", double.NaN);
        timeout.HorizontalAlignment = HorizontalAlignment.Stretch;
        var keyEnvironment = new TextBox { Text = settings.ComfyApiKeyEnvironment };
        var sessionKey = new TextBox { PasswordChar = '●', PlaceholderText = Locale.T("Enter a new key to save or replace it") };
        var clearKey = false;
        var clear = Ui.TextButton("Forget saved key", () => { sessionKey.Text = ""; clearKey = true; });
        var keyNote = Ui.Label(Locale.T("Partner Nodes use a Comfy.org API key, not an OpenAI key. Create one at platform.comfy.org. Keys are saved in your user profile for this server. On Windows, Composa uses Credential Manager. The environment variable is also supported. Use HTTPS for servers outside a trusted LAN."), Palette.Secondary);
        keyNote.HorizontalAlignment = HorizontalAlignment.Left;
        keyNote.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var directGenerator = DirectImageGenerator.For(settings, initialOperation ?? AiTaskKind.GenerateImage);
        static bool SupportsPromptInstructions(EngineProfile? pack) => pack?.Tasks.Any(binding =>
            !ImageOperationModels.IsUtility(binding.Task) && binding.Task != AiTaskKind.SelectSubject) == true;
        EngineProfile[] PromptProfiles() => service.Engines.Profiles.Concat(imageConnection.PromptProfiles())
            .Where(pack => (!pack.PaidApi || HasCredits()) && SupportsPromptInstructions(pack)).ToArray();
        var operationEngine = initialOperation is { } openingTask ? settings.EngineForTask(openingTask) : null;
        var promptPack = directGenerator.Route == ImageGenerationRoute.ComfyWorkflow
            ? service.Engines.Profiles.FirstOrDefault(pack => pack.Id == operationEngine) ?? service.SelectedEngine
            : directGenerator.PromptProfile();
        if (!SupportsPromptInstructions(promptPack)) promptPack = PromptProfiles().FirstOrDefault();
        var instructionDrafts = new Dictionary<string, string>(settings.EnhancerInstructions);
        var instructions = new TextBox { Name = "EnhancerInstructions", AcceptsReturn = true, Height = 360, TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Text = service.InstructionsFor(instructionDrafts, promptPack, AiTaskKind.GenerateImage) };
        var otherInstructions = new TextBox { Name = "EnhancerEditInstructions", AcceptsReturn = true, Height = 360, TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Text = service.InstructionsFor(instructionDrafts, promptPack, AiTaskKind.ImageEdit) };
        instructions.Padding = otherInstructions.Padding = new Thickness(16, 14);
        ScrollViewer.SetVerticalScrollBarVisibility(instructions, ScrollBarVisibility.Hidden);
        ScrollViewer.SetVerticalScrollBarVisibility(otherInstructions, ScrollBarVisibility.Hidden);
        Action? refreshInstructions = null;
        var model = new ComboBox { ItemsSource = service.ChatModels.Append(settings.EnhancerModel).Distinct().ToArray(),
            SelectedItem = settings.EnhancerModel, MinWidth = 180 };
        AiGenerationControls.StyleModelField(model, "Prompt enhancer model");
        var tokens = Ui.Number(settings.EnhancerMaxTokens, 16, 16384, _ => { }, 1, "0", double.NaN);
        var effort = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var preferredEffort = settings.EnhancerEffort;
        bool updatingEffort = false;
        effort.SelectionChanged += (_, _) =>
        {
            if (!updatingEffort && effort.SelectedItem is string selected) preferredEffort = selected;
        };
        tokens.HorizontalAlignment = HorizontalAlignment.Stretch;
        var apiUrl = new TextBox { Text = settings.EnhancerApiUrl };
        var apiModel = new TextBox { Text = settings.EnhancerApiModel, PlaceholderText = Locale.T("Model ID") };
        var apiName = new TextBox { Text = settings.EnhancerApiDisplayName, PlaceholderText = Locale.T("Direct text API") };
        var selectedProvider = settings.EffectiveEnhancerProvider();
        var serverModels = new Dictionary<string,string>(settings.EnhancerServerModels);
        var remoteCli = AiTaskService.IsRemoteCli(selectedProvider) ? selectedProvider : settings.EnhancerRemoteCli;
        if (!AiTaskService.IsRemoteCli(remoteCli)) remoteCli = "codex";
        var localCodex = new CodexConnectionFields(settings.EnhancerCodexPath, settings.EnhancerCodexModel, showModel: false, firstRun: firstRun);
        var shareCliExecutable = false;
        var serverModel = new TextBox { PlaceholderText = Locale.T("Model ID"), Text = serverModels.GetValueOrDefault(selectedProvider) };
        var serverUrl = new TextBox { Text = settings.EnhancerServerApiUrl };
        var serverHelp = Ui.Label("", Palette.Secondary);
        serverHelp.MaxWidth = 435; serverHelp.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var apiMode = Ui.Combo(new[] { "auto", "chat", "responses" }, settings.EnhancerServerApiMode, Locale.T, _ => { }, 130);
        var textModelField = new Border();
        var savedLocalModel = SetupInput(new ComboBox { PlaceholderText = Locale.T("Choose a model") });
        AiTaskService.ServerTextModel[] catalogue = [];
        var comfyEfforts = service.ChatReasoningEfforts;
        string[]? directEfforts = null;
        var detected = new ComboBox { IsVisible = false, MinWidth = 160 };
        AiGenerationControls.StyleModelField(detected, "Detected server model");
        var listedNames = new Dictionary<string, string>(StringComparer.Ordinal);
        detected.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((id, _) =>
        {
            var title = listedNames.GetValueOrDefault(id ?? "", id ?? "");
            return firstRun ? Ui.Label(title == id ? title : $"{title} · {id}", size: 11) : Caption(title);
        });
        detected.SelectionBoxItemTemplate = detected.ItemTemplate;
        detected.SelectionChanged += (_, _) =>
        {
            if (detected.SelectedItem is not string id) return;
            if (selectedProvider == "local-codex") localCodex.Model.Text = id;
            else if (selectedProvider == "direct") apiModel.Text = id;
            else serverModel.Text = id;
            UpdateEfforts();
        };
        void UpdateEfforts()
        {
            var current = preferredEffort;
            var id = selectedProvider switch
            {
                "local-codex" => localCodex.Model.Text, "direct" => apiModel.Text,
                "comfy" => model.SelectedItem as string, _ => serverModel.Text
            };
            var supported = selectedProvider switch
            {
                "comfy" => comfyEfforts, "direct" => directEfforts, _ => catalogue.FirstOrDefault(m => m.Id == id)?.Efforts
            };
            var options = new[] { "default" }.Concat(supported ?? []).Distinct().ToArray();
            if (supported == null && current != "default" && catalogue.Length == 0)
                options = [.. options, current];
            updatingEffort = true;
            effort.ItemsSource = options;
            effort.SelectedItem = options.Contains(current) ? current : "default";
            effort.IsEnabled = options.Length > 1;
            updatingEffort = false;
        }
        serverModel.TextChanged += (_, _) => UpdateEfforts();
        void PresentTextCatalog(AiTaskService.ServerTextModel[] models, string? current, string? preferred)
        {
            catalogue = models;
            var ids = models.Select(entry => entry.Id).ToArray();
            var selected = ids.Contains(current) ? current : ids.Contains(preferred) ? preferred : null;
            detected.ItemsSource = ids;
            detected.PlaceholderText = Locale.T("Choose a model");
            detected.SelectedItem = selected;
            detected.IsVisible = true;
            textModelField.Child = detected;
            UpdateEfforts();
        }
        Grid EnhancerFields(params (string Label, Control Field)[] rows)
        {
            var form = CanvasDialogs.Form(rows);
            form.ColumnDefinitions[0].Width = new GridLength(138);
            return form;
        }
        Action? showComfyKey = null;
        var chatFields = Ui.Row(5, Ui.TextButton("Manage Comfy.org key…", () => showComfyKey?.Invoke()));
        var enhancerServer = new TextBox { Text = url.Text, Name = "EnhancerComfyServer" };
        enhancerServer.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBox.TextProperty && enhancerServer.Text != url.Text) url.Text = enhancerServer.Text;
        };
        url.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBox.TextProperty && enhancerServer.Text != url.Text) enhancerServer.Text = url.Text;
        };
        var serverAddress = firstRun ? SetupColumns(SetupField("ComfyUI server", SetupInput(enhancerServer)))
            : Columns("*,*", Field("ComfyUI server", enhancerServer));
        var directKey = new TextBox { Name = "TextApiKey", PasswordChar = '●', PlaceholderText = Locale.T("Enter a key to save or replace it") };
        var forgetDirect = false;
        var clearDirect = Ui.TextButton("Forget saved key", () => { directKey.Text = ""; forgetDirect = true; });
        var textCatalog = new ConnectionModelCatalog(settings.EnhancerApiCatalogs, apiUrl, directKey, apiModel, () =>
        {
            var endpoint = Assistant.ChatCompletionAssistantProvider.Endpoint(apiUrl.Text ?? "");
            return (endpoint, new Uri(endpoint.AbsoluteUri[..^"/chat/completions".Length] + "/models"));
        }, endpoint => !string.IsNullOrWhiteSpace(directKey.Text) ? directKey.Text.Trim()
            : ((!forgetDirect && Settings.Persist ? UserApiKeys.Read(UserApiKeys.Target("Direct", endpoint)) : null)
                ?? Environment.GetEnvironmentVariable("AVS_COMPATIBLE_API_KEY")), checkToken);
        clearDirect.Click += (_, _) => textCatalog.InvalidateCheck();
        void UpdateDirectEfforts()
        {
            directEfforts = textCatalog.ReasoningFor(apiModel.Text ?? "");
            UpdateEfforts();
        }
        apiModel.TextChanged += (_, _) => UpdateDirectEfforts();
        textCatalog.CheckChanged += UpdateDirectEfforts;
        var apiFields = firstRun ? Ui.Column(12, SetupColumns(
            SetupField("API base URL", SetupInput(apiUrl)), SetupField("API key", SetupInput(directKey))), clearDirect)
            : ApiConnectionForm(apiName, new TextBox { Text = Locale.T("OpenAI chat completions"), IsReadOnly = true },
                apiUrl, directKey, clearDirect, textCatalog.View);
        Locale.Tip(apiUrl, "Optional bearer key: AVS_COMPATIBLE_API_KEY");
        var serverApiFields = EnhancerFields(("Server API base URL", serverUrl), ("API mode", apiMode));
        var serverFields = Ui.Column(6, serverApiFields, serverHelp);
        var reasoning = firstRun ? null : SetupField("Reasoning effort", SetupInput(effort));
        var budget = SetupField("Token limit", SetupInput(tokens));
        string[] remoteAdapters = ["codex", "claude", "kimi"];
        var remotePicker = Ui.Combo(remoteAdapters, remoteCli, CliLabel, _ => { }, double.NaN);
        Control remoteFields = firstRun ? new Border() : Field("CLI", remotePicker);
        var setupKind = new Border();
        var setupKindLabel = SetupLabel("CLI");
        var localCliPicker = SetupInput(Ui.Combo(new[] { "Codex CLI" }, "Codex CLI", value => value, _ => { }, double.NaN));
        var remoteHelp = RemoteEnhancerHelp();
        var operationTextModel = Caption("");
        var textConnectionCheck = new ConnectionCheck(checkToken, CheckTextConnection, "", showHelperWarning: true,
            buttonText: firstRun ? "Get available models" : "Check connection", inlineAction: firstRun, automatic: !firstRun);
        void PresentDirectCatalog()
        {
            if (selectedProvider != "direct") return;
            var items = textCatalog.Models;
            listedNames.Clear();
            foreach (var item in items) listedNames[item.Id] = item.Label;
            var actual = (apiModel.Text ?? "").Trim();
            PresentTextCatalog(items.Select(item => new AiTaskService.ServerTextModel(item.Id, textCatalog.ReasoningFor(item.Id)))
                .Append(new(actual, textCatalog.ReasoningFor(actual))).Where(item => item.Id.Length > 0).DistinctBy(item => item.Id).ToArray(),
                actual, null);
        }
        if (!firstRun)
        {
            textCatalog.CheckChanged += () => { if (textCatalog.Connected == true) PresentDirectCatalog(); };
            textCatalog.Changed += () => { if (textCatalog.CanFetch && textCatalog.Models.Count > 0) PresentDirectCatalog(); };
        }
        async Task<string> CheckTextConnection(CancellationToken token)
        {
            listedNames.Clear();
            if (selectedProvider == "local-codex")
            {
                var reply = await LocalCodex.DiscoverModelsAsync(localCodex.Path.Text ?? "", token);
                token.ThrowIfCancellationRequested();
                foreach (var item in reply) listedNames[item.Id] = item.Title;
                PresentTextCatalog(reply.Select(value => new AiTaskService.ServerTextModel(value.Id, value.Efforts)).ToArray(),
                    localCodex.Model.Text, reply.FirstOrDefault(item => item.IsDefault)?.Id);
                return reply.Count == 0 ? "The CLI reported no models." : "Codex CLI is signed in. Models loaded.";
            }
            if (selectedProvider == "direct")
            {
                var count = await textCatalog.FetchAsync(token, import: firstRun);
                token.ThrowIfCancellationRequested();
                PresentDirectCatalog();
                return count == 0 ? "The API reported no models."
                    : firstRun ? "The API responded. Models are available below." : "Connected";
            }
            var adapter = selectedProvider;
            var address = url.Text ?? "";
            var probe = await ProbeTextServer(address, token);
            if (adapter == "comfy")
            {
                comfyEfforts = probe.ChatReasoningEfforts;
                var current = model.SelectedItem as string;
                model.ItemsSource = probe.ChatModels;
                model.SelectedItem = probe.ChatModels.Contains(current) ? current : null;
                model.PlaceholderText = Locale.T("Choose a model");
                return probe.ChatModels.Count == 0 ? "The server reported no models." : "Server responded. Models loaded.";
            }
            EnsurePromptHelper(probe);
            var remote = await AiTaskService.DiscoverServerModels(address, adapter, serverUrl.Text ?? "", token);
            token.ThrowIfCancellationRequested();
            PresentTextCatalog(remote, serverModel.Text, null);
            return remote.Length == 0 ? "The server reported no models." : "Server responded. Models loaded.";
        }
        async Task<AiTaskService> ProbeTextServer(string address, CancellationToken token)
        {
            var probe = live.SettingsPreview(() => address);
            probe.ConnectionTimeoutSeconds = (int)(timeout.Value ?? 5);
            try { await probe.TestConnectionAsync(token); }
            catch (Exception error) when (AiTaskService.IsAuthorizationError(error))
            { throw new InvalidOperationException("ComfyUI refused authorization.", error); }
            catch (InvalidOperationException error) when (!token.IsCancellationRequested)
            { throw new InvalidOperationException("The ComfyUI server is unavailable.", error); }
            token.ThrowIfCancellationRequested();
            return probe;
        }
        static void EnsurePromptHelper(AiTaskService probe)
        {
            if (probe.ServerCapabilities?.NodeTypes.Contains(RemoteCodexImage.Node) != true)
                throw new AiTaskService.PromptHelperMissingException();
        }
        foreach (var input in new[] { url, directKey, apiUrl, serverUrl, localCodex.Path, sessionKey, keyEnvironment })
            input.TextChanged += (_, _) => textConnectionCheck.Reset();
        model.SelectionChanged += (_, _) => UpdateEfforts();
        localCodex.Model.TextChanged += (_, _) => UpdateEfforts();
        void UpdateSummary()
        {
            var text = selectedProvider switch
            {
                "direct" => apiModel.Text, "comfy" => model.SelectedItem as string,
                "local-codex" => localCodex.Model.Text, _ => serverModel.Text
            };
            operationTextModel.Text = string.IsNullOrWhiteSpace(text) ? Locale.T("Choose a model") : text;
        }
        apiModel.TextChanged += (_, _) => UpdateSummary();
        localCodex.Model.TextChanged += (_, _) => UpdateSummary();
        serverModel.TextChanged += (_, _) => UpdateSummary();
        model.SelectionChanged += (_, _) => UpdateSummary();
        void SelectRemoteAdapter(string adapter)
        {
            remoteCli = adapter;
            if (!AiTaskService.IsRemoteCli(selectedProvider) || selectedProvider == adapter) return;
            serverModels[selectedProvider] = serverModel.Text?.Trim() ?? "";
            selectedProvider = adapter;
            serverModel.Text = serverModels.GetValueOrDefault(selectedProvider);
            ShowProvider();
        }
        remotePicker.SelectionChanged += (_, _) =>
        {
            if (remotePicker.SelectedIndex >= 0) SelectRemoteAdapter(remoteAdapters[remotePicker.SelectedIndex]);
        };
        void ShowProvider()
        {
            textConnectionCheck.Reset();
            apiFields.IsVisible = selectedProvider == "direct";
            chatFields.IsVisible = selectedProvider == "comfy";
            localCodex.View.IsVisible = selectedProvider == "local-codex";
            serverFields.IsVisible = !apiFields.IsVisible && !chatFields.IsVisible && !localCodex.View.IsVisible;
            serverAddress.IsVisible = chatFields.IsVisible || serverFields.IsVisible;
            remoteHelp.IsVisible = AiTaskService.IsRemoteCli(selectedProvider);
            remoteFields.IsVisible = !firstRun && remoteHelp.IsVisible;
            if (firstRun)
            {
                var cli = AiTaskService.IsRemoteCli(selectedProvider) || selectedProvider == "local-codex";
                setupKindLabel.Text = Locale.T(cli ? "CLI" : selectedProvider == "comfy" ? "Connection"
                    : selectedProvider == "direct" ? "Display name" : "API protocol");
                Avalonia.Automation.AutomationProperties.SetName(setupKind, setupKindLabel.Text);
                setupKind.Child = AiTaskService.IsRemoteCli(selectedProvider) ? remotePicker : selectedProvider == "local-codex"
                    ? localCliPicker : selectedProvider == "direct" ? apiName : SetupInput(new TextBox
                {
                    IsReadOnly = true, Text = Locale.T(selectedProvider == "comfy" ? "Comfy credits" : AiTaskService.Providers[selectedProvider])
                });
            }
            serverApiFields.IsVisible = selectedProvider == "compatible";
            serverHelp.Text = selectedProvider switch
            {
                "compatible" => Locale.T("Requests originate on the ComfyUI server. Set AVS_COMPATIBLE_API_KEY there if required."),
                "openai" => Locale.T("Uses OPENAI_API_KEY on the ComfyUI server."),
                _ => Locale.T("Uses the CLI and its signed-in account on the ComfyUI server.")
            };
            catalogue = [];
            UpdateEfforts();
            budget.IsEnabled = !localCodex.View.IsVisible;
            textModelField.Child = selectedProvider switch
            {
                "comfy" => model, "direct" => apiModel, "local-codex" => firstRun ? savedLocalModel : localCodex.Model, _ => serverModel
            };
            if (firstRun && selectedProvider == "local-codex")
            {
                var savedId = localCodex.Model.Text;
                savedLocalModel.ItemsSource = string.IsNullOrWhiteSpace(savedId) ? Array.Empty<string>() : new[] { savedId };
                savedLocalModel.SelectedItem = savedId;
            }
            listedNames.Clear();
            UpdateSummary();
        }
        var routes = new List<string> { "direct", "comfy", "remote", "local-codex" };
        if (selectedProvider is "compatible" or "openai") routes.Add(selectedProvider);
        else if (!AiTaskService.Providers.ContainsKey(selectedProvider)) selectedProvider = "comfy";
        var provider = Ui.Combo(routes, AiTaskService.IsRemoteCli(selectedProvider) ? "remote" : selectedProvider, key => Locale.T(key switch
            {
                "direct" => "Third-party API directly", "comfy" => "Via ComfyUI · Comfy credits",
                "remote" => "CLI on the ComfyUI server", "local-codex" => "CLI on this computer",
                _ => AiTaskService.Providers[key]
            }),
            key =>
            {
                serverModels[selectedProvider] = serverModel.Text?.Trim() ?? "";
                selectedProvider = key == "remote" ? remoteCli : key;
                serverModel.Text = serverModels.GetValueOrDefault(selectedProvider);
                ShowProvider();
            }, double.NaN);
        provider.Name = "TextEnhancerRoute";
        SetupInput(provider);
        SetupInput(remotePicker);
        SetupInput(detected);
        SetupInput(localCodex.Model);
        SetupInput(serverModel);
        SetupInput(apiModel);
        SetupInput(apiName);
        SetupInput(model);
        SetupInput(effort);
        effort.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((value, _) =>
            new TextBlock { Text = ReasoningLabel(value) });
        effort.SelectionBoxItemTemplate = effort.ItemTemplate;
        if (firstRun) Locale.Tip(textConnectionCheck.ActionButton, "Check connection");
        ShowProvider();

        void SavePromptDraft()
        {
            if (promptPack == null) return;
            Save(AiTaskKind.GenerateImage, instructions.Text ?? "");
            if (AiTaskService.HasEditingInstructions(promptPack))
                Save(AiTaskKind.ImageEdit, otherInstructions.Text ?? "");
            void Save(AiTaskKind task, string text)
            {
                var key = AiTaskService.InstructionKey(AiTaskService.InstructionScope(promptPack), task);
                var fallback = new Dictionary<string, string>(instructionDrafts);
                fallback.Remove(key);
                if (text == service.InstructionsFor(fallback, promptPack, task)) instructionDrafts.Remove(key);
                else instructionDrafts[key] = text;
            }
        }
        void LoadPromptDraft(EngineProfile? pack)
        {
            promptPack = pack;
            instructions.Text = service.InstructionsFor(instructionDrafts, pack, AiTaskKind.GenerateImage);
            otherInstructions.Text = service.InstructionsFor(instructionDrafts, pack, AiTaskKind.ImageEdit);
            refreshInstructions?.Invoke();
        }
        var status = Ui.Label(ConnectionLabel(service.ConnectionState), Palette.Secondary);
        status.HorizontalAlignment = HorizontalAlignment.Left;
        status.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var models = new ComfyModelPicker(settings, service, () => url.Text ?? "");
        var localComfy = new LocalComfyFields(owner, settings);
        localComfy.SelectEndpoint(url.Text ?? "");
        models.InstallLabel = address => localComfy.IsLocal(address) ? "Install in local ComfyUI" : "Install on server";
        var installStatus = Caption("");
        installStatus.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        models.Install = InstallComfyModel;
        localComfy.Changed += models.Refresh;
        async Task InstallComfyModel(string endpoint, WorkflowModelSlot slot, string file)
        {
            models.InstallationBusy = true;
            models.Refresh();
            installStatus.Text = "";
            try
            {
                var installation = localComfy.Resolve(endpoint);
                var connectionTimeout = TimeSpan.FromSeconds((int)(timeout.Value ?? 5));
                var installed = await SettingsTransfer.Run("Installing the ComfyUI model…", async (progress, cancel) =>
                {
                    using var client = new ComfyClient(endpoint) { ConnectionTimeout = connectionTimeout };
                    var category = ComfyModelInstallation.Category(slot.Kind);
                    if (await client.HasModelAsync(category, file.Replace('\\', '/'), cancel)) return;
                    var download = await ComfyModelInstallation.FindAsync(slot, file, cancel);
                    if (installation == null)
                    {
                        progress.Report(new("Waiting for the server to download the model…"));
                        await client.InstallModelAsync(download, category, cancel);
                    }
                    else
                    {
                        await ComfyModelInstallation.InstallLocalAsync(installation, slot, download, progress, cancel);
                        if (!await client.HasModelAsync(category, download.Identifier, cancel))
                            throw new IOException("The file is in the chosen library, but ComfyUI does not list it. Verify the model folder and refresh ComfyUI.");
                    }
                }, waitForServer: installation == null);
                if (installed && !lifetime.IsCancellationRequested && ComfyServerAddress.Parse(url.Text ?? "").ToString() == endpoint)
                {
                    var preview = service.SettingsPreview(() => endpoint);
                    preview.ConnectionTimeoutSeconds = (int)connectionTimeout.TotalSeconds;
                    await preview.TestConnectionAsync(lifetime.Token);
                    if (lifetime.IsCancellationRequested || ComfyServerAddress.Parse(url.Text ?? "").ToString() != endpoint) return;
                    service.AcceptSettingsPreview(preview, endpoint);
                    installStatus.Text = Locale.T("Model installed.");
                    RefreshStatus();
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (OperationCanceledException) { installStatus.Text = Locale.T("ComfyUI connection timed out."); }
            catch (Exception error) when (error is IOException or FormatException or HttpRequestException or System.Text.Json.JsonException)
            { installStatus.Text = Locale.Message(error.Message); }
            finally
            {
                models.InstallationBusy = false;
                if (!lifetime.IsCancellationRequested) models.Refresh();
            }
        }
        void RefreshStatus()
        {
            string address;
            try { address = ComfyServerAddress.Parse(url.Text ?? "").ToString(); }
            catch (FormatException) { status.Text = Locale.Message("Enter a complete ComfyUI URL."); if (settingsDialog != null) settingsDialog.CanAccept = false; return; }
            if (settingsDialog != null) settingsDialog.CanAccept = true;
            if (service.ConnectedServerUrl != address || service.ConnectionState != ComfyConnectionState.Connected)
            {
                status.Text = Locale.Message("Connect to load the server’s models.");
                status.Foreground = Palette.Secondary;
                return;
            }
            var info = service.ServerInfo;
            status.Text = Locale.Message($"Connected{(info?.Version == null ? "" : " · ComfyUI " + info.Version)}" +
                (info?.Devices.Count > 0 ? "\n" + string.Join(", ", info.Devices) : ""));
            status.Foreground = Palette.Accent;
        }
        models.ChoicesChanged += RefreshStatus;
        url.TextChanged += (_, _) => { localComfy.SelectEndpoint(url.Text ?? ""); models.Refresh(); RefreshStatus(); };
        var comfyCheck = new ConnectionCheck(lifetime.Token, async token =>
        {
            if (preview) return Locale.Language == "ru" ? "Предпросмотр" : "Preview";
            var address = ComfyServerAddress.Parse(url.Text ?? "").ToString();
            var probe = service.SettingsPreview(() => address);
            if (address == ComfyServerAddress.Cloud) probe.SessionApiKey = DraftCredential(ComfyServerAddress.Parse(address));
            probe.ConnectionTimeoutSeconds = (int)(timeout.Value ?? 5);
            try { await probe.TestConnectionAsync(token); }
            catch (Exception error) when (error is not OutOfMemoryException && !token.IsCancellationRequested)
            {
                service.AcceptSettingsPreview(probe, address);
                models.Refresh();
                RefreshStatus();
                throw;
            }
            token.ThrowIfCancellationRequested();
            service.AcceptSettingsPreview(probe, address);
            var selectedChat = model.SelectedItem as string ?? settings.EnhancerModel;
            model.ItemsSource = service.ChatModels.Append(selectedChat).Distinct().ToArray();
            model.SelectedItem = selectedChat;
            comfyEfforts = service.ChatReasoningEfforts;
            UpdateEfforts();
            models.Refresh();
            RefreshStatus();
            return "Connected";
        }, "", buttonText: "Test connection", automatic: !firstRun);
        url.TextChanged += (_, _) => comfyCheck.Reset();
        IReadOnlyDictionary<string,string> CurrentFiles()
        {
            try { return models.Choices(url.Text ?? ""); }
            catch (FormatException) { return new Dictionary<string,string>(); }
        }
        var defaultEngineId = service.SelectedEngine?.Id;
        var routeDrafts = new Dictionary<string, string>(settings.AiModelRoutes);
        var changedAssignments = new HashSet<string>();
        var regionModes = new Dictionary<string, RegionDelivery>(settings.RegionModes);
        var fileProfiles = service.Engines.Profiles.SelectMany(FileProfiles).ToArray();
        ModelFileProfile? selectedFileProfile = null;
        var library = "ComfyUI";
        static string LibraryFor(ModelFileProfile item) => item.DeliveryKey == null ? "ComfyUI" :
            item.DeliveryKey.StartsWith("DirectApi:", StringComparison.Ordinal) ? "API" : "CLI";
        IEnumerable<ModelFileProfile> FileProfiles(EngineProfile pack)
        {
            if (pack.PaidApi)
            {
                foreach (var role in pack.Tasks.Where(b => b.Task != AiTaskKind.SelectSubject).Select(b => ImageOperationModels.IsUtility(b.Task) ? (AiTaskKind?)b.Task : null).Distinct())
                    yield return new(pack, role, pack.ModelName ?? pack.DisplayName);
                yield break;
            }
            foreach (AiTaskKind? task in new AiTaskKind?[] { null, AiTaskKind.Upscale, AiTaskKind.ObjectSelection })
            {
                if (task is { } tool && pack.Binding(tool) == null || task == null &&
                    pack.Tasks.All(binding => binding.Task is AiTaskKind.Upscale or AiTaskKind.ObjectSelection)) continue;
                bool hasFiles;
                try { hasFiles = ComfyModelPicker.FileSlots(service.Engines, pack, task).Any(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException or KeyNotFoundException)
                { continue; }
                if (hasFiles) yield return new(pack, task, task == null || pack.Id.StartsWith("seedvr2", StringComparison.Ordinal)
                    ? pack.ModelName ?? pack.DisplayName : service.Engines.ModelFor(pack, task.Value, new Dictionary<string, string>()).Name);
            }
        }
        bool filesExpanded = false;
        void SelectFileProfile(ModelFileProfile pack)
        {
            library = LibraryFor(pack);
            filesExpanded = true;
            selectedFileProfile = pack;
            if (!pack.Engine.PaidApi && pack.DeliveryKey == null) models.ShowFilesFor(pack.Engine, pack.Tool);
            RenderModels();
        }
        var promptPicker = new ComboBox
        {
            Name = "PromptInstructionModel",
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<EngineProfile>((pack, _) =>
                Caption(ModelTitle(pack!, pack!.Tasks.FirstOrDefault()?.Task ?? AiTaskKind.GenerateImage)))
        };
        var promptModelList = Ui.Column(2);
        var promptModelTitle = Heading(promptPack?.DisplayName ?? "Choose a model", 15);
        AiGenerationControls.StyleModelField(promptPicker, "Image model");
        void RefreshPromptProfiles(EngineProfile? preferred)
        {
            if (!SupportsPromptInstructions(preferred)) preferred = null;
            var profiles = PromptProfiles();
#if DEBUG
            if (owner.DataContext is AiSetupWizard session)
            {
                profiles = session.PromptModels().ToArray();
                if (!profiles.Any(p => AiTaskService.InstructionScope(p) == AiTaskService.InstructionScope(preferred)))
                    preferred = profiles.FirstOrDefault();
            }
#endif
            var scope = AiTaskService.InstructionScope(preferred);
            var match = profiles.FirstOrDefault(pack => AiTaskService.InstructionScope(pack) == scope);
            promptPicker.ItemsSource = profiles;
            promptPicker.SelectedItem = match ?? profiles.FirstOrDefault();
            promptModelList.Children.Clear();
            static string Source(EngineProfile pack) => pack.Id switch
            {
                "direct-codex-image" or "server-codex-image" => "Codex CLI",
                _ when pack.Id.StartsWith("direct", StringComparison.Ordinal) => "API",
                _ => pack.PaidApi ? "ComfyUI credits" : "ComfyUI"
            };
            foreach (var group in profiles.GroupBy(Source))
            {
                var label = Caption(group.Key);
                label.Margin = new Thickness(10, promptModelList.Children.Count == 0 ? 3 : 14, 0, 5);
                promptModelList.Children.Add(label);
                foreach (var pack in group.OrderByDescending(p => p.Id is "ideogram-4.6-dev" or "nano-banana-3"))
                {
                    var title = ModelTitle(pack, pack.Tasks.FirstOrDefault()?.Task ?? AiTaskKind.GenerateImage);
                    Control name = Heading(title, 12);
                    if (group.Key == "Codex CLI" && group.Count() > 1)
                        name = Ui.Column(3, name, Caption(pack.Id == "server-codex-image" ? "ComfyUI" :
                            Locale.Language == "ru" ? "На этом компьютере" : "This computer"));
                    var item = RowButton(name, () => RefreshPromptProfiles(pack));
                    item.MinHeight = 34;
                    item.Padding = new Thickness(10, 8);
                    if (Equals(promptPicker.SelectedItem, pack)) item.Background = Palette.SettingsSelection;
                    promptModelList.Children.Add(item);
                }
            }
        }
        RefreshPromptProfiles(promptPack);
        promptPicker.SelectionChanged += (_, _) =>
        {
            if (promptPicker.SelectedItem is not EngineProfile pack) return;
            SavePromptDraft();
            LoadPromptDraft(pack);
        };
        string ModelTitle(EngineProfile pack, AiTaskKind task)
        {
            if (pack.Id == "server-codex-image") return DirectImageGenerator.CodexImageName;
            if (pack.Id is "direct-codex-image" or "direct-api-image") return pack.DisplayName;
            try { return service.Engines.ModelFor(pack, task, models.Choices(url.Text ?? "")).Name; }
            catch (FormatException) { return pack.ModelName ?? pack.DisplayName; }
        }
        var localServer = url.Text == ComfyServerAddress.Cloud ? settings.RegularComfyUrl : url.Text;
        Action? refreshConnectionForm = null;
        var drafts = new Dictionary<bool, (string? Key, bool Clear)>();
        var cloudMode = Ui.Switch(Locale.Language == "ru" ? "Comfy Cloud · платная подписка" : "Comfy Cloud · paid subscription",
            url.Text == ComfyServerAddress.Cloud, enabled =>
            {
                drafts[!enabled] = (sessionKey.Text, clearKey);
                (sessionKey.Text, clearKey) = drafts.GetValueOrDefault(enabled);
                if (enabled) localServer = url.Text;
                url.Text = enabled ? ComfyServerAddress.Cloud : localServer;
                url.IsReadOnly = enabled;
                refreshConnectionForm?.Invoke();
                if (enabled && firstRun) showComfyKey?.Invoke();
            });
        url.IsReadOnly = url.Text == ComfyServerAddress.Cloud;
        sessionKey.TextChanged += (_, _) => comfyCheck.Reset();
        var portable = ManagedComfyControls(url, localComfy, lifetime.Token);
        var localOptions = firstRun ? Ui.Column(12, localComfy.View, portable) :
            Ui.Column(18, SettingsGroup(Ui.Column(14, SettingsTitle(Locale.Language == "ru" ? "Локальная установка" : "Local installation"),
                localComfy.View)), Disclosure(Locale.Language == "ru" ? "Установка и запуск ComfyUI Portable" : "Install and start ComfyUI Portable", portable, out _));
        localOptions.Name = "LocalComfyOptions";
        var serverUrlField = SetupField("ComfyUI Server URL", SetupInput(url));
        var cloudInfo = Caption(Locale.Language == "ru" ? "Для Comfy Cloud нужны подписка и ключ API Comfy.org. Модели и вычисления находятся в облаке." :
            "Comfy Cloud requires a subscription and Comfy.org API key. Models and processing are hosted in the cloud.");
        var connection = Ui.Column(16, cloudMode,
            Columns("*,146", Ui.Column(0, serverUrlField, cloudInfo), SetupField("Connection timeout", SetupInput(timeout))),
            comfyCheck.View, status, localOptions);
        var auth = Ui.Column(8, Columns("*,*", SetupField("Saved API key", SetupInput(sessionKey)),
            SetupField("Environment variable", SetupInput(keyEnvironment))), clear);
        var credentials = new Expander { Header = Locale.T("Comfy credits"), Content = Ui.Column(8, auth, keyNote), IsExpanded = focusField == "key" };
        var instructionTabs = new Border();
        var instructionFields = Ui.Column(14, instructionTabs, instructions, otherInstructions);
        bool editingInstructions = false;
        void ShowInstructions(bool editing)
        {
            bool both = AiTaskService.HasEditingInstructions(promptPack);
            editingInstructions = both && editing;
            instructions.IsVisible = !editingInstructions;
            otherInstructions.IsVisible = editingInstructions;
            instructionTabs.Child = both ? AiSetupWizard.Tabs(editingInstructions ? "EditPrompt" : "GeneratePrompt",
                id => ShowInstructions(id == "EditPrompt"),
                ("GeneratePrompt", Locale.T("Image generation"), true), ("EditPrompt", Locale.Language == "ru" ? "Редактирование изображений" : "Image editing", true))
                : Caption("Instructions for image generation");
        }
        Avalonia.Automation.AutomationProperties.SetName(instructions, Locale.T("Instructions for image generation"));
        Avalonia.Automation.AutomationProperties.SetName(otherInstructions, Locale.T("Instructions for image editing"));
        refreshInstructions = () =>
        {
            promptModelTitle.Text = promptPack == null
                ? Locale.T("Choose a model") : ModelTitle(promptPack, AiTaskKind.GenerateImage);
            ShowInstructions(editingInstructions);
        };
        refreshInstructions();
        var restoreInstructions = Ui.TextButton("Reset instructions for this model", () =>
        {
            var defaults = new Dictionary<string, string>();
            instructions.Text = service.InstructionsFor(defaults, promptPack, AiTaskKind.GenerateImage);
            otherInstructions.Text = service.InstructionsFor(defaults, promptPack, AiTaskKind.ImageEdit);
        });
        restoreInstructions.HorizontalAlignment = HorizontalAlignment.Left;
        void ReadEnhancer(Settings target)
        {
            target.EnhancerInstructions = new(instructionDrafts);
            serverModels[selectedProvider] = serverModel.Text?.Trim() ?? "";
            target.EnhancerServerModels = new(serverModels);
            target.EnhancerServerApiMode = apiMode.SelectedItem as string ?? "auto";
            target.EnhancerServerApiUrl = serverUrl.Text?.Trim() ?? "";
            target.EnhancerProvider = selectedProvider;
            target.EnhancerRemoteCli = remoteCli;
            target.EnhancerCodexPath = (shareCliExecutable && string.IsNullOrWhiteSpace(localCodex.Path.Text)
                ? imageConnection.CliExecutable.Text : localCodex.Path.Text)?.Trim() ?? "";
            target.EnhancerCodexModel = localCodex.Model.Text?.Trim() ?? "";
            target.EnhancerUseCompatibleApi = selectedProvider == "direct";
            target.EnhancerApiUrl = apiUrl.Text?.Trim() ?? "";
            target.EnhancerApiModel = apiModel.Text?.Trim() ?? "";
            target.EnhancerApiDisplayName = apiName.Text?.Trim() ?? "";
            target.EnhancerModel = model.SelectedItem as string ?? settings.EnhancerModel;
            target.EnhancerMaxTokens = (int)(tokens.Value ?? 4096);
            target.EnhancerEffort = effort.SelectedItem as string ?? "default";
        }
        string? DraftCredential(ComfyServerAddress address)
        {
            var typed = sessionKey.Text?.Trim();
            if (!string.IsNullOrEmpty(typed)) return typed;
            var environment = keyEnvironment.Text?.Trim();
            return (!clearKey && Settings.Persist ? UserApiKeys.Read(UserApiKeys.Target("Comfy", address.HttpBase)) : null)
                ?? (!clearKey && address.ToString() == live.ConnectedServerUrl ? live.SessionApiKey : null)
                ?? (string.IsNullOrWhiteSpace(environment) ? null : Environment.GetEnvironmentVariable(environment));
        }
        Control Page(string title, params Control[] controls)
        {
            var column = Ui.Column(24, controls);
            if (title.Length > 0) column.Children.Insert(0, Heading(title, 25));
            column.Margin = new Thickness(36, 28, 36, 34);
            column.MaxWidth = 1158;
            return Scroll(column);
        }
        Control PageWithAction(string title, Button action, params Control[] controls) =>
            Page("", [Columns("*,Auto", Heading(title, 25), action), .. controls]);
        foreach (var section in new[] { credentials })
        {
            section.HorizontalAlignment = HorizontalAlignment.Stretch;
            section.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            section.Background = Palette.Panel;
            section.Padding = new Thickness(10, 6);
        }
        var app = Application.Current as App;
        var previousTheme = app?.CurrentTheme ?? settings.Theme;
        var chosenTheme = settings.Theme;
        var previousAccent = app?.CurrentAccent ?? settings.InterfaceAccent;
        var chosenAccent = settings.InterfaceAccent;
        var accentOptions = EditorWelcomeWindow.AccentOptions(chosenAccent, accent =>
        {
            chosenAccent = accent;
            app?.ApplyTheme(chosenTheme, accent);
        });
        var chosenIconStyle = settings.IconStyle;
        string previousLanguage = Locale.Language;
        string language = settings.Language;
        var languagePicker = Ui.Combo(new[] { "en", "ru" }, language, code => code == "ru" ? "Русский" : "English", value => { language = value; Locale.Apply(value,owner,settingsDialog); }, 190);
        languagePicker.Width = double.NaN;
        languagePicker.Name = "EditorLanguagePicker";
        var themePicker = Ui.Combo(EditorSetup.Themes, chosenTheme, EditorSetup.ThemeLabel,
            theme => { chosenTheme = theme; app?.ApplyTheme(theme, chosenAccent); }, 190);
        themePicker.Width = double.NaN;
        themePicker.Name = "EditorThemePicker";
        var iconPicker = Ui.Combo(Enum.GetValues<IconStyle>(), chosenIconStyle,
            style => style == IconStyle.Filled ? "Filled icons" : "Outline icons", style => chosenIconStyle = style, double.NaN);
        iconPicker.Name = "EditorIconStylePicker";
        Avalonia.Automation.AutomationProperties.SetName(themePicker, Locale.T("Interface theme"));
        var editor = owner as MainWindow;
        var initialSetup = editor?.ReadEditorSetup() ?? new(settings.Theme, EditorLayoutPreset.Classic, AiPanelPlacement.Toolbar);
        var chosenLayout = initialSetup.Layout;
        var layoutPicker = Ui.Combo(Enum.GetValues<EditorLayoutPreset>(), chosenLayout, EditorSetup.LayoutLabel, value => chosenLayout = value, 190);
        layoutPicker.Width = double.NaN;
        layoutPicker.Name = "EditorLayoutPicker";
        Avalonia.Automation.AutomationProperties.SetName(layoutPicker, Locale.T("Workspace layout"));
        const string rememberPromptsLabel = "Remember prompts per operation in each open document";
        Controls.EditorSwitch ToolbarOption(string name, string caption, bool value) =>
            new() { Name = name, Content = Locale.T(caption), IsChecked = value };
        var labels = ToolbarOption("AiToolbarLabels", "Show AI action labels", settings.AiToolbarLabels);
        var resultsBelow = ToolbarOption("AiResultsBelow", "Show variants instead of the prompt", settings.AiResultsBelow);
        var keepPrompt = ToolbarOption("AiKeepPrompt", "Keep prompt open after generation", settings.AiKeepPrompt);
        var shiftCanvas = ToolbarOption("AiShiftCanvas", "Make room for the prompt on the canvas", settings.AiShiftCanvas);
        var toolbarOptions = Ui.Column(10, labels, resultsBelow, keepPrompt, shiftCanvas);
        void SyncToolbarOptions() => keepPrompt.IsEnabled = resultsBelow.IsChecked != true;
        resultsBelow.IsCheckedChanged += (_, _) => SyncToolbarOptions();
        SyncToolbarOptions();
        var rememberPrompts = new Controls.EditorSwitch { Name = "RememberAiPrompts", Content = Locale.T(rememberPromptsLabel), IsChecked = settings.RememberAiPrompts };
        Locale.Tip(rememberPrompts, "Prompts stay in memory until the editor closes. Turning this off clears the drafts.");
        const string gpuLabel = "Use GPU for local AI models";
        var selectionGpu = new Controls.EditorSwitch { Name = "UseSelectionGpu", Content = Locale.T(gpuLabel),
            IsChecked = settings.UseSelectionGpu, IsEnabled = OperatingSystem.IsWindows() || Composa.Vision.LocalGeometryRuntime.SupportsGpu || Composa.Vision.ModelRunner.HasHardwareProvider };
        const string rasterGpuLabel = "Use GPU for large RGB16 blur filters";
        var rasterGpu = new Controls.EditorSwitch { Name = "UseRasterFilterGpu", Content = Locale.T(rasterGpuLabel),
            IsChecked = settings.UseRasterFilterGpu, IsEnabled = Composa.Rendering.GpuAcceleration.CanEnable };
        const string editorGpuLabel = "Use GPU acceleration for editing";
        var editorGpu = new Controls.EditorSwitch { Name = "UseEditorGpu", Content = Locale.T(editorGpuLabel),
            IsChecked = settings.UseEditorGpu, IsEnabled = Composa.Rendering.GpuAcceleration.CanEnable };
        var devices = new Composa.Vision.OnnxModel[] { Composa.Vision.PromptModels.EfficientSamS.Encoder,
            Composa.Vision.PromptModels.EfficientSamS.Decoder, Composa.Vision.RefinementModels.VitMatte };
        var usedDevices = devices.Select(m => (m.Name, Device: Composa.Vision.ModelRunner.DeviceFor(m)))
            .Where(m => m.Device != null).Select(m => $"{m.Name}: {m.Device}").ToArray();
        if (usedDevices.Length > 0) ToolTip.SetTip(selectionGpu, string.Join(Environment.NewLine, usedDevices));
        var groupedPanels = new Controls.EditorSwitch { Content = Locale.T("Group side panels in tabs"), IsChecked = settings.TabbedPanels };
        var linkedSources = new Controls.EditorSwitch { Content = Locale.T("Automatically refresh linked files"), IsChecked = settings.AutoUpdateLinkedSources };
        var updates = new Controls.EditorSwitch { Content = Locale.T("Check for updates on startup"), IsChecked = settings.CheckForUpdates };
        var workflowDraft = settings.Workflows.Copy();
        service.WorkflowSettings = () => workflowDraft;
        Action<int>? openRelated = null;
        Action<EngineProfile?, AiTaskKind?>? openPrompt = null;
        var directPromptHost = new Border { Child = firstRun ? null : apiFields };
        var textConnectionHost = new Border();
        var cliPromptHost = new Border { Child = firstRun ? null : localCodex.View };
        directPromptHost.IsVisible = apiFields.IsVisible;
        cliPromptHost.IsVisible = localCodex.View.IsVisible;
        apiFields.PropertyChanged += (_, args) =>
        {
            if (args.Property == Visual.IsVisibleProperty) directPromptHost.IsVisible = apiFields.IsVisible;
        };
        localCodex.View.PropertyChanged += (_, args) =>
        {
            if (args.Property == Visual.IsVisibleProperty) cliPromptHost.IsVisible = localCodex.View.IsVisible;
        };
        var promptConfiguration = Ui.Column(firstRun ? 12 : 10,
            firstRun ? SetupColumns(SetupField("Method", provider), SetupField("CLI", setupKind, caption: setupKindLabel))
                : SettingsPair(SetupColumns(SetupField("Connection method", provider), SetupField("Language model", textModelField)),
                    Columns("1.2*,*", reasoning!, budget), 780));
        var promptDetails = Ui.Column(firstRun ? 12 : 10, serverAddress, chatFields, firstRun ? apiFields : directPromptHost,
            remoteFields, serverFields, firstRun ? localCodex.View : cliPromptHost, remoteHelp);
        if (firstRun) promptConfiguration.Children.Insert(1, SetupColumns(
            SetupField("Model", textModelField, textConnectionCheck.ActionButton), SetupField("Reasoning level", effort)));
        var disclosure = Disclosure("Connection details", firstRun ? new Border() : promptDetails, out var promptConnectionDetails);
        promptConfiguration.Children.Add(firstRun ? promptDetails : disclosure);
        var promptInstructions = Ui.Column(16, promptModelTitle, instructionFields, restoreInstructions);
        var promptList = SettingsGroup(promptModelList, 8);
        promptList.VerticalAlignment = VerticalAlignment.Top;
        var refreshTextModels = Ui.TextButton("Refresh models", textConnectionCheck.Start);
        var promptLight = new Border();
        void RefreshPromptLight() => promptLight.Child = selectedProvider == "direct"
            ? ConnectionLight(textCatalog.CheckMessage, textCatalog.Connected) : textConnectionCheck.Light();
        textCatalog.CheckChanged += RefreshPromptLight;
        textConnectionCheck.Changed += RefreshPromptLight;
        RefreshPromptLight();
        var instructionEditor = MasterDetail(promptList, promptInstructions, 224);
        instructionEditor.IsVisible = preview;
        Button instructionToggle = null!;
        instructionToggle = SettingsAction("", () => ToggleInstructions(!instructionEditor.IsVisible));
        instructionToggle.Name = "CustomizeInstructions";
        void ToggleInstructions(bool show)
        {
            instructionEditor.IsVisible = show;
            instructionToggle.Content = show ? Translated("Свернуть", "Collapse") : Translated("Изменить инструкции", "Edit instructions");
        }
        ToggleInstructions(preview);
        var promptPage = firstRun ? new ContentControl() : PageWithAction("Prompt enhancer", refreshTextModels,
            SettingsGroup(Ui.Column(15, Columns("*,19", Heading("Language model", 16), promptLight), promptConfiguration, textConnectionCheck.View)),
            Ui.Column(18, Columns("*,Auto", SettingsTitle("System instructions", Translated(
                "У каждой модели есть готовые инструкции. При желании измените их отдельно для создания и правки.",
                "Each model has built-in instructions. Customize them separately for generation and editing.")), instructionToggle),
                instructionEditor));
        cloudMode.IsVisible = firstRun;
        var serverPanel = Ui.Column(22, connection, credentials);
        var connectionLights = new Dictionary<int, List<Border>>();
        var activate = Ui.TextButton("Connect", () => { });
        var inactive = Ui.Column(16, Caption(""), activate);
        var viewingCloud = cloudMode.IsChecked == true;
        activate.Click += (_, _) => cloudMode.IsChecked = viewingCloud;
        refreshConnectionForm = () =>
        {
            bool cloud = cloudMode.IsChecked == true;
            serverPanel.IsVisible = cloud == viewingCloud;
            inactive.IsVisible = !serverPanel.IsVisible;
            ((TextBlock)inactive.Children[0]).Text = Locale.Language == "ru"
                ? "Сейчас используется " + (cloud ? "Comfy Cloud" : "ComfyUI") + ". Настройки каждого подключения сохраняются отдельно."
                : "Currently using " + (cloud ? "Comfy Cloud" : "ComfyUI") + ". Each connection keeps its settings.";
            activate.Content = (Locale.Language == "ru" ? "Использовать " : "Use ") + (viewingCloud ? "Comfy Cloud" : "ComfyUI");
            localOptions.IsVisible = serverUrlField.IsVisible = !cloud;
            cloudInfo.IsVisible = cloud;
            credentials.Header = cloud ? "Comfy Cloud API" : Locale.T("Comfy credits");
            credentials.IsExpanded = cloud || focusField == "key";
            keyNote.IsVisible = !cloud;
            if (connectionLights.TryGetValue(cloud ? 0 : 10, out var lights))
                foreach (var slot in lights) slot.Child = null;
        };
        refreshConnectionForm();
        var revealConnection = new Dictionary<int, Action<bool>>();
        string Translated(string ru, string en) => Locale.Language == "ru" ? ru : en;
        var symbols = new Dictionary<string, Avalonia.Media.Imaging.Bitmap>();
        Control ServiceIcon(string mode)
        {
            if (!symbols.TryGetValue(mode, out var image))
                symbols[mode] = image = AiSetupWizard.ServiceSymbol(mode);
            return new Border { Width = 48, Height = 48, CornerRadius = new CornerRadius(11), ClipToBounds = true,
                Child = new Image { Source = image }, VerticalAlignment = VerticalAlignment.Center };
        }
        Control ConnectionPage(int index, Control details)
        {
            var list = Ui.Column(14);
            var menu = new Border();
            var form = new Border();
            var activeLight = new Border();
            if (!connectionLights.TryGetValue(index, out var indicators)) connectionLights[index] = indicators = [];
            indicators.Add(activeLight);
            var content = Ui.Column(24, menu, list, form);
            var pageView = Page("Connections", content);
            (int Id, string Label, string Icon, string Info)[] routes =
            [
                (Id: 0, Label: "ComfyUI", Icon: "comfy", Info: Translated("На этом компьютере или по адресу сервера", "This computer or a server URL")),
                (10, "Comfy Cloud", "comfy", Translated("Облачные модели и вычисления по подписке", "Hosted models and processing with a subscription")),
                (5, "API", "api", Translated("Создание изображений и улучшение промптов по ключу", "Use an API key for images and prompt enhancement")),
                (11, "Codex CLI", "cli", Translated("На этом компьютере или на сервере ComfyUI", "This computer or a ComfyUI server"))
            ];
            void Open(int target)
            {
                var tab = target == 10 ? 0 : target;
                if (tab == 0)
                {
                    viewingCloud = target == 10;
                    refreshConnectionForm();
                }
                if (tab != index) openRelated?.Invoke(tab);
                else Display(true);
            }
            void Display(bool expanded)
            {
                list.IsVisible = !expanded;
                menu.IsVisible = form.IsVisible = expanded;
                if (activeLight.Parent is Panel oldLine) oldLine.Children.Remove(activeLight);
                menu.Child = null;
                form.Child = expanded ? details : null;
                if (expanded)
                {
                    var current = index == 0 && viewingCloud ? 10 : index;
                    var tabs = AiSetupWizard.Tabs(current.ToString(), id => Open(int.Parse(id)),
                        routes.Select(r => (r.Id.ToString(), r.Label, true)).ToArray());
                    var all = SettingsAction(Translated("Все подключения", "All connections"), () => Display(false));
                    all.Name = "ConnectionOverview";
                    var line = Columns("*,19,Auto", tabs, activeLight, all);
                    line.ColumnSpacing = 12;
                    menu.Child = line;
                }
                if (pageView is ScrollViewer viewer) viewer.ScrollToHome();
            }
            revealConnection[index] = Display;
            foreach (var (target, label, icon, type) in routes)
            {
                var light = new Border();
                if (!connectionLights.TryGetValue(target, out var slots)) connectionLights[target] = slots = [];
                slots.Add(light);
                var button = SettingsAction(Translated("Настроить", "Configure"), () => Open(target));
                button.Name = "ConfigureConnection" + target;
                button.MinWidth = 120;
                var row = Columns("Auto,*,19,Auto", ServiceIcon(icon), SettingsTitle(label, type), light, button);
                row.ColumnSpacing = 18;
                list.Children.Add(SettingsGroup(row));
            }
            Display(index != 0 || page == 0);
            return pageView;
        }
        void RefreshConnectionLights(int index, Func<Border> light)
        {
            if (index == 0 && cloudMode.IsChecked == true) index = 10;
            if (connectionLights.TryGetValue(index, out var slots))
                foreach (var slot in slots) slot.Child = light();
        }
        var serverConnectionPage = firstRun ? new ContentControl() : ConnectionPage(0, Ui.Column(0, inactive, serverPanel));
        var editorPage = firstRun ? new ContentControl() : Page("Editor",
            Ui.Column(16, SettingsTitle("Appearance"),
                EditorFields(Field("Language", SetupInput(languagePicker)), Field("Interface theme", SetupInput(themePicker)),
                    Field("Icon style", SetupInput(iconPicker))),
                EditorFields(Field("Workspace layout", SetupInput(layoutPicker)), accentOptions)),
            SettingsPair(
                SettingsGroup(Ui.Column(14, SettingsTitle("AI tools"), toolbarOptions, showContext, rememberPrompts)),
                SettingsGroup(Ui.Column(14, SettingsTitle(Translated("Панели и файлы", "Panels and files")), groupedPanels, linkedSources, updates)), 720));
        Control GenerationRow(string title, string help, Control field)
        {
            var copy = Ui.Column(7, Heading(title, 15), Caption(help));
            copy.VerticalAlignment = VerticalAlignment.Center;
            return SettingsPair(copy, field, 640);
        }
        var marginField = Ui.Row(10, contextPercent, Ui.Label("%"), resetContext);
        marginField.VerticalAlignment = VerticalAlignment.Center;
        var generationsPage = Page("Generations",
            Ui.Column(18, SettingsTitle("Selection context"),
                SettingsGroup(GenerationRow(contextPaddingLabel, "100% uses the automatic margin around the selection.", marginField))),
            Ui.Column(18, SettingsTitle("References and variants"),
                SettingsGroup(Ui.Column(28,
                    GenerationRow("Reference resolution", "Limits the size of additional images before sending them.", referencePicker),
                    GenerationRow("Execution mode", "Models without batch support run variants one at a time.", executionPicker)))));
        StyleGenerationPicker(referencePicker, "Reference resolution");
        StyleGenerationPicker(executionPicker, "Execution mode");
        var performancePage = Page("Performance", PerformanceSections(owner, settings, editor?.Canvas, editorGpu, rasterGpu, selectionGpu, devices, lifetime.Token,
            out var applyGeometry));
        var expandedModels = new HashSet<string>();
        Border? openModelHost = null;
        var modelUsage = Ui.Column(6);
        var modelHeading = Heading("", 15);
        int category = 0;
        static int Category(ModelFileProfile p) => p.Tool switch
        {
            AiTaskKind.Upscale => 1, AiTaskKind.ObjectSelection => 2, _ => 0
        };
        var regionOptions = Ui.Column(6);
        var modelDetails = Ui.Column(18, modelHeading, models, installStatus, SettingsTransfer.View(lifetime.Token), regionOptions, modelUsage);
        modelDetails.VerticalAlignment = VerticalAlignment.Top;
        var modelTabs = new Border();
        var builtInLibrary = new Border();
        var externalLibrary = new Border();
        var manageConnection = SetupLink(Locale.T("Configure connections"),
            () => openRelated?.Invoke(library == "API" ? 5 : library == "CLI" ? 11 : 0), 13);
        manageConnection.HorizontalAlignment = HorizontalAlignment.Left;
        var localModels = BuiltInModelDownloads(owner, settings, lifetime.Token);
        var aiStorage = AiStorageSettings(owner, settings, () => localComfy.Resolve(ComfyServerAddress.Parse(url.Text ?? "").ToString()),
            lifetime.Token, out var saveAiStorage);
        if (!firstRun && !preview) builtInLibrary.Child = Ui.Column(16, localModels, aiStorage);
        modelTabs.Margin = new Thickness(0, 0, 0, 10);
        var modelPage = Page("Models", firstRun ? new Border() :
            Ui.Column(16, modelTabs, builtInLibrary, externalLibrary, manageConnection));
        Control previewFiles = new ContentControl();
#if DEBUG
        var filePageTitle = Heading("", 25);
        if (preview)
        {
            models.PreviewFiles = true;
            modelUsage.IsVisible = false;
            previewFiles = Page("", filePageTitle, modelDetails);
            refreshTextModels.IsEnabled = false;
            foreach (var button in Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(textCatalog.View).OfType<Button>())
                if (button.Name == "FetchTextApiModels") button.IsEnabled = false;
        }
#endif
        var operationTable = new Border();
        bool advancedOpen = initialOperation is { } initial && AiSetupWizard.EditTasks.Contains(initial);
        bool refreshQueued = false;
        var enableExternal = Ui.Switch(Translated("Использовать подключённые модели", "Use connected models"),
            settings.ExternalModelsEnabled, enabled => operationTable.IsEnabled = enabled);
        enableExternal.IsVisible = !settings.ExternalModelsEnabled;
        operationTable.IsEnabled = settings.ExternalModelsEnabled;
        var operationsPage = Page("Operations", enableExternal, operationTable);
        var apiTextLight = new Border();
        var apiImageLight = new Border();
        Control ConnectionCard(string title, Control content, Border light) =>
            SettingsGroup(Ui.Column(15, Columns("*,19", Heading(title, 16), light), content));
        var imagePage = firstRun ? new ContentControl() : ConnectionPage(5, Ui.Column(28,
            Ui.Column(18, Columns("*,19", Heading("Image operations", 17), apiImageLight), imageConnection.View),
            Ui.Column(18, Columns("*,19", Heading(Translated("Улучшение промптов", "Prompt enhancement"), 17), apiTextLight),
                textConnectionHost, SetupLink(Locale.T("Prompt enhancer"), () => openPrompt?.Invoke(null, null), 13))));
        var cliLocation = SetupInput(Ui.Combo(new[] { "local", "remote" }, remoteHelp.IsVisible ||
            initialOperation is { } op && settings.ImageRouteFor(op) == ImageGenerationRoute.RemoteCodex ||
            initialOperation == null && settings.ImageRouteFor(AiTaskKind.GenerateImage) == ImageGenerationRoute.RemoteCodex ? "remote" : "local",
            value => Locale.T(value == "local" ? "This computer" : "ComfyUI server"), _ => { }, double.NaN));
        if (preview) cliLocation.Name = "PreviewCliLocation";
        cliLocation.Name ??= "CodexCliLocation";
        var cliImageLight = new Border();
        var cliTextLight = new Border();
        var cliTextModel = SetupInput(new ComboBox
        {
            Name = "CliTextModel", IsEnabled = false, PlaceholderText = Locale.T("Connect Codex CLI to load models."),
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<LocalCodex.TextModel>((item, _) =>
                Caption(item?.Title ?? ""))
        });
        cliTextModel.SelectionBoxItemTemplate = cliTextModel.ItemTemplate;
        var cliTextEffort = SetupInput(new ComboBox
        {
            Name = "CliTextReasoningEffort", IsEnabled = false, ItemTemplate = effort.ItemTemplate,
            SelectionBoxItemTemplate = effort.ItemTemplate
        });
        bool fillingCliText = false;
        string CliTextProvider() => CliIsRemote() ? "codex" : "local-codex";
        string? CliTextModelId() => CliIsRemote() ? serverModel.Text : localCodex.Model.Text;
        void PresentCliTextEfforts(LocalCodex.TextModel? entry)
        {
            var choices = (entry?.Efforts ?? []).Prepend("default").Distinct(StringComparer.Ordinal).ToArray();
            cliTextEffort.ItemsSource = choices;
            cliTextEffort.SelectedItem = selectedProvider == CliTextProvider() && choices.Contains(preferredEffort)
                ? preferredEffort : "default";
            cliTextEffort.IsEnabled = choices.Length > 1;
        }
        void PresentCliTextModels(IReadOnlyList<LocalCodex.TextModel> entries)
        {
            fillingCliText = true;
            cliTextModel.ItemsSource = entries;
            cliTextModel.IsEnabled = entries.Count != 0;
            var id = CliTextModelId();
            var chosen = selectedProvider == CliTextProvider() ? entries.FirstOrDefault(item => item.Id == id) : null;
            cliTextModel.SelectedItem = chosen;
            PresentCliTextEfforts(chosen);
            fillingCliText = false;
            cliTextModel.PlaceholderText = Locale.T(entries.Count == 0 ? "Connect Codex CLI to load models." : "Choose a model");
        }
        cliTextModel.SelectionChanged += (_, _) =>
        {
            if (fillingCliText || cliTextModel.SelectedItem is not LocalCodex.TextModel selected) return;
            if (selectedProvider != CliTextProvider()) preferredEffort = "default";
            if (CliIsRemote())
            {
                remotePicker.SelectedIndex = 0;
                provider.SelectedIndex = routes.IndexOf("remote");
                serverModel.Text = selected.Id;
                serverModels["codex"] = selected.Id;
            }
            else
            {
                provider.SelectedIndex = routes.IndexOf("local-codex");
                localCodex.Model.Text = selected.Id;
                shareCliExecutable = true;
            }
            catalogue = cliTextModel.Items.OfType<LocalCodex.TextModel>()
                .Select(item => new AiTaskService.ServerTextModel(item.Id, item.Efforts)).ToArray();
            fillingCliText = true;
            PresentCliTextEfforts(selected);
            fillingCliText = false;
            preferredEffort = (string)cliTextEffort.SelectedItem!;
            UpdateEfforts();
        };
        cliTextEffort.SelectionChanged += (_, _) =>
        {
            if (fillingCliText || selectedProvider != CliTextProvider() || cliTextEffort.SelectedItem is not string selected) return;
            preferredEffort = selected;
            UpdateEfforts();
        };
        var cliTextCheck = new ConnectionCheck(checkToken, async token =>
        {
            if (CliIsRemote())
            {
                var address = url.Text ?? "";
                EnsurePromptHelper(await ProbeTextServer(address, token));
                var entries = await AiTaskService.DiscoverServerModels(address, "codex", "", token);
                token.ThrowIfCancellationRequested();
                PresentCliTextModels(entries.Select(item => new LocalCodex.TextModel(item.Id, item.Id, item.Efforts ?? [], false)).ToArray());
                return entries.Length == 0 ? "The server reported no models." : "Server responded. Models loaded.";
            }
            var path = string.IsNullOrWhiteSpace(localCodex.Path.Text) ? imageConnection.CliExecutable.Text : localCodex.Path.Text;
            var local = await LocalCodex.DiscoverModelsAsync(path ?? "", token);
            token.ThrowIfCancellationRequested();
            PresentCliTextModels(local);
            return local.Count == 0 ? "The CLI reported no models." : "Codex CLI is signed in. Models loaded.";
        }, "", showHelperWarning: true, buttonText: "Check connection");
        cliTextCheck.ActionButton.Name = "CheckCliTextConnection";
        var cliLocalImage = Ui.Column(10, imageConnection.CliSettings);
        var cliRemoteImage = imageConnection.RemoteCliSettings;
        var cliLocationRow = Columns("*,*", SetupField("Run CLI on", cliLocation));
        var cliDetails = firstRun ? null : Ui.Column(22,
            cliLocationRow,
            ConnectionCard("Image operations", Ui.Column(12, cliLocalImage, cliRemoteImage), cliImageLight),
            ConnectionCard("Text enhancement", Ui.Column(12,
                SetupColumns(SetupField("Model", cliTextModel), SetupField("Reasoning effort", cliTextEffort)),
                cliTextCheck.View), cliTextLight));
        Control cliConnectionPage = preview || cliDetails == null ? new ContentControl() : ConnectionPage(11, cliDetails);
        bool CliIsRemote() => cliLocation.SelectedIndex == 1;
        var setupServer = Disclosure("ComfyUI server", firstRun ? serverPanel : new Border(), out var setupServerToggle);
        var setupTextIndicator = new Border();
        Control setupPage = new ContentControl();
        if (firstRun)
        {
            void RefreshSetupServer() => setupServer.IsVisible = selectedProvider is not ("direct" or "local-codex")
                || imageConnection.RouteFor(AiTaskKind.GenerateImage) is ImageGenerationRoute.ComfyWorkflow or ImageGenerationRoute.RemoteCodex;
            provider.SelectionChanged += (_, _) => RefreshSetupServer();
            imageConnection.RouteChanged += RefreshSetupServer;
            RefreshSetupServer();
            textConnectionCheck.Changed += () => setupTextIndicator.Child = CheckStatus(textConnectionCheck);
            var title = Heading("Connections", 25);
            title.MinHeight = 38;
            title.VerticalAlignment = VerticalAlignment.Center;
            var content = Ui.Column(14, title,
                SetupSection("Prompt enhancer", Ui.Column(12, promptConfiguration, textConnectionCheck.View), setupTextIndicator),
                SetupSection("Image operations", Ui.Column(12, imageConnection.SetupView, setupServer), imageConnection.SetupIndicator),
                Disclosure("Built-in models", localModels, out _));
            content.Margin = new Thickness(34, 20, 34, 20);
            content.MaxWidth = 1090;
            setupPage = Scroll(content);
        }
        var body = new StudioSettingsPages(
            [serverConnectionPage, modelPage, promptPage, editorPage, new ContentControl(), imagePage, operationsPage, performancePage,
                previewFiles, setupPage, new ContentControl(), cliConnectionPage, generationsPage],
            firstRun ? 9 : page == GenerationsPageIndex ? GenerationsPageIndex : page == 10 ? 5 : page == 11 ? 11 : page is 4 or 8 ? 6 : Math.Clamp(page, 0, 7));
        void ScheduleComfyCheck() => comfyCheck.Schedule(() => !preview && body.SelectedIndex is 0 or 1 or 6 && !url.IsFocused && !string.IsNullOrWhiteSpace(url.Text));
        void ScheduleTextCheck()
        {
            if (preview || firstRun || body.SelectedIndex != 2) return;
            if (selectedProvider == "direct")
            {
                if (textCatalog.Models.Count > 0) PresentDirectCatalog();
            }
            else textConnectionCheck.Schedule(() => body.SelectedIndex == 2 && selectedProvider != "direct" &&
                (!url.IsFocused || selectedProvider == "local-codex"));
        }
        void RefreshCliLocation()
        {
            var remote = CliIsRemote();
            cliLocalImage.IsVisible = !remote;
            if (!firstRun) cliRemoteImage.IsVisible = remote;
            if (remote) imageConnection.CliCheck.Reset();
            if (body.SelectedIndex == 11)
            {
                if (cliTextCheck.Passed) PresentCliTextModels(cliTextModel.Items.OfType<LocalCodex.TextModel>().ToArray());
                else cliTextCheck.Schedule(() => body.SelectedIndex == 11 &&
                    (!CliIsRemote() || !url.IsFocused && !string.IsNullOrWhiteSpace(url.Text)));
                if (!remote) imageConnection.CliCheck.Schedule(() => body.SelectedIndex == 11 && !CliIsRemote());
                else if (!imageConnection.RemoteCliCheck.Passed) imageConnection.RemoteCliCheck.Schedule(
                    () => body.SelectedIndex == 11 && CliIsRemote() && !url.IsFocused && !string.IsNullOrWhiteSpace(url.Text));
            }
            RefreshCliLights();
        }
        void ResetCliText()
        {
            cliTextCheck.Reset();
            PresentCliTextModels([]);
        }
        void RefreshCliLights()
        {
            cliTextLight.Child = cliTextCheck.Light();
            cliImageLight.Child = CliIsRemote()
                ? imageConnection.RemoteCliCheck.Light()
                : imageConnection.CliCheck.Light();
            RefreshConnectionLights(11, () => CliIsRemote()
                ? imageConnection.RemoteCliCheck.Light() : imageConnection.CliCheck.Light());
        }
        void RefreshApiLights()
        {
            apiTextLight.Child = ConnectionLight(textCatalog.CheckMessage, textCatalog.Connected);
            apiImageLight.Child = ConnectionLight(imageConnection.ApiCheckMessage, imageConnection.ApiConnected);
            bool? combined = textCatalog.Connected == false || imageConnection.ApiConnected == false ? false :
                textCatalog.Connected == true || imageConnection.ApiConnected == true ? true : null;
            RefreshConnectionLights(5, () => ConnectionLight("API", combined));
        }
        if (!firstRun)
        {
            textCatalog.CheckChanged += RefreshApiLights;
            imageConnection.ApiCheckChanged += RefreshApiLights;
            comfyCheck.Changed += () =>
            {
                status.IsVisible = !comfyCheck.Failed;
                RefreshConnectionLights(0, comfyCheck.Light);
            };
            imageConnection.CliCheck.Changed += RefreshCliLights;
            imageConnection.RemoteCliCheck.Changed += RefreshCliLights;
            cliTextCheck.Changed += RefreshCliLights;
            cliLocation.SelectionChanged += (_, _) => { ResetCliText(); RefreshCliLocation(); };
            localCodex.Path.TextChanged += (_, _) => { if (!CliIsRemote()) ResetCliText(); };
            imageConnection.CliExecutable.TextChanged += (_, _) => { if (!CliIsRemote()) { ResetCliText(); RefreshCliLocation(); } };
            provider.SelectionChanged += (_, _) => ScheduleTextCheck();
            remotePicker.SelectionChanged += (_, _) => ScheduleTextCheck();
            foreach (var input in new[] { url, sessionKey, keyEnvironment, serverUrl, localCodex.Path })
                input.TextChanged += (_, _) => ScheduleTextCheck();
            var cliTextServer = url.Text?.Trim();
            url.TextChanged += (_, _) =>
            {
                var address = url.Text?.Trim();
                if (address != cliTextServer)
                {
                    cliTextServer = address;
                    if (CliIsRemote()) ResetCliText();
                }
                if (!url.IsFocused) ScheduleComfyCheck();
            };
            url.LostFocus += (_, _) => { ScheduleComfyCheck(); ScheduleTextCheck(); if (CliIsRemote()) RefreshCliLocation(); };
            timeout.ValueChanged += (_, _) => { comfyCheck.Reset(); ScheduleComfyCheck(); };
            RefreshApiLights();
            RefreshCliLights();
            RefreshConnectionLights(0, comfyCheck.Light);
        }
        showComfyKey = () =>
        {
            if (firstRun) setupServerToggle.IsChecked = true;
            else openRelated?.Invoke(0);
            credentials.IsExpanded = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { sessionKey.BringIntoView(); sessionKey.Focus(); });
        };
        var validation = Ui.Label("", Avalonia.Media.Brushes.Orange);
        validation.IsVisible = false; validation.MaxWidth = 520; validation.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var search = SetupInput(new TextBox { Name = "SettingsSearch", PlaceholderText = Locale.T("Search settings…"), MaxLength = 120,
            Margin = new Thickness(0, 12, 0, 9) });
        search.CornerRadius = Palette.FieldRadius;
        search.Padding = GenerationCapsulePadding;
        var matches = new ListBox { Name = "SettingsMatches", IsVisible = false, MaxHeight = 165 };
        var anchors = new List<(string Title, string Keywords, int Page, Control Target, Expander? Section, Action? Select)>
        {
            ("ComfyUI server", "connection address url сервер подключение", 0, url, null, null),
            ("Connection timeout", "seconds", 0, timeout, null, null),
            ("Comfy credits API key", "ключ токен авторизация", 0, sessionKey, credentials, null),
            ("Operations", "назначение модель default", 6, operationTable, null, null),
            ("Models", "checkpoint vae encoder файлы веса", 1, models, null, null),
            ("Show AI context bounds", "output selection выделение контекст", 3, showContext, null, null),
            (contextPaddingLabel, "generations margin area выделение контекст отступ генерация", GenerationsPageIndex, contextPercent, null, null),
            ("Prompt provider", "улучшение промт cli api", 2, provider, null, null),
            ("Text model", "chatgpt luna comfy credits", 2, provider, null, null),
            ("Direct text API", "connection endpoint key catalog URL каталог прямое подключение", 5, apiUrl, null, null),
            ("Reasoning effort", "reasoning рассуждение", 2, effort, null, null),
            ("Response options", "token limit токены", 2, tokens, null, null),
            ("System instructions", "системный промт", 2, instructions, null, () => { ToggleInstructions(true); ShowInstructions(false); }),
            ("Image generation", "api cli подключение генерация изображений", 5, imageConnection.ApiUrl, null, null),
            ("Language", "language russian english русский английский язык", 3, languagePicker, null, null),
            ("Interface theme", "appearance light dark neutral classic graphite оформление тема светлая тёмная графит", 3, themePicker, null, null),
            ("Accent color", "color accent blue mint lilac terracotta цвет акцент синий мятный сиреневый терракотовый", 3, accentOptions, null, null),
            ("Icon style", "appearance outline filled иконки линейные заливка", 3, iconPicker, null, null),
            ("Workspace layout", "classic modern tools panels классическая новая панели раскладка", 3, layoutPicker, null, null),
            ("AI tools", "toolbar prompts variants ии запрос варианты инструменты холст", 3, labels, null, null),
            (rememberPromptsLabel, "remember save drafts prompt промпт промт черновики сохранение", 3, rememberPrompts, null, null),
            (gpuLabel, "GPU CPU SAM ViTMatte DirectML видеокарта выделение", 7, selectionGpu, null, null),
            (rasterGpuLabel, "GPU CPU OpenCL Gaussian RGB16 видеокарта ускорение фильтры", 7, rasterGpu, null, null),
            (editorGpuLabel, "GPU CPU OpenCL rendering brush effects видеокарта ускорение холст кисть эффекты", 7, editorGpu, null, null),
            ("Group side panels in tabs", "панели вкладки", 3, groupedPanels, null, null),
            ("Automatically refresh linked files", "обновление связь", 3, linkedSources, null, null),
            ("Check for updates", "обновления", 3, updates, null, null)
        };
        var creditAnchors = new HashSet<int>();
        foreach (var pack in fileProfiles)
        {
            if (pack.Engine.PaidApi) creditAnchors.Add(anchors.Count);
            anchors.Add((pack.Name, pack.Engine.Id + " model модель", 1, models, null, () => SelectFileProfile(pack)));
        }
        var history = new Stack<int>();
        void OpenMatch()
        {
            if (matches.SelectedItem is not ListBoxItem { Tag: int index }) return;
            var entry = anchors[index];
            search.Text = "";
            Navigate(entry.Page, false);
            if (revealConnection.TryGetValue(entry.Page, out var reveal)) reveal(true);
            if (entry.Section != null) entry.Section.IsExpanded = true;
            entry.Select?.Invoke();
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { entry.Target.BringIntoView(); entry.Target.Focus(); });
        }
        search.TextChanged += (_, _) =>
        {
            var words = (search.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            matches.Items.Clear();
            matches.IsVisible = words.Length > 0;
            if (!matches.IsVisible) return;
            for (int i = 0; i < anchors.Count; i++)
            {
                var entry = anchors[i];
                if (creditAnchors.Contains(i) && !HasCredits()) continue;
                if (words.All(word => (Locale.T(entry.Title) + " " + entry.Title + " " + entry.Keywords).Contains(word, StringComparison.OrdinalIgnoreCase)))
                    matches.Items.Add(new ListBoxItem { Content = Locale.T(entry.Title), Tag = i, Padding = new Thickness(8, 4) });
            }
            if (matches.ItemCount == 0) matches.Items.Add(new ListBoxItem { Content = Locale.T("No matching settings"), IsEnabled = false });
            matches.SelectedIndex = 0;
        };
        matches.PointerReleased += (_, _) => OpenMatch();
        matches.KeyDown += (_, e) => { if (e.Key == Key.Enter) { OpenMatch(); e.Handled = true; } };
        search.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (!matches.IsVisible) return;
            if (e.Key == Key.Enter) { OpenMatch(); e.Handled = true; }
            else if (e.Key == Key.Down) { matches.Focus(); e.Handled = true; }
            else if (e.Key == Key.Escape) { search.Text = ""; e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        var scope = Caption("");
        var back = Ui.TextButton("‹ Back", () => { });
        back.Content = Ui.Row(5, Chevron(Icons.ChevronLeft), Caption("Back"));
        Avalonia.Automation.AutomationProperties.SetName(back, Locale.T("Back"));
        back.IsVisible = false;
        back.HorizontalAlignment = HorizontalAlignment.Left;
        back.Margin = new Thickness(34, 12, 0, -12);
        void Navigate(int index, bool preserveContext)
        {
            if (firstRun || index == body.SelectedIndex) return;
            if (preserveContext) history.Push(body.SelectedIndex);
            else history.Clear();
            body.SelectedIndex = index;
        }
        openRelated = index =>
        {
            Navigate(index, !revealConnection.ContainsKey(body.SelectedIndex) || !revealConnection.ContainsKey(index));
            if (revealConnection.TryGetValue(index, out var reveal)) reveal(true);
        };
        back.Click += (_, _) =>
        {
            if (!history.TryPop(out var route)) return;
            body.SelectedIndex = route;
        };
        openPrompt = (pack, task) =>
        {
            RefreshPromptProfiles(pack ?? promptPack);
            Navigate(2, true);
            if (task is { } operation)
            {
                ToggleInstructions(true);
                ShowInstructions(operation != AiTaskKind.GenerateImage);
                (editingInstructions ? otherInstructions : instructions).Focus();
            }
        };

        EngineProfile? EngineForOperation(AiTaskKind task)
        {
            var key = task.ToString();
            var id = taskDrafts.GetValueOrDefault(key) ?? settings.EngineForTask(task);
            var assigned = service.Engines.Profiles.FirstOrDefault(pack => pack.Id == id && ImageOperationModels.Supports(pack, task));
            if (!changedAssignments.Contains(key) && settings.AiTaskModelKeys.TryGetValue(key, out var savedKey))
            {
                var matching = service.Engines.ImageModels(task, assigned, CurrentFiles(), routeDrafts)
                    .FirstOrDefault(choice => choice.ModelKey == savedKey);
                if (matching != null) return matching.Engine;
            }
            if (assigned == null && id == null && task == AiTaskKind.Upscale && ServerMatchesDraft() && HasCredits() &&
                service.ServerCapabilities?.NodeTypes.Contains(PartnerNodes.NanoBananaUpscale) == true)
                return service.Engines.Find("nano-banana-3-upscale");
            var preferred = service.Engines.Find(defaultEngineId);
            return assigned ?? (preferred != null && ImageOperationModels.Supports(preferred, task) ? preferred :
                service.Engines.Profiles.FirstOrDefault(pack => !pack.PaidApi && ImageOperationModels.Supports(pack, task))
                ?? service.Engines.Profiles.FirstOrDefault(pack => ImageOperationModels.Supports(pack, task)));
        }

        ImageModelChoice? OperationDefault(AiTaskKind task)
        {
            return imageConnection.RouteFor(task) switch
            {
                ImageGenerationRoute.BuiltIn => ImageOperationModels.LocalSelection(settings),
                ImageGenerationRoute.ComfyWorkflow => ImageOperationModels.ComfyDefault(service.Engines, task,
                    EngineForOperation(task), CurrentFiles(), workflowDraft, ServerMatchesDraft() ? service.ServerCapabilities : null),
                _ => imageConnection.DefaultModel(task)
            };
        }
        bool ServerMatchesDraft() => service.ConnectionState == ComfyConnectionState.Connected &&
            ComfyAddress()?.ToString() == service.ConnectedServerUrl;
        ComfyServerAddress? ComfyAddress()
        {
            try { return ComfyServerAddress.Parse(url.Text ?? ""); }
            catch (FormatException) { return null; }
        }
        bool HasCredits()
        {
            try { return ComfyAddress() is { } address && !string.IsNullOrWhiteSpace(DraftCredential(address)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { return false; }
        }
        ImageModelChoice[] OperationChoices(AiTaskKind task, ImageModelChoice? current, bool onlyCurrent = false) =>
            ImageOperationModels.Choices(service, task, EngineForOperation(task), CurrentFiles(), workflowDraft, settings,
                ServerMatchesDraft(), HasCredits(), imageConnection.ModelOptions(task), current, onlyCurrent, hiddenModels);
        void Assign(AiTaskKind task, ImageModelChoice chosen)
        {
            if (workflowDraft.Assignments.ContainsKey(task) && EngineForOperation(task) is { } previous)
                workflowDraft.AssignedEngines.TryAdd(task, previous.Id);
            if (chosen.Route == ImageGenerationRoute.ComfyWorkflow)
            {
                if (!chosen.AssignedWorkflow && chosen.FileSlot is { } slot) models.UseFile(slot, chosen.Identifier);
                taskDrafts[task.ToString()] = chosen.Engine.Id;
                changedAssignments.Add(task.ToString());
                routeDrafts[chosen.ModelKey] = chosen.Engine.Id;
                if (chosen.AssignedWorkflow) workflowDraft.FactoryDefaults.Remove(task);
                else if (workflowDraft.Assignments.ContainsKey(task)) workflowDraft.FactoryDefaults.Add(task);
            }
            imageConnection.SetDefault(task, chosen);
        }

        void RenderOperations()
        {
            if (body.SelectedIndex != 6 || preview) return;
            bool ru = Locale.Language == "ru";
            var noGeneration = OperationChoices(AiTaskKind.GenerateImage, OperationDefault(AiTaskKind.GenerateImage)).Length == 0;
            var noEditing = OperationChoices(AiTaskKind.ImageEdit, OperationDefault(AiTaskKind.ImageEdit)).Length == 0;
            var unavailable = noGeneration && noEditing;
            Control Row(AiTaskKind task, string title)
            {
                var saved = OperationDefault(task);
                var options = OperationChoices(task, saved);
                var picker = new ComboBox { Name = "DefaultModel" + task, PlaceholderText = Locale.T("Choose a model") };
                AiGenerationControls.PresentImageModels(picker, options, compactSelection: true);
                SetupInput(picker);
                picker.HorizontalAlignment = HorizontalAlignment.Stretch;
                picker.Width = double.NaN;
                picker.Height = 34;
                picker.SelectedItem = options.FirstOrDefault(choice => choice.SelectionKey == saved?.SelectionKey);
                picker.SelectionChanged += (_, _) =>
                {
                    if (picker.SelectedItem is not ImageModelChoice chosen) return;
                    Assign(task, chosen);
                    if (task != AiTaskKind.ImageEdit) return;
                    foreach (var edit in AiSetupWizard.EditTasks)
                    {
                        var prior = OperationDefault(edit);
                        // Keep intentional exceptions and custom workflows when changing the common editing model.
                        if (prior?.AssignedWorkflow == true || prior != null && prior.SelectionKey != saved?.SelectionKey &&
                            (settings.AiTaskEngineIds.ContainsKey(edit.ToString()) || settings.ImageOperationRoutes.ContainsKey(edit) ||
                             changedAssignments.Contains(edit.ToString()))) continue;
                        var match = OperationChoices(edit, prior).FirstOrDefault(c => c.SelectionKey == chosen.SelectionKey);
                        if (match != null) Assign(edit, match);
                    }
                };
                Control field = picker;
                if (options.Length == 0)
                {
                    picker.IsVisible = false;
                    picker.IsEnabled = false;
                    // One library action for both tasks while no image models are available.
                    if (unavailable && task == AiTaskKind.GenerateImage) return picker;
                    var link = SettingsAction(ru ? "Выбрать в библиотеке" : "Choose from library", () =>
                    {
                        library = "ComfyUI";
                        category = task == AiTaskKind.Upscale ? 1 : task == AiTaskKind.ObjectSelection ? 2 : 0;
                        selectedFileProfile = null;
                        filesExpanded = false;
                        openRelated?.Invoke(1);
                    });
                    link.Name = "LibraryFor" + task;
                    link.HorizontalAlignment = HorizontalAlignment.Left;
                    field = Ui.Column(0, picker, link);
                }
                var labels = Ui.Column(8);
                if (unavailable && task == AiTaskKind.ImageEdit)
                    labels.Children.Add(Ui.Label(Translated("Создание изображений", "Image generation")));
                var text = Ui.Label(title);
                text.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
                labels.Children.Add(text);
                labels.VerticalAlignment = field.VerticalAlignment = VerticalAlignment.Center;
                return Columns("2*,3*", labels, field);
            }

            var commonEdit = OperationDefault(AiTaskKind.ImageEdit);
            var resetEdits = Ui.TextButton("Use the default editing model for all", () =>
            {
                var chosen = OperationDefault(AiTaskKind.ImageEdit);
                if (chosen == null) return;
                foreach (var edit in AiSetupWizard.EditTasks)
                {
                    var compatible = OperationChoices(edit, OperationDefault(edit))
                        .FirstOrDefault(option => option.SelectionKey == chosen.SelectionKey);
                    if (compatible != null) Assign(edit, compatible);
                }
                RenderOperations();
            });
            resetEdits.Name = "ResetEditingModels";
            resetEdits.HorizontalAlignment = HorizontalAlignment.Left;
            resetEdits.IsEnabled = commonEdit != null &&
                OperationChoices(AiTaskKind.ImageEdit, commonEdit).Any(option => option.SelectionKey == commonEdit.SelectionKey);
            var advanced = Ui.Column(16);
            var missing = new List<string>();
            foreach (var task in AiSetupWizard.EditTasks)
            {
                var label = Locale.T(task.DisplayName());
                if (OperationChoices(task, OperationDefault(task)).Length == 0) missing.Add(label);
                else advanced.Children.Add(Row(task, label));
            }
            foreach (var task in new[] { AiTaskKind.DecomposeImage, AiTaskKind.GenerateSvg })
                if (OperationChoices(task, OperationDefault(task)).Length != 0)
                    advanced.Children.Add(Row(task, Locale.T(task.DisplayName())));
            var repairOptions = OperationChoices(AiTaskKind.ImageEdit, OperationDefault(AiTaskKind.ImageEdit))
                .Where(choice => choice.Available).ToArray();
            var repairs = repairOptions.Select(choice => (Name: $"{Locale.T(choice.Name)} · {Locale.T(choice.ConnectionLabel)}",
                Key: choice.SelectionKey)).ToList();
            if (ServerMatchesDraft() && PanoramaAnyAngle.Available(service))
                repairs.Insert(0, (MainWindow.AnyAngleModelName, "panorama-anyangle-local"));
            var selectedRepair = repairs.FindIndex(item => item.Key == cameraRepairModelKey);
            if (cameraRepairModelKey == null && repairs.Count > 0)
                selectedRepair = repairs[0].Key == "panorama-anyangle-local" ? 0 :
                    Math.Max(0, repairs.FindIndex(item => item.Key == OperationDefault(AiTaskKind.ImageEdit)?.SelectionKey));
            var repairPicker = new ComboBox { Name = "DefaultModelCameraRestore", ItemsSource = repairs.Select(item => item.Name).ToArray(),
                PlaceholderText = Translated("Выберите доступную модель", "Choose an available model"),
                IsEnabled = repairs.Count > 0, SelectedIndex = selectedRepair };
            repairPicker.SelectionChanged += (_, _) =>
            {
                if (repairPicker.SelectedIndex >= 0) cameraRepairModelKey = repairs[repairPicker.SelectedIndex].Key;
            };
            var repairRow = Columns("2*,3*", Ui.Label(Locale.T("Restore Viewpoint with AI")), SetupInput(repairPicker));
            repairRow.IsVisible = repairPicker.IsEnabled;
            advanced.Children.Add(repairRow);
            if (!repairPicker.IsEnabled) missing.Add(Locale.T("Restore Viewpoint with AI"));
            if (missing.Count > 0)
            {
                var note = Caption(string.Join("   ·   ", missing));
                note.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
                advanced.Children.Add(Ui.Column(7, Heading(Translated("Нужна совместимая модель", "Requires a compatible model"), 13), note));
            }
            operationTable.Child = AiSetupWizard.OperationLayout(Row, advanced, () => openPrompt?.Invoke(null, null),
                advancedOpen, value => advancedOpen = value, resetEdits, unavailable);
        }

        void RenderModels()
        {
            if (firstRun) return;
            var categories = Ui.Column(7);
            var modelMaster = Ui.Column(12);
            modelMaster.Name = "ModelCatalog";
            if (openModelHost != null) openModelHost.Child = null;
            openModelHost = null;
            modelUsage.Children.Clear();
            var files = CurrentFiles();
            var catalog = ServerMatchesDraft() ? service.ServerCapabilities : null;
            var directProfiles = AiGenerationControls.VisibleOperations.Where(AiGenerationControls.IsOperationEnabled)
                .SelectMany(imageConnection.ModelOptions)
                .Where(choice => choice.Direct != null).DistinctBy(choice => (choice.SelectionKey,
                    Role: ImageOperationModels.IsUtility(choice.Direct!.Task) ? (AiTaskKind?)choice.Direct.Task : null))
                .Select(choice => new ModelFileProfile(choice.Engine,
                    ImageOperationModels.IsUtility(choice.Direct!.Task) ? choice.Direct.Task : null,
                    choice.Name + " · " + Locale.T(choice.ConnectionLabel), DeliveryKey: choice.SelectionKey));
            var profiles = fileProfiles.SelectMany(pack =>
            {
                if (pack.Engine.PaidApi || pack.Tool is not { } tool || catalog == null || pack.Engine.Id == "seedvr2-native") return [pack];
                var variants = ImageOperationModels.InstalledUtilityModels(service.Engines, pack.Engine, tool, catalog)
                    .Select(choice => new ModelFileProfile(pack.Engine, tool, choice.Name, choice)).ToArray();
                return variants.Length > 0 ? variants : [pack];
            }).Concat(directProfiles).ToArray();
#if DEBUG
            if (preview && selectedFileProfile is { DeliveryKey: not null } sample)
                profiles = [sample, .. profiles.Where(p => p.DeliveryKey != sample.DeliveryKey)];
#endif
            if (!preview && !firstRun)
            {
                bool isCloud = ComfyAddress()?.IsCloud == true;
                if (isCloud && library == "ComfyUI") library = "Cloud";
                if (library == "Cloud" && catalog == null) library = "Composa";
                if (!isCloud && library == "Cloud") library = "ComfyUI";
                if (library is "CLI" or "API" && !profiles.Any(p => LibraryFor(p) == library)) library = "ComfyUI";
                modelTabs.Child = AiSetupWizard.Tabs(library, key =>
                {
                    filesExpanded = false;
                    library = key;
                    selectedFileProfile = null;
                    RenderModels();
                }, ("Composa", "Composa", true), ("ComfyUI", "ComfyUI", !isCloud),
                    ("Cloud", "Comfy Cloud", isCloud && catalog != null), ("API", "API", profiles.Any(p => LibraryFor(p) == "API")),
                    ("CLI", "Codex CLI", profiles.Any(p => LibraryFor(p) == "CLI")));
                externalLibrary.IsVisible = manageConnection.IsVisible = library != "Composa";
                builtInLibrary.IsVisible = library == "Composa";
                if (library == "Composa")
                {
                    externalLibrary.Child = null;
                    return;
                }
                profiles = profiles.Where(p => LibraryFor(p) == (library == "Cloud" ? "ComfyUI" : library)).ToArray();
                categories.IsVisible = library is "ComfyUI" or "Cloud";
                if (categories.IsVisible)
                {
                    if (selectedFileProfile != null) category = Category(selectedFileProfile);
                    categories.Children.Clear();
                    void Section(int key, string ru, string en, Icons.Icon icon)
                    {
                        var item = NavigationButton(Locale.Language == "ru" ? ru : en, icon, () =>
                        {
                            selectedFileProfile = null;
                            filesExpanded = false;
                            category = key;
                            RenderModels();
                        });
                        item.Name = "ModelCategory" + key;
                        item.IsEnabled = profiles.Any(p => Category(p) == key);
                        if (key == category) item.Background = Palette.SettingsSelection;
                        categories.Children.Add(item);
                    }
                    Section(0, "Создание и правка", "Create and edit", Icons.Image);
                    Section(1, "Апскейл", "Upscale", Icons.ZoomIn);
                    Section(2, "Выделение и отделение от фона", "Selection and background removal", Icons.Mask);
                    profiles = profiles.Where(p => Category(p) == category).ToArray();
                }
            }
            var previous = selectedFileProfile;
            var currentPack = previous ?? profiles.FirstOrDefault(profile => profile.Engine.Id == defaultEngineId) ?? profiles.FirstOrDefault();
            selectedFileProfile = currentPack == null ? null : profiles.FirstOrDefault(profile => profile.Engine.Id == currentPack.Engine.Id && profile.DeliveryKey == currentPack.DeliveryKey &&
                profile.Tool == currentPack.Tool && (profile.File is not { FileSlot: { } slot } file ||
                    WorkflowModels.ResolveSlot(slot, files.GetValueOrDefault(slot.Key) ?? slot.Default,
                        catalog!.ModelChoices[slot.LoaderKey]) == file.Identifier))
                ?? profiles.FirstOrDefault(profile => profile.Engine.Id == currentPack.Engine.Id && profile.DeliveryKey == currentPack.DeliveryKey && profile.Tool == currentPack.Tool)
                ?? profiles.FirstOrDefault();
            var selected = selectedFileProfile;
            models.IsVisible = selected != null && !selected.Engine.PaidApi && selected.DeliveryKey == null;
            regionOptions.Children.Clear();
            if (selected is { Tool: null })
            {
                var id = selected.DeliveryKey ?? selected.Engine.Id;
                var method = regionModes.GetValueOrDefault(id, settings.RegionMode(id));
                regionOptions.Children.Add(Heading(preview ? Locale.T("AI regions") + " · BBoxes" : "AI regions", 13));
                var buttons = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 2 };
                foreach (var mode in Enum.GetValues<RegionDelivery>())
                {
                    var button = Ui.TextButton(mode == RegionDelivery.Coordinates ? "Coordinates" : "Mark source image",
                        () => { regionModes[id] = mode; RenderModels(); });
                    button.Name = "Region_" + mode;
                    button.Background = mode == method ? Palette.Selected : Palette.PanelRaised;
                    button.BorderBrush = mode == method ? Palette.SettingsLink : Palette.SettingsFieldLine;
                    button.BorderThickness = new Thickness(1);
                    button.HorizontalAlignment = HorizontalAlignment.Stretch;
                    Grid.SetColumn(button, mode == RegionDelivery.Coordinates ? 0 : 1);
                    buttons.Children.Add(button);
                }
                regionOptions.Children.Add(buttons);
                regionOptions.Children.Add(Caption("Preview"));
                var doc = editor?.Session?.Document;
                if (doc != null && doc.PromptRegions.Any(r => r.Enabled))
                {
                    using var original = Composa.Rendering.DocumentRenderer.Flatten(doc);
                    using var source = Composa.Rendering.Pixels.DisplayCopy(original);
                    var enabled = doc.PromptRegions.Where(r => r.Enabled).ToArray();
                    if (method == RegionDelivery.Overlay) RegionPrompt.Draw(source,enabled);
                    var thumbnail = Ui.ToAvaloniaBitmap(source, 240);
                    var image = new Image { Source = thumbnail, Width = 140, Height = 88, Stretch = Avalonia.Media.Stretch.Uniform };
                    image.DetachedFromVisualTree += (_, _) => thumbnail.Dispose();
                    var descriptions = Ui.Column(3);
                    foreach (var r in enabled)
                    {
                        string prefix = method == RegionDelivery.Overlay ? r.Ink.Name :
                            $"[{(int)Math.Round(1000d*r.Top/doc.Height)}, {(int)Math.Round(1000d*r.Left/doc.Width)}, {(int)Math.Round(1000d*r.Bottom/doc.Height)}, {(int)Math.Round(1000d*r.Right/doc.Width)}]";
                        descriptions.Children.Add(Caption($"{r.Number} · {prefix} · {r.Prompt}"));
                    }
                    regionOptions.Children.Add(Columns("Auto,*", image, descriptions));
                }
#if DEBUG
                else if (owner.DataContext is AiSetupWizard example) regionOptions.Children.Add(example.RegionSample(method));
#endif
                else regionOptions.Children.Add(Caption("Draw an AI region to preview the request."));
            }
            if (selected != previous && selected is { DeliveryKey: null, Engine.PaidApi: false } first)
                models.ShowFilesFor(first.Engine, first.Tool);
            modelHeading.IsVisible = preview;
            modelHeading.Text = selected?.Name ?? Locale.T("No configurable model files");
            if (!preview)
            {
                bool ruCatalog = Locale.Language == "ru";
                string L(string ru, string en) => ruCatalog ? ru : en;
                bool Installed(ModelFileProfile pack) => pack.File != null || catalog != null &&
                    ComfyModelPicker.FileSlots(service.Engines, pack.Engine, pack.Tool).All(slot =>
                        catalog.ModelChoices.TryGetValue(slot.LoaderKey, out var available) &&
                        WorkflowModels.ResolveSlot(slot, files.GetValueOrDefault(slot.Key) ?? slot.Default, available) != null);
                if (library == "Cloud")
                {
                    var offered = AiGenerationControls.VisibleOperations.Where(AiGenerationControls.IsOperationEnabled)
                        .SelectMany(task => ImageOperationModels.Choices(service, task, EngineForOperation(task), files,
                            workflowDraft, settings, ServerMatchesDraft(), HasCredits(), [], null, hidden: new HashSet<string>())
                            .Where(c => c.Available).Select(c =>
                            (c.Engine.Id, Role: ImageOperationModels.IsUtility(task) ? (AiTaskKind?)task : null))).ToHashSet();
                    profiles = profiles.Where(p => offered.Contains((p.Engine.Id, p.Tool)) && (p.Engine.PaidApi || Installed(p))).ToArray();
                    if (profiles.Length == 0) modelMaster.Children.Add(Caption(L("Нет доступных моделей", "No models available")));
                }
                var groups = profiles.GroupBy(pack => pack.Engine.PaidApi ? 3 : pack.DeliveryKey != null ? 0 :
                    Installed(pack) ? 1 : 2).OrderBy(g => g.Key);
                foreach (var group in groups)
                {
                    var header = Heading(group.Key switch
                    {
                        1 => library == "Cloud" ? "Comfy Cloud" : L("Установлены", "Installed"),
                        2 => catalog == null ? L("Каталог ComfyUI", "ComfyUI catalog") : L("Доступны для установки", "Available to install"),
                        3 => "ComfyUI credits",
                        _ => L("Подключены", "Connected")
                    }, 15);
                    if (modelMaster.Children.Count > 0) header.Margin = new Thickness(0, 10, 0, 0);
                    modelMaster.Children.Add(group.Key == 2 && catalog != null ? header :
                        Columns("*,Auto", header, Caption(L("Показывать в редакторе", "Show in editor"))));
                    foreach (var pack in group.OrderBy(p => AiSetupWizard.ModelOrder(p.Engine.Id)))
                    {
                        var engine = pack.Engine;
                        var key = pack.DeliveryKey ?? pack.File?.SelectionKey ?? engine.Id + pack.Tool;
                        bool showing = library != "Cloud" && selected == pack && filesExpanded;
                        void ShowFiles()
                        {
                            if (library == "Cloud" || engine.PaidApi && pack.Tool != null) return;
                            if (showing) { filesExpanded = false; RenderModels(); return; }
                            if (pack.File is { FileSlot: { } slot } file) models.UseFile(slot, file.Identifier);
                            SelectFileProfile(pack);
                        }
                        var buttons = Ui.Row(14);
                        buttons.VerticalAlignment = VerticalAlignment.Center;
                        if (group.Key == 2 && catalog != null)
                            buttons.Children.Add(SetupLink(L("Установить", "Install"), ShowFiles));
                        if (group.Key != 2 || catalog == null)
                        {
                            var endpoint = ComfyAddress()?.ToString() ?? "";
                            var modelId = pack.DeliveryKey ?? pack.File?.SelectionKey ??
                                service.Engines.ModelFor(pack.Engine, pack.Tool ?? AiTaskKind.GenerateImage, files).SelectionKey;
                            var visibility = ImageOperationModels.VisibilityKey(pack.DeliveryKey == null ? endpoint : "", modelId);
                            var visible = Ui.Switch("",
                                !hiddenModels.Contains(visibility), enabled =>
                                {
                                    if (enabled) hiddenModels.Remove(visibility); else hiddenModels.Add(visibility);
                                    QueueRefresh();
                                });
                            visible.Name = "ShowImageModel";
                            Locale.Tip(visible, ruCatalog ? "Показывать в списках моделей" : "Show in model lists");
                            if (endpoint == ManagedComfy.Endpoint && pack.DeliveryKey == null && !pack.Engine.PaidApi &&
                                pack.Tool == null && ManagedComfy.Installation is { } managed &&
                                service.Engines.ModelSlots(pack.Engine).FirstOrDefault(s => s.Kind == EngineAssetKind.DiffusionModel) is { } primary &&
                                files.GetValueOrDefault(primary.Key, primary.Default) == primary.Default &&
                                ComfyModelInstallation.ManagedWeight(managed, primary) is { } weight)
                            {
                                var remove = SetupLink(Locale.Language == "ru" ? "Удалить" : "Delete", () => { });
                                remove.Name = "DeleteManagedWeight";
                                remove.Click += async (_, _) =>
                                {
                                    if (settingsDialog == null || SettingsTransfer.IsBusy || lifetime.IsCancellationRequested) return;
                                    var ru = Locale.Language == "ru";
                                    if (!await Prompts.Confirm(settingsDialog, ru ? "Удалить модель?" : "Delete model?",
                                        (ru ? "Файл будет удалён сразу. Общие компоненты сохранятся.\n" : "Delete this file now and keep shared components.\n") +
                                        weight, ru ? "Удалить" : "Delete") || lifetime.IsCancellationRequested) return;
                                    if (await SettingsTransfer.Run("Checking model…", (_, token) =>
                                        ComfyModelInstallation.RemoveManagedWeight(managed, primary, token)) && !lifetime.IsCancellationRequested)
                                    {
                                        hiddenModels.Add(visibility);
                                        settings.HiddenImageModels.Add(visibility);
                                        settings.Save();
                                        QueueRefresh();
                                    }
                                };
                                buttons.Children.Add(remove);
                            }
                            buttons.Children.Add(visible);
                        }
                        var displayName = pack.Name switch
                        {
                            "birefnet_v2_lite_dis5k_bf16" => "BiRefNet v2 · Lite",
                            "4x_NMKD-Siax_200k" => "NMKD Siax · ×4",
                            _ => pack.Name
                        };
                        var title = RowButton(Heading(displayName, 14), ShowFiles);
                        title.Name = "Files_" + key;
                        title.Padding = default;
                        title.MinHeight = 22;
                        title.HorizontalAlignment = HorizontalAlignment.Left;
                        if (pack.File is { } variant) Locale.Tip(title, variant.Identifier);
                        var row = Ui.Column(10);
                        string role = pack.Tool switch
                        {
                            AiTaskKind.Upscale => L("Апскейл", "Upscale"),
                            AiTaskKind.ObjectSelection => L("Выделение и отделение от фона", "Selection and background removal"),
                            _ => engine.Binding(AiTaskKind.ImageEdit) == null ? L("Создание", "Generation") : L("Создание и правка", "Create and edit")
                        };
                        var size = library == "Cloud" || engine.PaidApi ? "" : pack.Tool == null && pack.DeliveryKey == null ? AiSetupWizard.ModelSize(engine.Id) : "";
                        var info = Ui.Column(4, title, Caption(size.Length > 0 ? role + "  ·  " + size : role));
                        if (category == 0 && pack.DeliveryKey == null && library == "ComfyUI" &&
                            engine.Id is IdeogramWorkflow.EngineId or "nano-banana-3")
                        {
                            var recommend = Caption(L("Рекомендуем", "Recommended"));
                            recommend.Foreground = Palette.SettingsSuccessText;
                            recommend.VerticalAlignment = VerticalAlignment.Center;
                            var name = new WrapPanel { ItemSpacing = 12, LineSpacing = 4 };
                            info.Children.Remove(title);
                            name.Children.Add(title);
                            name.Children.Add(recommend);
                            info.Children.Insert(0, name);
                        }
                        var links = new WrapPanel { ItemSpacing = 16, LineSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
                        var line = Columns("*,Auto,Auto", info, links, buttons);
                        line.ColumnSpacing = 18;
                        line.RowDefinitions = new RowDefinitions("Auto,Auto");
                        line.SizeChanged += (_, args) =>
                        {
                            var stack = args.NewSize.Width < 590;
                            if (stack == (Grid.GetRow(links) == 1)) return;
                            Grid.SetColumnSpan(info, stack ? 2 : 1);
                            Grid.SetColumn(links, stack ? 0 : 1);
                            Grid.SetColumnSpan(links, stack ? 3 : 1);
                            Grid.SetRow(links, stack ? 1 : 0);
                            line.RowSpacing = stack && links.Children.Count > 0 ? 8 : 0;
                        };
                        row.Children.Add(line);
                        if (pack.Tool == null && pack.DeliveryKey == null)
                        {
                            var more = AiSetupWizard.ModelInfo(engine, engine.Tasks.Select(b => b.Task)
                                .Where(t => AiGenerationControls.IsOperationEnabled(t) && !ImageOperationModels.IsUtility(t)),
                                settingsDialog ?? owner, status);
                            more.IsVisible = expandedModels.Contains(key);
                            string Label() => more.IsVisible ? L("Свернуть", "Collapse") : L("Подробнее", "Details");
                            Button help = null!;
                            help = SetupLink(Label(), () =>
                            {
                                more.IsVisible = !more.IsVisible;
                                if (more.IsVisible) expandedModels.Add(key); else expandedModels.Remove(key);
                                help.Content = Label();
                            });
                            help.Name = "Details_" + key;
                            links.Children.Add(help);
                            row.Children.Add(more);
                        }
                        else
                        {
                            if (pack.Tool is { } utility)
                                row.Children.Add(AiSetupWizard.UtilityLicense(engine, pack.File?.Identifier ??
                                    service.Engines.ModelFor(engine, utility, files).Identifier, settingsDialog ?? owner, status));
                            else if (pack.DeliveryKey != null)
                                row.Children.Add(Caption("Commercial use depends on the provider terms"));
                        }
                        if (library != "Cloud" && (!engine.PaidApi && pack.DeliveryKey == null || pack.Tool == null))
                            links.Children.Add(SettingsAction(showing ? L("Закрыть параметры", "Close settings") :
                                pack.DeliveryKey != null || engine.PaidApi ? L("Области", "Regions") :
                                pack.Tool == null ? L("Файлы и области", "Files and regions") : L("Файлы модели", "Model files"), ShowFiles));
                        if (showing)
                        {
                            openModelHost = new Border { Child = modelDetails };
                            row.Children.Add(openModelHost);
                        }
                        modelMaster.Children.Add(SettingsGroup(row, 18));
                    }
                }
                externalLibrary.Child = categories.IsVisible ? AiSetupWizard.CategoryColumns(categories, modelMaster) : modelMaster;
                if (!filesExpanded) return;
            }
            if (selected == null) return;
            var compatible = AiGenerationControls.VisibleOperations.Where(task => AiGenerationControls.IsOperationEnabled(task) &&
                (selected.Tool is { } tool ? task == tool : !ImageOperationModels.IsUtility(task)) &&
                ImageOperationModels.Supports(selected.Engine, task)).ToArray();
            var assigned = compatible.Where(task =>
                imageConnection.RouteFor(task) == ImageGenerationRoute.ComfyWorkflow && EngineForOperation(task)?.Id == selected.Engine.Id &&
                OperationDefault(task)?.AssignedWorkflow != true).ToHashSet();
            if (compatible.Length == 0) return;
            modelUsage.Children.Add(Heading("Compatible operations", 14));
            var operationGrid = new Avalonia.Controls.Primitives.UniformGrid { Columns = 3, RowSpacing = 10, ColumnSpacing = 12 };
            operationGrid.Children.AddRange(compatible.Select(task =>
            {
                var caption = Caption(Locale.T(task.DisplayName()) + (assigned.Contains(task) ? " · " + Locale.T("Default model") : ""));
                if (!AiGenerationControls.IsOperationEnabled(task)) caption.Opacity = .5;
                return (Control)caption;
            }).ToArray());
            modelUsage.Children.Add(operationGrid);
        }
        void QueueRefresh()
        {
            if (refreshQueued) return;
            refreshQueued = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                refreshQueued = false;
                if (lifetime.IsCancellationRequested) return;
                RenderOperations();
                if (body.SelectedIndex == 1) RenderModels();
            }, Avalonia.Threading.DispatcherPriority.Background);
        }
        imageConnection.RouteChanged += QueueRefresh;
        textConnectionCheck.Changed += QueueRefresh;
        textCatalog.CheckChanged += QueueRefresh;
        imageConnection.ApiCheckChanged += QueueRefresh;
        imageConnection.CliCheck.Changed += QueueRefresh;
        imageConnection.RemoteCliCheck.Changed += QueueRefresh;
        comfyCheck.Changed += QueueRefresh;
        models.ChoicesChanged += QueueRefresh;

        var navTitle = Heading("Settings", 22);
        navTitle.Margin = new Thickness(10, 0, 0, 12);
        search.Margin = new Thickness(4, 0, 4, 10);
        var navigation = Ui.Column(5, navTitle, search, matches);
        navigation.Margin = new Thickness(14, 25, 14, 20);
        var destinations = new (int Page, Button Button)[]
        {
            (6, NavButton("Operations", Icons.Layers, 6)),
            (1, NavButton("Models", Icons.Image, 1)),
            (0, NavButton("Connections", Icons.Link, 0)),
            (GenerationsPageIndex, NavButton("Generations", Icons.Marquee, GenerationsPageIndex)),
            (2, NavButton("Prompt enhancer", Icons.Ai, 2)),
            (3, NavButton("Editor", Icons.Sliders, 3, Palette.Secondary)),
            (7, NavButton("Performance", Icons.Cpu, 7, Palette.Secondary))
        };
        Button NavButton(string title, Icons.Icon icon, int target, Avalonia.Media.IBrush? brush = null) =>
            NavigationButton(title, icon, () =>
            {
                if (target == 0 && !firstRun) revealConnection[0](false);
                Navigate(target, false);
            }, brush);
        foreach (var (destination, item) in destinations)
        {
            if (destination is 3 or 6)
            {
                var caption = Caption(destination == 3 ? "Composa Studio" : Translated("Инструменты ИИ", "AI tools"));
                caption.Margin = new Thickness(11, destination == 3 ? 20 : 4, 0, 5);
                navigation.Children.Add(caption);
            }
            item.Name = "PreferencesPage_" + destination;
            item.MinHeight = 41;
            item.CornerRadius = Palette.FieldRadius;
            if (item.Content is Grid row && row.Children.Last() is TextBlock label)
            {
                label.FontSize = 13;
                label.Foreground = Palette.Foreground;
            }
            navigation.Children.Add(item);
        }
        if (!firstRun && !preview && owner is MainWindow)
        {
            var restart = SetupLink(Locale.Language == "ru" ? "Запустить первичную настройку" : "Run initial setup", () =>
            {
                if (settingsDialog == null) return;
                restartSetup = true;
                settingsDialog.SubmitGeneration();
                restartSetup = false;
            }, 12);
            restart.Name = "RunInitialSetup";
            restart.Margin = new Thickness(6, 14, 0, 0);
            restart.HorizontalAlignment = HorizontalAlignment.Left;
            Locale.Tip(restart, Locale.Language == "ru" ? "Сохранить изменения и открыть мастер настройки ИИ" : "Save changes and open AI setup");
            navigation.Children.Add(restart);
        }
        var sidebar = new Border
        {
            Width = 232, Background = Palette.SettingsSidebar, BorderBrush = Palette.SettingsLine,
            BorderThickness = new Thickness(0, 0, 1, 0), Child = Scroll(navigation)
        };
        var settingsBody = new DockPanel();
        if (!firstRun)
        {
            DockPanel.SetDock(sidebar, Dock.Left);
            settingsBody.Children.Add(sidebar);
        }
        var pageHost = new DockPanel();
        DockPanel.SetDock(back, Dock.Top);
        pageHost.Children.Add(back);
        pageHost.Children.Add(body);
        settingsBody.Children.Add(pageHost);
#if DEBUG
        int? previousPromptRoute = null;
#endif
        void ShowPage()
        {
            var current = body.SelectedIndex;
            back.IsVisible = history.Count > 0 && current is not (0 or 5 or 11);
            validation.IsVisible = false;
            if (!firstRun && current == 5)
            {
                directPromptHost.Child = null;
                apiFields.IsVisible = true;
                textConnectionHost.Child = apiFields;
            }
            else if (textConnectionHost.Child != null)
            {
                textConnectionHost.Child = null;
                apiFields.IsVisible = selectedProvider == "direct";
                directPromptHost.Child = apiFields;
            }
            foreach (var (destination, button) in destinations)
            {
                var selected = current == destination ||
                    destination == 1 && current == 8 || destination == 0 && current is 5 or 11;
                button.Background = selected ? Palette.SettingsSelection : Avalonia.Media.Brushes.Transparent;
            }
            scope.Text = Locale.T(current switch
            {
                7 => "Save settings to apply acceleration changes.",
                5 or 11 => "Connection fields apply to operations using this connection.",
                9 => "You can finish setup later in Settings.",
                _ => ""
            });
#if DEBUG
            if (owner.DataContext is AiSetupWizard design)
            {
                if (current == 0 && design.EditingFromLibrary) back.IsVisible = true;
                if (design.ShowSettings(body, scope, index => Navigate(index, true), () => Navigate(1, false), () =>
                {
                    if (cliDetails!.Parent is Panel previous) previous.Children.Remove(cliDetails);
                    imageConnection.LoadPreviewModels();
                    RefreshCliLocation();
                    return cliDetails;
                }, (address, modelId, title) =>
                {
                    if (address.Length == 0)
                    {
                        if (selectedProvider == "direct" && previousPromptRoute is int previous)
                            provider.SelectedIndex = previous;
                        previousPromptRoute = null;
                        return;
                    }
                    if (selectedProvider != "direct") previousPromptRoute = provider.SelectedIndex;
                    apiUrl.Text = address;
                    apiModel.Text = modelId;
                    apiName.Text = title;
                    provider.SelectedIndex = routes.IndexOf("direct");
                }, (id, task) =>
                {
                    var profile = fileProfiles.FirstOrDefault(p => p.Engine.Id == id && p.Tool == task);
                    if (profile == null && design.DirectChoiceFor(id) is { } sample)
                        profile = new ModelFileProfile(sample.Engine, null, sample.Name, DeliveryKey: sample.SelectionKey);
                    if (profile == null) return;
                    filePageTitle.Text = design.RegionsOnly ? Locale.T("AI regions") :
                        task != null ? Locale.Language == "ru" ? "Файлы модели" : "Model files" :
                        Locale.Language == "ru" ? "Файлы и области" : "Files and regions";
                    models.PreviewUtility = design.UtilityFile;
                    SelectFileProfile(profile);
                    Navigate(8, true);
                })) return;
            }
#endif
            if (current == 1) RenderModels();
            if (current == 2)
            {
                RefreshPromptProfiles(promptPack);
                promptInstructions.IsVisible = promptModelList.IsVisible = promptPicker.SelectedItem != null;
            }
            if (!firstRun)
            {
                if (current is 0 or 1 or 6 && !ServerMatchesDraft()) ScheduleComfyCheck();
                if (current == 2 && !preview) ScheduleTextCheck();
                if (preview && current is 2 or 11) scope.Text = Locale.Language == "ru"
                    ? "Предпросмотр · внешние запросы отключены" : "Preview · external requests are disabled";
                if (current == 11) RefreshCliLocation();
            }
            if (current == 6) RenderOperations();
            if (settingsDialog != null) Locale.Refresh(settingsDialog);
        }
        body.PageChanged += ShowPage;
        settingsDialog = new StudioSettingsWindow(owner, settingsBody, validation, scope, firstRun);
        if (firstRunBack != null)
            settingsDialog.AddSecondaryAction("Back", () => { firstRunBack(); settingsDialog.Close(false); });
#if DEBUG
        if (owner.DataContext is AiSetupWizard designPreview)
            designPreview.ConfigureSettings(settingsDialog);
#endif
        ShowPage();
        settingsDialog.Opened += (_, _) =>
        {
            if (focusField?.StartsWith("model:", StringComparison.Ordinal) == true && fileProfiles.FirstOrDefault(pack => pack.Engine.Id == focusField[6..]) is { } target)
            { SelectFileProfile(target); models.Focus(); }
            else if (focusField == "key") sessionKey.Focus();
            else if (focusField == "server") url.Focus();
            else if (page == 1) models.Focus();
            else if (page == 2) provider.Focus();
            else if (page == 5) imageConnection.ApiUrl.Focus();
        };
        settingsDialog.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            { search.Focus(); search.SelectAll(); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        settingsDialog.Closed += (_, _) =>
        {
            lifetime.Cancel();
            foreach (var symbol in symbols.Values) symbol.Dispose();
        };
        settingsDialog.ValidateAccept = () =>
        {
            if (preview) return false;
            Control field = url;
            var tab = 0;
            try
            {
                var address = ComfyServerAddress.Parse(url.Text ?? "");
                Uri? directEndpoint = null;
                if (selectedProvider == "direct" && !string.IsNullOrWhiteSpace(apiModel.Text) ||
                    forgetDirect || !string.IsNullOrWhiteSpace(directKey.Text) ||
                    apiUrl.Text != settings.EnhancerApiUrl)
                {
                    tab = body.SelectedIndex == 5 ? 5 : 2; field = apiUrl;
                    directEndpoint = Assistant.ChatCompletionAssistantProvider.Endpoint(apiUrl.Text ?? "");
                }
                if (selectedProvider == "compatible")
                {
                    tab = 2; field = serverUrl;
                    _ = Assistant.ChatCompletionAssistantProvider.Endpoint(serverUrl.Text ?? "");
                }
                var changes = new Dictionary<string, string?>();
                if (Settings.Persist)
                {
                    if (clearKey || !string.IsNullOrWhiteSpace(sessionKey.Text))
                        changes[UserApiKeys.Target("Comfy", address.HttpBase)] = string.IsNullOrWhiteSpace(sessionKey.Text) ? null : sessionKey.Text.Trim();
                    if (forgetDirect || !string.IsNullOrWhiteSpace(directKey.Text))
                        changes[UserApiKeys.Target("Direct", directEndpoint!)] = string.IsNullOrWhiteSpace(directKey.Text) ? null : directKey.Text.Trim();
                }
                tab = 5; field = imageConnection.ApiUrl;
                imageConnection.Validate(out field, changes);
                launchSetup = restartSetup;
                if (Settings.Persist)
                {
                    UserApiKeys.Apply(changes);
                }
                return true;
            }
            catch (Exception error)
            {
                if (error is FormatException)
                {
                    if (!firstRun) body.SelectedIndex = tab;
                    if (revealConnection.TryGetValue(tab, out var reveal)) reveal(true);
                    if (tab == 2 && field != textModelField.Child) promptConnectionDetails.IsChecked = true;
                    field.Focus();
                    if (field is TextBox input) input.SelectAll();
                }
                validation.Text = Locale.Message(error.Message); validation.IsVisible = true;
                return false;
            }
        };
        RefreshStatus();
        bool accepted = false;
        try { accepted = await settingsDialog.Ask(owner); }
        finally { if (!accepted) { if (chosenTheme != previousTheme || chosenAccent != previousAccent) app?.ApplyTheme(previousTheme, previousAccent); Locale.Apply(previousLanguage,owner,settingsDialog); } }
        if (!accepted) return false;
        settings.Language = language;
        settings.Theme = chosenTheme;
        if (!firstRun)
        {
            settings.InterfaceAccent = chosenAccent;
            settings.IconStyle = chosenIconStyle;
            app?.ApplyIconStyle(chosenIconStyle);
        }
        settings.ComfyServerUrl = ComfyServerAddress.Parse(url.Text ?? "").ToString();
        settings.RegularComfyUrl = settings.ComfyServerUrl == ComfyServerAddress.Cloud ? localServer ?? ManagedComfy.Endpoint : settings.ComfyServerUrl;
        settings.HiddenImageModels = hiddenModels;
        settings.ComfyConnectionTimeoutSeconds = (int)(timeout.Value ?? 5);
        service.ConnectionTimeoutSeconds = settings.ComfyConnectionTimeoutSeconds;
        service.SelectedEngine = service.Engines.Find(defaultEngineId);
        live.AcceptSettingsPreview(service, settings.ComfyServerUrl);
        settings.ComfyApiKeyEnvironment = keyEnvironment.Text?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(sessionKey.Text)) live.SessionApiKey = sessionKey.Text.Trim();
        else if (clearKey) live.SessionApiKey = null;
        settings.AiEngineId = service.SelectedEngine?.Id;
        // Bind the saved assignment to the actual model and keep the chosen workflow as its preferred route.
        // Opening an unrelated page must not silently replace a model that disappeared from the server.
        var modelFiles = models.Choices(settings.ComfyServerUrl);
        foreach (var operation in DirectImageGenerator.Operations)
        {
            var key = operation.ToString();
            var routeId = taskDrafts.GetValueOrDefault(key) ?? settings.EngineForTask(operation);
            var route = service.Engines.Find(string.IsNullOrEmpty(routeId) ? defaultEngineId : routeId);
            if (route == null || !ImageOperationModels.Supports(route, operation) || routeId is { Length: > 0 } && route.Id != routeId) continue;
            var selectedModel = service.Engines.ModelFor(route, operation, modelFiles);
            var oldModel = service.Engines.ModelFor(route, operation, settings.ComfyModelsFor(settings.ComfyServerUrl));
            var filesChanged = oldModel.ModelKey != selectedModel.ModelKey;
            if (!settings.AiTaskModelKeys.ContainsKey(key) || filesChanged || changedAssignments.Contains(key))
                settings.AiTaskModelKeys[key] = selectedModel.ModelKey;
        }
        settings.AiModelRoutes = routeDrafts;
        settings.RegionModes = regionModes;
        settings.AiTaskEngineIds = taskDrafts;
        settings.SceneCameraRepairModelKey = cameraRepairModelKey;
        settings.UseSelectionGpu = selectionGpu.IsChecked == true;
        applyGeometry();
        Composa.Vision.ModelRunner.PreferGpu = PanoramaSetup.UseOnnxGpu(settings);
        settings.UseRasterFilterGpu = rasterGpu.IsChecked == true;
        var editorGpuChanged = settings.UseEditorGpu != (editorGpu.IsChecked == true);
        if (settings.UseEditorGpu && editorGpuChanged) Composa.Rendering.GpuAcceleration.ReleaseCanvasCache();
        settings.UseEditorGpu = editorGpu.IsChecked == true;
        Composa.Rendering.GpuAcceleration.Configure(settings.UseRasterFilterGpu, settings.UseEditorGpu);
        if (editorGpuChanged) editor?.Canvas.InvalidateCanvas();
        settings.TabbedPanels = groupedPanels.IsChecked == true;
        settings.AutoUpdateLinkedSources = linkedSources.IsChecked == true;
        settings.CheckForUpdates = updates.IsChecked == true;
        settings.AiShowContextBounds = showContext.IsChecked == true;
        settings.AiSelectionContextPercent = (int)(contextPercent.Value ?? AutomaticAiMask.DefaultContextPercent);
        settings.AiReferenceMegapixels = referenceSize;
        settings.AiVariantMode = execution;
        settings.RememberAiPrompts = rememberPrompts.IsChecked == true;
        SavePromptDraft();
        settings.ExternalModelsEnabled = enableExternal.IsChecked == true || changedAssignments.Count > 0;
        settings.AiToolbarLabels = labels.IsChecked == true;
        settings.AiResultsBelow = resultsBelow.IsChecked == true;
        settings.AiKeepPrompt = keepPrompt.IsChecked == true;
        settings.AiShiftCanvas = shiftCanvas.IsChecked == true;
        ReadEnhancer(settings);
        settings.EnhancerApiCatalogs = textCatalog.Save();
        imageConnection.Save(settings);

        models.Save();
        localComfy.Save(settings);
        saveAiStorage();
        if (editor != null && ReferenceEquals(editor.Settings, settings))
            editor.ApplyEditorArrangement(chosenLayout != initialSetup.Layout ? chosenLayout : null,
                AiPanelPlacement.Toolbar);
        settings.SaveWithWorkflows(workflowDraft);
        if (launchSetup && owner is MainWindow main)
            await main.ShowAiSettings(firstRun: true);
        return true;
    }

    public static async Task<string?> ApiKey(Window owner, CancellationToken cancellationToken, string? serverUrl = null)
    {
        var key = new TextBox { Width = 390, PasswordChar = '●', PlaceholderText = Locale.T("Comfy.org API key"), Name = "ComfyApiKeyEntry" };
        var note = Ui.Label(Locale.T("Composa saves your Comfy.org key in your user profile for this server. Manage it in AI Settings → Connection → Comfy credits."), Palette.Secondary);
        note.MaxWidth = 390; note.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var dialog = new DialogWindow("Comfy.org API key", Ui.Column(10, note, key), "Continue");
        dialog.CanAccept = false;
        key.TextChanged += (_, _) => dialog.CanAccept = !string.IsNullOrWhiteSpace(key.Text);
        dialog.Opened += (_, _) => key.Focus();
        using var registration = cancellationToken.Register(() => Avalonia.Threading.Dispatcher.UIThread.Post(dialog.Close));
        if (!await dialog.Ask(owner)) return null;
        cancellationToken.ThrowIfCancellationRequested();
        var value = key.Text?.Trim();
        if (Settings.Persist && serverUrl != null && !string.IsNullOrEmpty(value))
            UserApiKeys.Write(UserApiKeys.Target("Comfy", ComfyServerAddress.Parse(serverUrl).HttpBase), value);
        return value;
    }

    internal static async Task<ImageModelChoice?> Upscale(Window owner, Settings settings, int width, int height, bool selection,
        ImageModelChoice? current = null, ImageModelChoice[]? models = null)
    {
        models ??= [];
        var model = models.FirstOrDefault(candidate => candidate.SelectionKey == current?.SelectionKey)
            ?? models.FirstOrDefault() ?? current;
        AiOperationSettings Profile() => settings.OperationFor(model?.Engine.Id, AiTaskKind.Upscale, model?.Engine.PaidApi == true);
        var profile = Profile();
        bool UsesResolution() => model?.Engine.Id == GeminiImageProfile.EngineId || model?.Engine.ApiModel == PartnerNodes.NanoBananaUpscale;
        string[] upscaleResolutions = [NanoBanana.AutoResolution, ..GeminiImageProfile.AvailableUpscaleSizes(width, height)];
        var quality = upscaleResolutions.Contains(profile.ApiQuality) ? profile.ApiQuality : NanoBanana.AutoResolution;
        var resolution = Ui.Combo(upscaleResolutions, quality, Locale.T, value => quality = value, 100);
        var factor = profile.UpscaleFactor == 4 ? 4 : 2;
        var dimensions = Ui.Label("", Palette.Secondary);
        void Refresh() => dimensions.Text = Locale.Message($"{width * (long)factor} × {height * (long)factor} px");
        var scale = Ui.Combo(new[] { 2, 4 }, factor, value => "×" + value, value => { factor = value; Refresh(); }, 100);
        var resolutionForm = CanvasDialogs.Form(("Resolution", resolution));
        var scaleForm = CanvasDialogs.Form(("Scale", Ui.Row(14, scale, dimensions)));
        var canvas = new RadioButton { Content = Locale.T("Canvas Size"), IsChecked = !profile.UpscaleLayerOnly, GroupName = "UpscaleTarget" };
        var layer = new RadioButton { Name = "UpscaleLayerOnly", Content = Locale.T("Layer size"), IsChecked = profile.UpscaleLayerOnly, GroupName = "UpscaleTarget" };
        var destination = Ui.Segments(canvas, layer);
        Locale.Tip(layer, "Keep the canvas size and add the enlarged result as a new layer.");
        var output = new Border();
        void RefreshOutput()
        {
            var gemini = UsesResolution();
            dimensions.IsVisible = !gemini;
            output.Child = gemini ? resolutionForm : scaleForm;
            Refresh();
        }
        RefreshOutput();
        Control modelField = Ui.Label(model?.Name ?? Locale.T("Choose an upscaler in Operations."));
        if (models.Length > 0)
        {
            var picker = new ComboBox { Name = "UpscaleModelPicker", Width = 270 };
            AiGenerationControls.PresentImageModels(picker, models);
            picker.SelectedItem = model;
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem is ImageModelChoice selected)
                {
                    model = selected;
                    var selectedProfile = Profile();
                    quality = upscaleResolutions.Contains(selectedProfile.ApiQuality) ? selectedProfile.ApiQuality : NanoBanana.AutoResolution;
                    resolution.SelectedIndex = Array.IndexOf(upscaleResolutions, quality);
                    factor = selectedProfile.UpscaleFactor == 4 ? 4 : 2;
                    scale.SelectedIndex = factor == 4 ? 1 : 0;
                    RefreshOutput();
                }
            };
            modelField = picker;
        }
        var dialog = new DialogWindow("AI Upscale", Ui.Column(12,
            CanvasDialogs.Form(("Model", modelField)), output, selection ? Ui.Label(Locale.T("fitted back into your selection"), Palette.Secondary) : destination), "Upscale")
        { CanAccept = model?.Available == true };
        if (!await dialog.Ask(owner) || model is not { Available: true }) return null;
        settings.SetOperation(model.Engine.Id, AiTaskKind.Upscale, Profile() with
        {
            ApiQuality = UsesResolution() ? quality : Profile().ApiQuality,
            UpscaleFactor = UsesResolution() ? Profile().UpscaleFactor : factor,
            UpscaleLayerOnly = selection ? Profile().UpscaleLayerOnly : layer.IsChecked == true
        });
        settings.Save();
        return model;
    }

    public static async Task<AiPromptResult?> Prompt(Window owner, AiTaskKind task, Settings settings, int documentWidth, int documentHeight, string initialPrompt = "", AiTaskService? service = null, int referenceCount = 0, bool hasSelection = false, AiReferenceEditor? references = null,
        SKRectI? sourceCanvas = null, SKRectI? selectionBounds = null, string? preferredEngine = null, EngineProfile? directEngine = null,
        bool showImageSize = true, Action<string>? rememberPrompt = null)
    {
        var previousEngine = service?.SelectedEngine;
        if (service != null) service.SelectedEngine = directEngine ?? service.EngineFor(task, preferredEngine);
        var profile = settings.OperationFor(service?.SelectedEngine?.Id, task, service?.SelectedEngine?.PaidApi == true);
        var scene=profile.Scene.Normalized();
        var lighting=Ui.Combo(Enum.GetValues<RelightPreset>(),scene.Preset,SceneEditSettings.Name,value=>scene=scene with {Preset=value},300);
        var scope=Ui.Combo(Enum.GetValues<RelightScope>(),scene.Scope,value=>value==RelightScope.Subject ? "Subject" : "Whole visible image",value=>scene=scene with {Scope=value},300);
        var profileDrafts = new Dictionary<string, AiOperationSettings>();
        var startingPrompt = initialPrompt;
        var prompt = AiGenerationControls.PromptField("Describe the result…");
        prompt.Text = startingPrompt;
        var originalSize = profile.OriginalSize; var mp = ClosestMegapixels(profile.Megapixels);
        var variants = 1; var quality = profile.ApiQuality;
        var expansionMode = hasSelection ? AiExpansionMode.MaskedRegion : profile.ExpansionMode;
        var regionSide = profile.ExpansionMinimumSide; var wholeSide = profile.WholeExpansionMinimumSide;
        var width = documentWidth; var height = documentHeight;
        var sizeError = Ui.Label("", Palette.Secondary);
        sizeError.MaxWidth = 430;
        sizeError.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var cost = Ui.Label("", Palette.Secondary);
        var sizeOptions = new[] { "Original size" }.Concat(AiDimensions.MegapixelOptions.Select(AiDimensions.Label)).ToArray();
        DialogWindow? dialog = null;
        var qualityHost = new StackPanel();
        var qualityOptions = new[] { "low", "medium", "high", "xhigh", "max" };
        var qualityCombo = new ComboBox { ItemsSource = qualityOptions, SelectedItem = qualityOptions.Contains(quality) ? quality : "low", Width = 150 };
        AiGenerationControls.StyleModelField(qualityCombo, "Quality");
        var qualityLabel = Ui.Label(Locale.T("Quality"), Palette.Secondary);
        qualityHost.Children.Add(Ui.Row(8, qualityLabel, qualityCombo));
        var size = new ComboBox { Width = 115, ItemsSource = sizeOptions, SelectedItem = originalSize ? sizeOptions[0] : AiDimensions.Label(mp) };
        var expandSize = new ComboBox { Width = 245 };
        Button? addReference = null;
        var more = AiGenerationControls.IconAction(Icons.MoreActions, "AiMore", "Image size and quality", () => { });
        var actions = Ui.Row(3, more);
        var imageSize = Ui.Row(8, Ui.Label(Locale.T("Image size"), Palette.Secondary), size);
        var alignPixels = settings.AiAlignMaskedEdits;
        if (AiGenerationControls.SupportsAlignment(task))
            actions.Children.Insert(0, AiGenerationControls.AlignmentToggle(alignPixels, align => { alignPixels = align; Refresh(); }));
        more.Flyout = new Flyout { Content = Ui.Column(7, imageSize, qualityHost), Placement = PlacementMode.BottomEdgeAlignedRight };
        AiGenerationControls.StyleModelField(size, "Image size");
        qualityCombo.SelectionChanged += (_, _) =>
        {
            if (qualityCombo.SelectedIndex >= 0 && qualityCombo.SelectedIndex < qualityOptions.Length)
            {
                var value = qualityOptions[qualityCombo.SelectedIndex];
                if (quality == value) return;
                quality = value;
                Refresh();
            }
        };
        size.SelectionChanged += (_, _) =>
        {
            if (size.SelectedItem is not string value) return;
            originalSize = value == sizeOptions[0];
            if (!originalSize) mp = AiDimensions.MegapixelOptions.First(option => AiDimensions.Label(option) == value);
            Refresh();
        };
        void RefreshExpandChoices()
        {
            var choices = expansionMode == AiExpansionMode.WholeImage ? new[] { 0 }.Concat(AiDimensions.ExpansionSides).ToArray() : AiDimensions.ExpansionSides;
            expandSize.ItemsSource = choices.Select(value => value == 0 ? "Original expanded size" : value + " px · longest side").ToArray();
            var selected = expansionMode == AiExpansionMode.WholeImage ? wholeSide : regionSide;
            expandSize.SelectedIndex = Array.IndexOf(choices, selected);
            if (expandSize.SelectedIndex < 0) expandSize.SelectedIndex = Array.IndexOf(choices, 1024);
        }
        expandSize.SelectionChanged += (_, _) =>
        {
            var choices = expansionMode == AiExpansionMode.WholeImage ? new[] { 0 }.Concat(AiDimensions.ExpansionSides).ToArray() : AiDimensions.ExpansionSides;
            if (expandSize.SelectedIndex < 0 || expandSize.SelectedIndex >= choices.Length) return;
            if (expansionMode == AiExpansionMode.WholeImage) wholeSide = choices[expandSize.SelectedIndex]; else regionSide = choices[expandSize.SelectedIndex];
            Refresh();
        };
        var mode = Ui.Combo(new[] { AiExpansionMode.MaskedRegion, AiExpansionMode.WholeImage }, expansionMode,
            value => value == AiExpansionMode.MaskedRegion ? "Empty area only · preserve image" : "Regenerate whole expanded image",
            value => { expansionMode = value; RefreshExpandChoices(); Refresh(); }, 300);
        AiOperationSettings CaptureProfile() => profile with
        {
            Scene=scene.Normalized(), AlignPixels = alignPixels,
            OriginalSize = originalSize, Megapixels = mp, ApiQuality = quality,
            ExpansionMode = task == AiTaskKind.GenerativeExpand ? expansionMode : profile.ExpansionMode,
            ExpansionMinimumSide = regionSide, WholeExpansionMinimumSide = wholeSide
        };
        void LoadProfile(AiOperationSettings next)
        {
            scene=next.Scene.Normalized(); lighting.SelectedIndex=(int)scene.Preset; scope.SelectedIndex=(int)scene.Scope;
            profile = next; originalSize = next.OriginalSize; mp = ClosestMegapixels(next.Megapixels);
            quality = next.ApiQuality;
            expansionMode = hasSelection ? AiExpansionMode.MaskedRegion : next.ExpansionMode;
            regionSide = next.ExpansionMinimumSide; wholeSide = next.WholeExpansionMinimumSide;
            qualityOptions = ResolutionOptions();
            if (!qualityOptions.Contains(quality)) quality = qualityOptions[0];
            qualityCombo.ItemsSource = qualityOptions.Select(Locale.T).ToArray();
            qualityCombo.SelectedIndex = Array.IndexOf(qualityOptions, quality);
            size.SelectedItem = originalSize ? sizeOptions[0] : AiDimensions.Label(mp);
            mode.SelectedIndex = expansionMode == AiExpansionMode.WholeImage ? 1 : 0;
            RefreshExpandChoices(); Refresh();
        }
        var advanced = AiGenerationControls.IconAction(Icons.Gear, "AiAdvanced", "Generation settings", () => { });
        advanced.Click += async (_, _) =>
        {
            await Advanced(dialog!, settings, service, task, CaptureProfile(), updated =>
            {
                LoadProfile(updated);
            });
        };
        var grip = AiGenerationControls.DragHandle();
        grip.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) dialog?.BeginMoveDrag(e);
        };
        var controls = Ui.Row(2, grip);
        if (references != null)
        {
            addReference = AiGenerationControls.IconAction(Icons.Image, "AiAddReference", "Add reference image", () => _ = references.Pick());
            controls.Children.Add(addReference);
        }

        if (service != null && task != AiTaskKind.GenerativeExpand)
            controls.Children.Add(EnhanceButton(prompt, settings, service, () => task, () => service.SelectedEngine,
                () => references?.Count ?? referenceCount));
        if (directEngine != null) controls.Children.Add(Ui.Label(directEngine.DisplayName, Palette.Secondary));
        else controls.Children.Add(advanced);
        if (directEngine == null && service != null && service.Engines.Profiles.Where(pack => pack.Binding(task==AiTaskKind.MatchToScene ? AiTaskKind.Harmonize : task) != null).ToArray() is { Length: > 0 } packs)
        {
            var chosen = service.SelectedEngine;
            var choices = service.Engines.ImageModels(task == AiTaskKind.MatchToScene ? AiTaskKind.Harmonize : task,
                chosen, settings.ComfyModelsFor(settings.ComfyServerUrl), settings.AiModelRoutes);
            var picker = new ComboBox { Width = AiGenerationControls.ModelPickerWidth, IsEnabled = !settings.Workflows.Assignments.ContainsKey(task) };
            AiGenerationControls.PresentImageModels(picker, choices);
            picker.SelectedItem = choices.FirstOrDefault(m => m.Engine.Id == chosen?.Id) ?? choices.FirstOrDefault();
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem is not ImageModelChoice model) return;
                profileDrafts[service.SelectedEngine?.Id ?? "default"] = CaptureProfile();
                service.SelectedEngine = model.Engine;
                LoadProfile(profileDrafts.GetValueOrDefault(model.Engine.Id) ?? settings.OperationFor(model.Engine.Id, task, model.Engine.PaidApi));
            };
            controls.Children.Insert(1, picker);
        }
        string[] ResolutionOptions()
        {
            var tiers = ResolutionTiers(directEngine ?? service?.SelectedEngine, task, service);
            return tiers.Count > 0 ? [NanoBanana.AutoResolution, ..tiers] : ["low", "medium", "high", "xhigh", "max"];
        }

        var resolution = hasSelection ? CanvasDialogs.Form(("Generation size", expandSize))
            : CanvasDialogs.Form(("Expand mode", mode), ("Generation size", expandSize));
        void Refresh()
        {
            var toneOnly=task==AiTaskKind.MatchToScene && scene.MatchMode==SceneMatchMode.ToneAndColor;
            var paid = service?.SelectedEngine?.PaidApi == true && service.ActiveWorkflow(task, service.SelectedEngine) == null;
            var engine = directEngine ?? service?.SelectedEngine;
            var tiers = ResolutionTiers(engine, task, service);
            var nano = tiers.Count > 0;
            qualityHost.IsVisible = (nano || paid && engine?.ApiModel != PartnerNodes.Seedream) && !toneOnly;
            prompt.IsEnabled=!toneOnly;
            qualityLabel.Text = Locale.T(nano ? "Resolution" : "Quality");
            imageSize.IsVisible = showImageSize && !nano && !toneOnly && task != AiTaskKind.GenerativeExpand;
            more.IsVisible = imageSize.IsVisible || qualityHost.IsVisible;
            if (references != null)
            {
                var acceptsReferences = service?.SupportsReferenceImages(task, service.SelectedEngine) != false;
                references.View.IsVisible = acceptsReferences && references.Count > 0;
                if (addReference != null)
                {
                    addReference.IsVisible = acceptsReferences;
                    addReference.IsEnabled = acceptsReferences && references.Count < AiReferenceEditor.Capacity;
                }
                prompt.SetImages(acceptsReferences ? references.Images : []);
            }
            qualityOptions = ResolutionOptions();
            if (!qualityOptions.Contains(quality)) quality = qualityOptions[0];
            var labels = qualityOptions.Select(Locale.T).ToArray();
            if (!qualityCombo.Items.Cast<string>().SequenceEqual(labels)) qualityCombo.ItemsSource = labels;
            var qualityIndex = Array.IndexOf(qualityOptions, quality);
            if (qualityCombo.SelectedIndex != qualityIndex) qualityCombo.SelectedIndex = qualityIndex;
            try
            {
                var localFrame = alignPixels && AiGenerationControls.SupportsAlignment(task)
                    && PixelPerfectFrame.UsesLocalFrame(service?.SelectedEngine?.Id);
                (width, height) = task == AiTaskKind.GenerativeExpand
                    ? AiDimensions.FromMaximumSide(expansionMode == AiExpansionMode.WholeImage ? wholeSide : regionSide, documentWidth, documentHeight)
                    : originalSize && localFrame ? (documentWidth, documentHeight)
                    : originalSize ? AiDimensions.OriginalGenerationSize(documentWidth, documentHeight) : AiDimensions.FromMegapixels(mp, documentWidth, documentHeight);
                if (task == AiTaskKind.GenerativeExpand && (expansionMode == AiExpansionMode.WholeImage ? wholeSide : regionSide) == 0)
                    (width, height) = AiDimensions.OriginalGenerationSize(width, height);
                var api = service?.SelectedEngine?.ApiModel == PartnerNodes.Seedream ? PartnerNodes.SeedreamSize(width,height) : paid && !nano ? PartnerImageSize.Plan(width, height,
                    (task == AiTaskKind.GenerativeExpand ? (expansionMode == AiExpansionMode.WholeImage ? wholeSide : regionSide) == 0 : originalSize)
                        ? Composa.Model.DocumentLimits.MinimumGenerationPixels : PartnerImageSize.MinimumPixels) : (width, height);
                var description = $"{width} × {height} px";
                if (sourceCanvas is { } canvas && selectionBounds is { IsEmpty: false } selection &&
                    task is AiTaskKind.GenerativeFill or AiTaskKind.RemoveObject or AiTaskKind.GenerativeExpand)
                    description = SelectionOutput.Describe(canvas, selection, service?.SelectedEngine,
                        task == AiTaskKind.GenerativeExpand ? regionSide == 0 : originalSize, width, height, quality, settings.AiSelectionContextPercent, profile.NanoBananaMaskMode, tiers, localFrame);
                else if (localFrame)
                {
                    var frame = PixelPerfectFrame.Plan(SKRectI.Create(documentWidth, documentHeight), service?.SelectedEngine?.Id, originalSize, width, height);
                    description = $"{frame.Content.Width} × {frame.Content.Height} px\nModel request  {frame.Size.Width} × {frame.Size.Height} px";
                }
                else if (nano)
                {
                    var frame = NanoBanana.PaddedSize(width, height);
                    var model = engine?.ApiModel ?? NanoBanana.Model3;
                    var tier = NanoBanana.Resolution(quality, model, frame.Width, frame.Height, tiers);
                    description += $"\nNano Banana: {tier} · {NanoBanana.Aspect(width, height)}";
                }
                else if (paid && api != (width, height)) description += $"\nModel request  {api.Item1} × {api.Item2} px";
                Locale.Tip(task == AiTaskKind.GenerativeExpand ? expandSize : size, description);
                sizeError.IsVisible = false;
                if (dialog != null) dialog.CanAccept = true;
            }
            catch (Exception error)
            {
                sizeError.Text = Locale.Message(error.Message);
                sizeError.IsVisible = true;
                if (dialog != null) dialog.CanAccept = false;
            }
            var sourceCount = NanoBanana.ImageSlots(service?.SelectedEngine?.ApiModel, task);
            var count = sourceCount + (references?.Count ?? referenceCount);
            var estimate = paid ? PartnerPricing.EstimateForTask(task, service?.ServerCapabilities,
                service!.SelectedEngine!.ApiModel!, quality, count, variants, profile.NanoBananaThinkingLevel) : null;
            cost.IsVisible = paid && !toneOnly;
            cost.Text = paid ? Locale.Message(estimate?.Label ?? "Paid API · estimate unavailable") : "";
        }
        prompt.IsVisible = task != AiTaskKind.GenerativeExpand;
        var content = Ui.Column(AiGenerationControls.EditorSpacing, prompt, new AiPromptToolbar(controls, actions));
        content.Width = Math.Clamp(owner.Bounds.Width > 0 ? owner.Bounds.Width - 32 : 532, 285, 532);
        if(task==AiTaskKind.Relight) content.Children.Add(Section("Lighting",CanvasDialogs.Form(("Lighting preset",lighting),("Target",scope))));
        if(task==AiTaskKind.ChangeBackground) prompt.PlaceholderText=Locale.T("Describe the background, surface and lighting");

        if (references != null) content.Children.Add(references.View);
        if (task == AiTaskKind.GenerativeExpand) content.Children.Add(resolution);
        content.Children.Add(cost);
        content.Children.Add(sizeError);
        var body = new ScrollViewer { Content = content, MaxHeight = Math.Clamp(owner.Bounds.Height - 170, 300, 650), HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        dialog = new DialogWindow(task.DisplayName(), body, "Run");
        dialog.PlaceGenerationActions(actions, AiGenerationControls.SupportsVariants(task), count =>
        {
            variants = count;
            dialog.SubmitGeneration();
        });
        if (references != null)
        {
            references.Owner = dialog;
            if (owner is MainWindow mainWindow) mainWindow.EnableAiReferenceDrop(dialog);
            references.Changed += Refresh;
            references.Removed += ReferenceRemoved;
            dialog.AddHandler(InputElement.KeyDownEvent, async (_, e) =>
            {
                if (e.Key == Key.V && e.KeyModifiers.HasFlag(KeyModifiers.Control))
                { e.Handled = true; await references.Paste(dialog.FocusManager?.GetFocusedElement() as TextBox); }
            }, RoutingStrategies.Tunnel);
        }
        void ReferenceRemoved(int index)
        {
            var text = prompt.Text ?? "";
            var updated = AiPromptField.AfterRemoval(text, AiImageMention.FirstReference(task) + index);
            if (updated != text) prompt.Text = updated;
        }
        RefreshExpandChoices(); Refresh(); dialog.Opened += (_, _) => { if (prompt.IsVisible) prompt.Focus(); };
        bool accepted;
        EngineProfile? chosenEngine = null;
        try { accepted = await dialog.Ask(owner); chosenEngine = service?.SelectedEngine; }
        finally
        {
            if (references != null) { references.Changed -= Refresh; references.Removed -= ReferenceRemoved; references.Owner = null; }
            if (service != null) service.SelectedEngine = previousEngine;
        }
        var finalPrompt = prompt.Text ?? "";
        if (settings.RememberAiPrompts && prompt.IsVisible && prompt.IsEnabled && (accepted || finalPrompt != startingPrompt))
            rememberPrompt?.Invoke(finalPrompt);
        if (!accepted) return null;
        settings.SetOperation(chosenEngine?.Id, task, CaptureProfile());
        if (AiGenerationControls.SupportsAlignment(task)) settings.AiAlignMaskedEdits = alignPixels;
        settings.Save();
        return new(task == AiTaskKind.GenerativeExpand ? AiPromptDefaults.Expand : finalPrompt, width, height, profile.Seed, chosenEngine?.Id, variants);
    }

    private static double ClosestMegapixels(double value) => AiDimensions.MegapixelOptions.MinBy(option => Math.Abs(option - value));

    private static string ConnectionLabel(ComfyConnectionState state) => state switch
    {
        ComfyConnectionState.Connecting => "Connecting…",
        ComfyConnectionState.Connected => "Connected",
        ComfyConnectionState.Error => "Error",
        _ => "Disconnected"
    };
}
