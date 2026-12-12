#if DEBUG
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Composa.AI;
using Composa.App.AI;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

internal sealed partial class AiSetupWizard
{
    // Wizard choices, installed files and visible models are separate states.
    private readonly HashSet<string> installed = [];
    private string category = "Images";
    private string? remove;
    internal string? UtilityFile { get; private set; }

    private readonly List<(string Label, string[] Files)> queue = [];
    private bool Pending(string id) => queue.Any(stage => stage.Files.Contains(id));
    private Action? refreshInventory;

    private void BeginSetup()
    {
        installed.Clear();
        queue.Clear();
        queue.Add((T("Инструменты Composa", "Composa tools"), [.. Selection, .. tools]));
        if (source == "comfy" && comfy != "cloud")
        {
            if (comfy == "address") installed.UnionWith(["BiRefNet", "NMKD", "ideogram-4.6-dev"]);
            else queue.Add(("ComfyUI", []));
            foreach (var p in SelectedProfiles.Where(p => !p.PaidApi && !Found(p.Id))) queue.Add((p.ModelName!, [p.Id]));
            foreach (var t in Additional.Where(t => !Found(t.Key))) queue.Add((t.Title, [t.Key]));
        }
        else if (source != "comfy") { chosen.Clear(); extra.Clear(); }
        category = "Images";
        remove = null;
        OpenSettings();
    }

    // A local timeline demonstrates a non-blocking transfer without touching a server.
    private void ShowProgress(DialogWindow window)
    {
        var stages = queue.Select(stage => stage.Label).ToArray();
        var progress = new ProgressBar { Minimum = 0, Maximum = 100, Height = 4, Width = 195 };
        var label = Note("", size: 12);
        var pane = Ui.Column(5, label, progress);
        pane.VerticalAlignment = VerticalAlignment.Center;
        var button = RowButton(pane, () => {});
        button.Name = "Transfers";
        button.Width = 222;
        int elapsed = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        var title = Heading(T("Установка компонентов", "Installing components"), 18);
        var counter = Note("", size: 12);
        var hint = Note(T("Во время загрузки можно работать в редакторе.", "Keep editing while files download."), size: 13);
        var current = Heading("", 14);
        var percent = Note("", Palette.SettingsLink, 13);
        var stageProgress = new ProgressBar { Minimum = 0, Maximum = 100, Height = 5 };
        var active = Ui.Column(11, Columns("*,Auto", current, percent), stageProgress);
        var rows = Ui.Column(13);
        var remaining = Scroll(rows);
        remaining.MaxHeight = 208;
        int lastStage = -1;
        Button finish = null!;
        finish = SetupLink(T("Завершить демонстрацию загрузки", "Finish simulated downloads"), () =>
        {
            elapsed = 24 * stages.Length;
            Update();
        }, 12);
        finish.Name = "FinishDemo";
        var content = Ui.Column(22, Ui.Column(7, Columns("*,Auto", title, counter), hint), active, remaining, finish);
        content.Margin = new Thickness(12, 10, 12, 10);
        content.Width = 340;
        var flyout = new Flyout { Content = content };
        button.Flyout = flyout;
        ToolTip.SetTip(button, T("Показать очередь установки", "Show installation queue"));
        void Update()
        {
            int index = Math.Min(elapsed / 24, stages.Length);
            var done = index >= stages.Length;
            finish.IsVisible = !done;
            if (queue.Count > stages.Length - index)
            {
                while (queue.Count > stages.Length - index)
                {
                    installed.UnionWith(queue[0].Files);
                    queue.RemoveAt(0);
                }
                refreshInventory?.Invoke();
            }
            progress.Value = 100d * elapsed / (24 * stages.Length);
            label.Text = done ? T("Компоненты готовы", "Components ready") : $"{index+1}/{stages.Length}   {stages[index]}";
            label.TextWrapping = TextWrapping.NoWrap;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            var value = elapsed % 24 * 100 / 24;
            stageProgress.Value = value;
            percent.Text = $"{value} %";
            if (index == lastStage) return;
            lastStage = index;
            counter.Text = $"{Math.Min(index + 1, stages.Length)} / {stages.Length}";
            active.IsVisible = !done;
            current.Text = done ? "" : stages[index];
            remaining.IsVisible = index + 1 < stages.Length;
            rows.Children.Clear();
            if (remaining.IsVisible)
            {
                rows.Children.Add(Note(T("В очереди", "Queued") + $"  ·  {stages.Length - index - 1}", size: 12));
                for (int i = index + 1; i < stages.Length; i++)
                    rows.Children.Add(Columns("18,*", Note($"{i + 1}", size: 12), Note(stages[i], Palette.Foreground)));
                remaining.ScrollToHome();
            }
            if (done)
            {
                title.Text = T("Установка завершена", "Setup complete");
                hint.Text = T("Все выбранные компоненты готовы.", "All selected components are ready.");
            }
            if (done) timer.Stop();
        }
        timer.Tick += (_, _) => { elapsed++; Update(); };
        window.Closed += (_, _) => { timer.Stop(); refreshInventory = null; };
        Update();
        window.FooterButtons.Children.Add(button);
        timer.Start();
    }

    private Control InventoryRow(string id, TextBlock title, string role, string size, Control toggle, HashSet<string> enabled,
        Action render, bool credits, Control? actions = null, Control? details = null)
    {
        var available = installed.Contains(id);
        var buttons = Ui.Row(12);
        if (Pending(id)) buttons.Children.Add(Note(queue[0].Files.Contains(id) ? T("Загрузка…", "Downloading…") : T("В очереди", "Queued"), Palette.SettingsLink, 12));
        else if (!credits && !available)
        {
            var install = SetupLink(T("Установить", "Install"), () => { installed.Add(id); enabled.Add(id); render(); }, 12);
            install.Name = "Install_" + id;
            buttons.Children.Add(install);
        }
        else
        {
            if (!credits)
            {
                var delete = SetupLink(T("Удалить", "Delete"), () => { remove = id; render(); }, 12);
                delete.Name = "Delete_" + id;
                buttons.Children.Add(delete);
            }
            buttons.Children.Add(toggle);
        }
        var row = Ui.Column(8, Columns("*,Auto", title, buttons));
        row.Children.Add(Note(role + (size.Length > 0 ? "  ·  " + size : ""), size: 12));
        if (actions != null) row.Children.Add(actions);
        if (details != null) { details.Margin = new Thickness(0, 5, 0, 2); row.Children.Add(details); }
        if (remove == id) row.Children.Add(Confirm(id, () => { enabled.Remove(id); installed.Remove(id); }, render));
        return Card(row, 14);
    }

    private Control Confirm(string key, Action delete, Action render) =>
        Ui.Column(8, Note(T("Удалить файлы модели? Для повторной установки их придётся скачать заново.",
            "Delete the model files? You will need to download them again."), Palette.SettingsWarningText, 12),
            Ui.Row(16, ActionButton("Confirm_" + key, T("Удалить", "Delete"), () => { delete(); remove = null; render(); }),
                SetupLink(T("Отмена", "Cancel"), () => { remove = null; render(); }, 12)));

    private Control ComfyLibrary(Action render)
    {
        var nav = Ui.Column(4);
        bool cloud = library == "Cloud";
        var current = cloud ? "Credits" : category;
        void Section(string key, string text, Icons.Icon icon)
        {
            var button = NavigationButton(text, icon, () => { category = key; remove = null; render(); });
            button.Name = "Category_" + key;
            if (current == key) button.Background = Palette.SettingsSelection;
            nav.Children.Add(button);
        }
        Section("Images", T("Создание и правка", "Generate and edit"), Icons.Image);
        Section("Upscale", T("Апскейл", "Upscale"), Icons.ZoomIn);
        Section("Background", T("Удаление фона", "Background removal"), Icons.Mask);
        Section("Credits", T("Платные модели", "Paid models"), Icons.Coin);
        var rows = Ui.Column(9);
        rows.Margin = new Thickness(0, 7, 0, 0);
        if (current == "Credits")
        {
            rows.Children.Add(Heading("ComfyUI credits", 15));
            rows.Children.Add(Note(T("Модели работают через сервис Comfy. Кредиты списываются за запросы.", "Comfy charges credits per request.")));
            foreach (var p in Generators.Where(p => p.PaidApi)) rows.Children.Add(ModelCard(p, true, render));
        }
        else
        {
            foreach (var state in new[] { "ready", "pending", "available" })
            {
                bool Matches(string key) => state == (installed.Contains(key) ? "ready" : Pending(key) ? "pending" : "available");
                var cards = new List<Control>();
                if (current == "Images")
                    cards.AddRange(Generators.Where(p => !p.PaidApi && Matches(p.Id))
                        .Select(p => ModelCard(p, true, render)));
                else foreach (var item in Equipment.Where(t => t.Background == (current == "Background") && Matches(t.Key)))
                {
                    var toggle = Toggle(item.Key, item.Title, extra.Contains(item.Key), v => Set(extra, item.Key, v));
                    var files = SetupLink(T("Файлы модели", "Model files"), () =>
                    {
                        UtilityFile = item.File;
                        openFiles(item.Key == "SeedVR2" ? "seedvr2-native" : item.Background ? "composa-selection" : "composa-upscale",
                            item.Background ? AiTaskKind.ObjectSelection : AiTaskKind.Upscale);
                        UtilityFile = null;
                    }, 12);
                    files.Name = "Files_" + item.Key;
                    cards.Add(InventoryRow(item.Key, Heading(item.Title), item.About, Size(item.Mb * 1000000L), toggle, extra,
                        render, false, files));
                }
                if (cards.Count == 0) continue;
                rows.Children.Add(Heading(state == "pending" ? T("Устанавливаются", "Installing") : state == "ready" ? T("Установлены", "Installed") : T("Доступны для установки", "Available to install"), 15));
                foreach (var card in cards) rows.Children.Add(card);
            }
        }
        if (cloud) return rows;
        // The first heading sits above both columns so category and card align at any text scale.
        var heading = rows.Children[0];
        rows.Children.RemoveAt(0);
        heading.Margin = rows.Margin;
        rows.Margin = default;
        nav.VerticalAlignment = VerticalAlignment.Top;
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("164,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnSpacing = 16, RowSpacing = rows.Spacing };
        Grid.SetColumn(heading, 1);
        Grid.SetColumn(rows, 1);
        Grid.SetRow(nav, 1);
        Grid.SetRow(rows, 1);
        columns.Children.Add(heading);
        columns.Children.Add(nav);
        columns.Children.Add(rows);
        return columns;
    }

    private Control BuiltInLibrary(Action render)
    {
        var rows = Ui.Column(12, Heading(T("Инструменты", "Tools"), 16));
        if (Pending(Selection[0])) rows.Children.Add(Note(T("Устанавливаем инструменты Composa…", "Installing Composa tools…"), Palette.SettingsLink));
        void Add(string id, string name, string title, string[]? options = null)
        {
            var locked = id == "Fog" && tools.Contains(Light);
            var on = locked || tools.Contains(name);
            Control picker = new Border();
            if (options != null)
            {
                var box = Pick(options, Array.IndexOf(options, name), i =>
                {
                    if (id == "Light") lightChoice = i; else geometryChoice = i;
                    tools.Remove(name);
                    if (installed.Contains(options[i])) tools.Add(options[i]);
                    render();
                });
                box.Name = "BuiltIn_" + id;
                box.MaxWidth = 220;
                box.HorizontalAlignment = HorizontalAlignment.Left;
                picker = box;
            }
            var info = locked ? T("В составе освещения", "Included with lighting") : options == null ? name : "";
            var titleBlock = Ui.Column(5, Heading(title));
            if (info.Length > 0) titleBlock.Children.Add(Note(info, size: 12));
            Control action = Pending(name) ? Note(T("Загрузка…", "Downloading…"), Palette.SettingsLink) : locked || installed.Contains(name)
                ? Toggle(id, title, on, v => { Set(tools, name, v); render(); }, locked)
                : ActionButton("Install_" + id, T("Установить", "Install"), () => { installed.Add(name); tools.Add(name); render(); });
            var content = Ui.Column(8, Columns("*,Auto,Auto", titleBlock, Note(locked ? "" : Size(Bytes([name])), size: 12), action));
            if (options != null) content.Children.Add(picker);
            rows.Children.Add(Card(content, 12));
        }
        Add("Siax", "4x NMKD Siax 200k", T("Апскейл", "Upscale"));
        Add("Fog", "Depth Anything V2 Small", T("Туман и размытие", "Fog and depth blur"));
        Add("Light", Light, T("Изменение освещения", "Change lighting"), LightModels);
        Add("Geometry", Geometry, T("Смарт-мокап и изменение ракурса", "Mockup and viewpoint"), GeometryModels);
        var names = Selection.Concat(new[] { "4x NMKD Siax 200k", "Depth Anything V2 Small" })
            .Concat(LightModels).Concat(GeometryModels).Where(installed.Contains).ToArray();
        if (names.Length == 0) return rows;
        rows.Children.Add(Columns("*,Auto", Heading(T("Установленные модели", "Installed models"), 16), Note(Size(Bytes(names)))));
        var files = Ui.Column(0);
        foreach (var name in names)
        {
            var key = "Local" + Array.IndexOf(names, name);
            var action = Selection.Contains(name) ? (Control)Note(T("Встроена", "Included"), size: 12)
                : SetupLink(T("Удалить", "Delete"), () => { remove = name; render(); }, 12);
            if (action is Button) action.Name = "Delete_" + key;
            files.Children.Add(InsetRow(Columns("*,Auto,Auto", Note(name, Palette.Foreground), Note(Size(Bytes([name])), size: 12), action), vertical: 10));
            if (remove == name) files.Children.Add(Confirm(key, () => { installed.Remove(name); tools.Remove(name); }, render));
        }
        rows.Children.Add(Card(files, 0));
        return rows;
    }

    internal IEnumerable<EngineProfile> PromptModels()
    {
        foreach (var p in Generators.Where(p => chosen.Contains(p.Id)))
            if (p.PaidApi ? hasComfy || hasCloud : hasComfy && (installed.Contains(p.Id) || Pending(p.Id))) yield return p;
        if (hasApi)
            foreach (var e in entries.Where(e => e.Role <= 1))
                if (DirectChoiceFor("api:" + e.Id) is { } choice) yield return choice.Engine with { DisplayName = e.Name };
        if (hasCli && DirectChoiceFor("cli") is { } cli) yield return cli.Engine with { DisplayName = CodexLabel };
    }

    private sealed record Choice(string Key, string Name, string Group);
    private IEnumerable<Choice> Options(AiTaskKind task)
    {
        foreach (var p in Generators.Where(p => chosen.Contains(p.Id) && Tasks(p).Contains(task)))
        {
            if (p.PaidApi && (hasComfy || hasCloud)) yield return new(p.Id, p.ModelName!, "ComfyUI credits");
            if (!p.PaidApi && hasComfy && installed.Contains(p.Id)) yield return new(p.Id, p.ModelName!, "ComfyUI");
        }
        if (hasComfy && task is AiTaskKind.Upscale or AiTaskKind.ObjectSelection)
            foreach (var tool in Additional.Where(t => installed.Contains(t.Key) && t.Background == (task == AiTaskKind.ObjectSelection)))
                yield return new(tool.Key, tool.Title, "ComfyUI");
        if (hasApi)
            foreach (var e in entries.Where(e => e.Role switch
            {
                2 => task == AiTaskKind.Upscale, 3 => task == AiTaskKind.ObjectSelection,
                1 => task == AiTaskKind.GenerateImage, _ => task is AiTaskKind.GenerateImage or AiTaskKind.ImageEdit ||
                    NativeGemini(e) && task is AiTaskKind.GenerativeFill or AiTaskKind.Upscale
            })) yield return new("api:" + e.Id, e.Name, "API · " + apiName);
        if (hasCli && task is AiTaskKind.GenerateImage or AiTaskKind.ImageEdit) yield return new("cli", CodexLabel, "Codex CLI");
        if (task == AiTaskKind.Upscale && installed.Contains("4x NMKD Siax 200k") && tools.Contains("4x NMKD Siax 200k")) yield return new("siax", "NMKD Siax", "Composa");
        if (task == AiTaskKind.ObjectSelection && installed.Contains("MODNet")) yield return new("base", "U²-Net lite / MODNet", "Composa");
    }

    private static ComboBox GroupedPicker(AiTaskKind task, Choice[] choices, string? selected, Action<string> update)
    {
        var items = new List<object>();
        foreach (var group in choices.GroupBy(model => model.Group))
        {
            items.Add(AiGenerationControls.ModelGroupHeader(group.Key));
            items.AddRange(group);
        }
        var picker = SetupInput(new ComboBox { Name = "Operation_" + task, ItemsSource = items,
            ItemTemplate = new FuncDataTemplate<Choice>((item, _) => Note(item!.Name, Palette.Foreground, 12)),
            SelectionBoxItemTemplate = new FuncDataTemplate<Choice>((item, _) => Note(item!.Name + "  ·  " + item.Group, Palette.Foreground, 12)),
            SelectedItem = choices.FirstOrDefault(c => c.Key == selected) ?? choices[0] });
        picker.SelectionChanged += (_, _) => { if (picker.SelectedItem is Choice item) update(item.Key); };
        return picker;
    }
}
#endif
