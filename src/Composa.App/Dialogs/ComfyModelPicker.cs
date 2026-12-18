using Avalonia.Controls;
using Avalonia.Media;
using Composa.App.AI;
using Composa.AI;

namespace Composa.App.Dialogs;

/// <summary>Edits a draft, not live settings. Only the connected endpoint supplies dropdown choices.</summary>
public sealed class ComfyModelPicker : StackPanel
{
    private readonly Settings settings;
    private readonly AiTaskService service;
    private readonly Func<string> serverUrl;
#if DEBUG
    internal bool PreviewFiles { get; set; }
    internal string? PreviewUtility { get; set; }
    private readonly Dictionary<(string Address, string File), Dictionary<string, string>> previewChoices = new();
#endif
    private readonly Dictionary<string, Dictionary<string, string>> drafts = new(StringComparer.Ordinal);
    private readonly HashSet<string> changed = new(StringComparer.Ordinal);
    public event Action? ChoicesChanged;
    internal Func<string, string>? InstallLabel { get; set; }
    internal Func<string, WorkflowModelSlot, string, Task>? Install { get; set; }
    internal bool WizardLayout { get; set; }
    internal bool InstallationBusy { get; set; }
    private AiTaskKind? tool;
    private sealed record Option(string? Name, string Label) { public override string ToString() => Label; }

    public ComfyModelPicker(Settings settings, AiTaskService service, Func<string> serverUrl)
    {
        this.settings = settings;
        this.service = service;
        this.serverUrl = serverUrl;
        Spacing = 10;
        Refresh();
    }

    public IReadOnlyDictionary<string, string> Choices(string url)
    {
        var key = ComfyServerAddress.Parse(url).ToString();
        if (!drafts.TryGetValue(key, out var choices)) drafts[key] = choices = new(settings.ComfyModelsFor(key), StringComparer.Ordinal);
        return choices;
    }

    public void Save()
    {
        foreach (var url in changed) settings.SetComfyModels(url, drafts[url]);
    }

    internal void ShowFilesFor(EngineProfile engine, AiTaskKind? task)
    {
        service.SelectedEngine = engine;
        tool = task;
        Refresh();
    }

    internal void UseFile(WorkflowModelSlot slot, string file)
    {
        var address = ComfyServerAddress.Parse(serverUrl()).ToString();
        var choices = (Dictionary<string, string>)Choices(address);
        choices[slot.Key] = file;
        changed.Add(address);
        Refresh();
        ChoicesChanged?.Invoke();
    }

    internal static IEnumerable<WorkflowModelSlot> FileSlots(EngineCatalog catalog, EngineProfile engine, AiTaskKind? tool) =>
        tool == null ? catalog.ModelSlots(engine).Where(slot => slot.Kind is not (EngineAssetKind.Upscaler or EngineAssetKind.BackgroundRemoval))
            : WorkflowModels.Slots(catalog.ReadWorkflow(engine, EngineCatalog.WorkflowFor(engine, tool.Value)), engine.Id);

    public void Refresh()
    {
        Children.Clear();
        string address;
        try { address = ComfyServerAddress.Parse(serverUrl()).ToString(); }
        catch (FormatException) { Children.Add(Note("Enter a complete ComfyUI server URL, then refresh models.")); return; }
        var choices = (Dictionary<string, string>)Choices(address);
#if DEBUG
        if (PreviewFiles && PreviewUtility is { } file)
        {
            var key = (address, file);
            if (!previewChoices.TryGetValue(key, out choices)) previewChoices[key] = choices = new();
        }
#endif
        var connected = service.ConnectedServerUrl == address && service.ConnectionState == ComfyConnectionState.Connected;
        var fields = new List<Control>
        {
            StudioSettingsLayout.SetupField("Connection", StudioSettingsLayout.SetupInput(
                Ui.Combo(new[] { address }, address, value => value, _ => { }, double.NaN)))
        };
        if (service.SelectedEngine is { PaidApi: true } api)
        {
            fields.Add(StudioSettingsLayout.Field("Main model", new TextBox { Text = api.ApiModel, IsReadOnly = true }));
        }

        if (service.SelectedEngine is not { } engine) { Children.Add(Note("Select a workflow pack first.")); return; }
        WorkflowModelSlot[] slots;
        try
        {
            slots = engine.PaidApi ? [] : FileSlots(service.Engines, engine, tool).ToArray();
            // Optional loaders belong in the picker, not the list used to detect a base installation.
            if (engine.Id == IdeogramWorkflow.EngineId && tool == null)
                slots = [.. slots, IdeogramWorkflow.MagicPromptSlot];
        }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            Children.Add(Note(error.Message));
            return;
        }
        foreach (var group in slots.GroupBy(slot => (slot.LoaderKey, slot.Default)))
        {
            var slot = group.First();
            var available = connected ? service.ServerCapabilities?.ModelChoices.GetValueOrDefault(slot.LoaderKey) : null;
            var workflowValue = available == null ? null : WorkflowModels.ResolveSlot(slot, slot.Default, available);
            var saved = group.Select(item => choices.GetValueOrDefault(item.Key)).FirstOrDefault(value => value != null);
            var optional = slot == IdeogramWorkflow.MagicPromptSlot;
            var automatic = workflowValue ?? (optional && connected ? Locale.T("Unavailable") + " · " + slot.Default : slot.Default);
            var options = new List<Option> { new(null, automatic) };
            options.AddRange((available ?? []).Order(StringComparer.OrdinalIgnoreCase).Select(name => new Option(name, name)));
            if (saved != null && !options.Any(option => option.Name == saved))
                options.Add(new(saved, Locale.T(available != null && WorkflowModels.Resolve(saved, available) != null ? "Saved" : "Unavailable") + " · " + saved));
            var backendAvailable = !slot.EngineId.StartsWith("seedvr2", StringComparison.Ordinal)
                || service.Engines.Find(slot.EngineId)!.RequiredNodeTypes.All(type => service.ServerCapabilities?.NodeTypes.Contains(type) == true);
#if DEBUG
            if (PreviewFiles)
            {
                // Use the workflow slot and a second simulated location for offline review.
                var example = slot.EngineId == "seedvr2-native" ? slot.Default : PreviewUtility ?? slot.Default;
                options = [new(null, example), new("custom/" + Path.GetFileName(example), "custom/" + Path.GetFileName(example))];
                if (saved != null && options.All(item => item.Name != saved)) options.Add(new(saved, saved));
            }
#endif
            var combo = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                ItemsSource = options, SelectedItem = options.First(option => option.Name == saved), IsEnabled = connected && available?.Count > 0 };
            StudioSettingsLayout.SetupInput(combo);
#if DEBUG
            if (PreviewFiles)
            {
                combo.Name = "File_" + slot.Kind + "_" + slot.NodeId;
                combo.IsEnabled = true;
            }
#endif
            combo.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<Option>((option, _) =>
                FileLabel(option?.Name == null && option != null ? option.Label + " · " + Locale.T("Automatic") : option?.Label));
            combo.SelectionBoxItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<Option>((option, _) => FileLabel(option?.Label));
            Locale.Tip(combo, string.Format(Locale.T("{0}.{1} · node {2}"), slot.NodeType, slot.Input, slot.NodeId));
            var hint = Note("");
            hint.Foreground = Palette.SettingsWarningText;
            var warning = Ui.Warning(hint);
            var install = Ui.TextButton(InstallLabel?.Invoke(address) ?? "Install model", () => { });
            install.Click += async (_, _) =>
            {
                if (Install == null || InstallationBusy) return;
                await Install(address, slot, (combo.SelectedItem as Option)?.Name ?? slot.Default);
            };
            void Hint()
            {
                var selected = (combo.SelectedItem as Option)?.Name ?? workflowValue ?? slot.Default;
                var resolved = available == null ? null : WorkflowModels.ResolveSlot(slot, selected, available);
#if DEBUG
                if (PreviewFiles) { install.IsVisible = warning.IsVisible = false; return; }
#endif
                hint.Text = Locale.Message(!connected ? "Not connected to this server." : !backendAvailable ? "This SeedVR2 backend is not installed on the server." : available == null
                    ? (service.ServerCapabilities!.NodeTypes.Contains(slot.NodeType) ? "This loader does not report a model list." : "Missing node: " + slot.NodeType)
                    : resolved == null ? $"Unavailable file: \"{selected}\""
                    : "Server model: " + resolved);
                warning.IsVisible = connected && resolved == null && (!optional || combo.SelectedIndex > 0);
                install.IsVisible = Install != null && connected && backendAvailable && available != null && resolved == null &&
                    selected.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase);
                install.IsEnabled = !InstallationBusy;
                Locale.Tip(combo, hint.Text);
            }
            combo.SelectionChanged += (_, _) =>
            {
                foreach (var component in group)
                    if (combo.SelectedItem is Option { Name: { } name }) choices[component.Key] = name;
                    else choices.Remove(component.Key);
                changed.Add(address);
                Hint();
                ChoicesChanged?.Invoke();
            };
            Hint();
            var label = optional ? "LoRA · only for Magic Prompt" :
                slot.Kind == EngineAssetKind.DiffusionModel ? "Main model" : slot.Label;
            fields.Add(Ui.Column(4, StudioSettingsLayout.SetupField(label +
                (slots.Count(other => other.Kind == slot.Kind && (other.LoaderKey != slot.LoaderKey || other.Default != slot.Default)) > 0
                    ? " · " + slot.NodeId : ""), combo), install, warning));
        }
        if (WizardLayout)
        {
            foreach (var field in fields.Skip(1)) Children.Add(field);
        }
        else foreach (var row in fields.Chunk(2)) Children.Add(StudioSettingsLayout.SetupColumns(row));
    }

    private static TextBlock Note(string text) => new() { Text = text, MaxWidth = 430, TextWrapping = TextWrapping.Wrap, Foreground = Palette.Secondary };
    private static TextBlock FileLabel(string? text) => new() { Text = text, TextTrimming = TextTrimming.CharacterEllipsis };
}
