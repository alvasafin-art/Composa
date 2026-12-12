#if DEBUG
using Avalonia;
using Avalonia.LogicalTree;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.AI;
using Composa.App.AI;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

internal sealed partial class AiSetupPreview
{
    private string apiName = "OpenRouter", endpoint = "https://openrouter.ai/api/v1", apiKey = "preview-only";
    private int protocol;
    private sealed record Entry(string Id, string Name, int Role);
    private readonly List<Entry> entries = [new("google/gemini-3.1-flash-image-preview", "Nano Banana 2", 0)];
    private Control ApiForm()
    {
        var models = Ui.Column(8);
        var roles = new[] { T("Создание и редактирование", "Generate and edit"), T("Только создание", "Generate only"),
            T("Апскейл", "Upscale"), T("Выделение объекта", "Subject selection") };
        var id = Input("studio/image-v2", "provider/model-id", _ => {});
        var alias = Input(T("Моя модель", "My model"), T("Название в Composa", "Name in Composa"), _ => {});
        var role = Pick(roles, 0, _ => {});
        var warning = Note("", Palette.SettingsWarningText, 12);
        warning.IsVisible = false;
        void Refresh()
        {
            models.Children.Clear();
            foreach (var entry in entries)
            {
                var remove = SetupLink(T("Убрать", "Remove"), () => { entries.Remove(entry); Refresh(); });
                models.Children.Add(InsetRow(Columns("*,Auto", Ui.Column(4, Heading(entry.Name, 14),
                    Note(entry.Id + "   ·   " + roles[entry.Role], size: 12)), remove), vertical: 10));
            }
        }
        Refresh();
        var add = Ui.Column(11);
        add.IsVisible = false;
        var open = SetupLink(T("+ Добавить модель по ID", "+ Add model by ID"), () =>
        {
            add.IsVisible = !add.IsVisible;
            if (add.IsVisible) alias.Focus();
        }, 13);
        open.Name = "AddById";
        add.Children.Add(SetupColumns(Field(T("Название в Composa", "Name in Composa"), alias), Field(T("Идентификатор модели", "Model ID"), id)));
        add.Children.Add(Field(T("Поддерживаемые операции", "Supported operations"), role));
        add.Children.Add(Note(T("Проверьте возможности модели у сервиса. Для апскейла и выделения нужен совместимый формат запроса.",
            "Check the provider’s model capabilities. Upscaling and selection require compatible requests."), size: 12));
        add.Children.Add(warning);
        add.Children.Add(ActionButton("AddModel", T("Добавить модель", "Add model"), () =>
        {
            var key = id.Text?.Trim() ?? "";
            var label = alias.Text?.Trim() ?? "";
            if (key == "" || label == "" || entries.Any(e => e.Id == key))
            {
                warning.Text = T("Укажите название и уникальный ID модели.", "Enter a name and a unique model ID.");
                warning.IsVisible = true;
                return;
            }
            entries.Add(new(key, label, role.SelectedIndex));
            warning.IsVisible = add.IsVisible = false;
            id.Text = alias.Text = "";
            Refresh();
        }));
        var formats = new[] { "OpenRouter Images", "OpenAI Images" };
        return Card(Ui.Column(13,
            SetupColumns(Field(T("Название подключения", "Connection name"), Input(apiName, T("Например, Студия", "My studio"), v => apiName = v)),
                Field(T("Формат API", "API format"), Pick(formats, protocol, v => protocol = v))),
            Field(T("Базовый адрес API", "API base URL"), Input(endpoint, "https://api.example.com/v1", v => endpoint = v)),
            Field(T("Ключ API", "API key"), Input(apiKey, "sk-…", v => apiKey = v, true)),
            Heading(T("Модели сервиса", "Service models"), 15), models, open, add), 18);
    }
    private string DownloadLabel()
    {
        if (comfy == "cloud") return "";
        double bytes = 0;
        foreach (var p in SelectedProfiles.Where(p => !p.PaidApi && !(comfy == "address" && p.Id == "flux3-image-klein")))
        {
            var size = Describe(p.Id).Size;
            if (!double.TryParse(size.Split(' ')[0], System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture, out var gb)) return T("Уточняется", "Pending");
            bytes += gb * 1e9;
        }
        return bytes > 0 ? "≈ " + Size((long)bytes) : T("Без загрузки", "No download");
    }
    private Control Review()
    {
        var list = Ui.Column(11, Note(T("Скачаются только недостающие файлы. Размеры загрузок указаны приблизительно.",
            "Only missing files are downloaded. Download sizes are estimates.")));
        void Row(string key, string title, string description, string size = "")
        {
            var edit = SetupLink(T("Изменить", "Edit"), () => { reviewing = true; Go(key); }, 13);
            edit.Name = "Edit_" + key;
            list.Children.Add(Card(Columns("*,Auto,Auto", Ui.Column(6, Heading(title, 15), Note(description)), Note(size), edit), 18));
        }
        if (source == "comfy")
        {
            Row("comfy", comfy == "cloud" ? "Comfy Cloud" : "ComfyUI", comfy switch
            {
                "cloud" => T("Оплата кредитами Comfy", "Comfy credits"), "install" => devices[device] + " · " + folder, _ => address
            }, comfy == "install" ? Units("≈ 1.48 GB") : "");
            var models = SelectedProfiles.Select(p => p.ModelName).ToArray();
            Row("models", T("Создание и редактирование", "Create and edit"),
                models.Length > 0 ? string.Join(" · ", models) : T("Модели не выбраны", "No models selected"), DownloadLabel());
            if (comfy != "cloud") Row("tools", T("Дополнительные инструменты", "Additional tools"),
                extra.Count > 0 ? string.Join(" · ", extra) : T("Не выбраны", "None selected"),
                extra.Contains("SeedVR2") ? T("Зависит от сборки", "Varies by build") : extra.Count == 0 ? "" :
                    "≈ " + Size(extra.Sum(k => k == "BiRefNet" ? 446 : k == "UltraSharp" ? 133 : 67) * 1000000L));
        }
        if (source == "api") Row("api", apiName, string.Join(" · ", entries.Select(e => e.Name)));
        if (source == "cli") Row("cli", "Codex CLI", T("На этом компьютере", "On this computer"));
        var selected = new List<string> { T("Выделение объектов", "Object selection") };
        if (tools.Contains("4x NMKD Siax 200k")) selected.Add(T("Апскейл", "Upscale"));
        if (tools.Contains("Depth Anything V2 Small") || tools.Contains("Metric3Dv2 ViT-Small")) selected.Add(T("Туман и размытие", "Fog and blur"));
        if (tools.Contains("Metric3Dv2 ViT-Small")) selected.Add(T("Изменение освещения", "Change lighting"));
        if (tools.Contains("MoGe-2 ViT-S")) selected.Add(T("Смарт-мокап и ракурс", "Mockup and viewpoint"));
        Row("local", T("Инструменты Composa", "Composa tools"), string.Join(" · ", selected), Size(Bytes(Selection.Concat(tools))));
        return list;
    }
    private IEnumerable<EngineProfile> SelectedProfiles => Generators.Where(p => chosen.Contains(p.Id) && (comfy != "cloud" || p.PaidApi));
    private async void OpenSettings()
    {
        hasComfy |= source == "comfy" && comfy != "cloud";
        hasCloud |= source == "comfy" && comfy == "cloud";
        hasApi |= source == "api";
        hasCli |= source == "cli";
        library = source switch { "comfy" => hasComfy ? "ComfyUI" : "Cloud", "api" => "API", "cli" => "CLI", _ => "Composa" };
        await AiDialogs.SettingsDialog(wizard, new Settings { Language = Locale.Language, ComfyServerUrl = "",
            Theme = ((App)Application.Current!).CurrentTheme }, service, 6);
    }
    internal void ConfigureSettings(DialogWindow settings)
    {
        settings.Title += T(" · Предпросмотр", " · Preview");
        settings.FooterButtons.Children.Clear();
        settings.FooterButtons.Children.Add(ActionButton("ClosePreview", T("Закрыть", "Close"), () => settings.Close(false)));
        settings.CanAccept = false;
    }
    internal bool ShowSettings(StudioSettingsPages pages, TextBlock scope)
    {
        var index = pages.SelectedIndex;
        if (index == 7)
            foreach (var button in pages.GetLogicalDescendants().OfType<Button>().Where(b => b.Name?.StartsWith("Install") == true))
                button.IsEnabled = false;
        if (index is not (0 or 1 or 5 or 6 or 11)) return false;
        scope.Text = T("Предпросмотр · настройки не сохраняются в профиль", "Preview · changes are not saved to your profile");
        var body = Ui.Column(16);
        body.Margin = new Thickness(34, 25, 34, 20);
        pages.Content = Scroll(body);
        void Refresh()
        {
            body.Children.Clear();
            body.Children.Add(Heading(index == 1 ? "Models" : index == 6 ? "Operations" : "Connections", 25));
            body.Children.Add(index switch
            {
                1 => Library(Refresh),
                6 => Operations(() => pages.SelectedIndex = 1),
                _ => Connections(Refresh)
            });
        }
        Refresh();
        return true;
    }

    private string? activeConnection;
    private Control Connections(Action render)
    {
        var list = Ui.Column(10);
        void Connection(string id, string label, string description, bool connected, Func<Control> form, Action save)
        {
            var expanded = activeConnection == id;
            var button = ActionButton("Connect_" + id, expanded ? T("Свернуть", "Collapse") :
                connected ? T("Настроить", "Configure") : T("Подключить", "Connect"), () =>
            {
                activeConnection = expanded ? null : id;
                render();
            });
            button.Width = 120;
            var col = Ui.Column(13, Columns("*,Auto", Ui.Column(5, Heading(label, 15),
                Note(description, connected ? Palette.SettingsSuccessText : Palette.Secondary)), button));
            if (expanded)
            {
                col.Children.Add(form());
                var apply = ActionButton("Apply_" + id, T("Готово", "Done"), () =>
                {
                    save();
                    activeConnection = null;
                    render();
                }, true);
                apply.HorizontalAlignment = HorizontalAlignment.Right;
                col.Children.Add(apply);
            }
            list.Children.Add(Card(col, 16));
        }
        Connection("Comfy", "ComfyUI", hasComfy ? address : T("Сервер по адресу или установка на этот компьютер", "Connect by URL or install here"),
            hasComfy, () => ComfyForm(render, true), () => hasComfy = true);
        Connection("Cloud", "Comfy Cloud", hasCloud ? T("Подключено", "Connected") : T("Облачный аккаунт Comfy", "Comfy cloud account"),
            hasCloud, () => Field(T("Ключ Comfy Cloud", "Comfy Cloud key"), Input("preview-only", "comfy-…", _ => {}, true)), () => hasCloud = true);
        Connection("API", hasApi ? apiName + " · API" : "API", hasApi ? endpoint : T("Один ключ для всех совместимых моделей сервиса", "One key for compatible models"),
            hasApi, ApiForm, () => hasApi = true);
        Connection("CLI", "Codex CLI", hasCli ? T("Подключено", "Connected") : T("Через подписку Codex", "Use your Codex subscription"),
            hasCli, CliForm, () => hasCli = true);
        return list;
    }
    private Control Library(Action render)
    {
        var tabs = Tabs(library, id => { library = id; render(); }, ("Composa", "Composa", true), ("ComfyUI", "ComfyUI", hasComfy),
            ("Cloud", "Comfy Cloud", hasCloud), ("API", "API", hasApi), ("CLI", "Codex CLI", hasCli));
        var list = Ui.Column(13, tabs);
        if (library == "Composa") list.Children.Add(LocalTools());
        else if (library == "CLI") list.Children.Add(CliForm());
        else if (library == "API")
        {
            list.Children.Add(Heading(apiName, 16));
            foreach (var entry in entries) list.Children.Add(Card(Ui.Column(4, Heading(entry.Name), Note(entry.Id))));
        }
        else
        {
            var local = library == "ComfyUI";
            Control Group(IEnumerable<EngineProfile> profiles) =>
                Card(Ui.Column(0, profiles.Select(p => ModelCard(p, compact: true, changed: render)).ToArray()), 0);
            var models = Generators.Where(p => local || p.PaidApi).ToArray();
            var active = models.Where(p => chosen.Contains(p.Id)).ToArray();
            if (active.Length > 0)
            {
                list.Children.Add(Heading(T("Подключены", "Enabled"), 15));
                list.Children.Add(Group(active));
            }
            if (local)
            {
                list.Children.Add(Disclosure(T("Апскейл и работа с фоном", "Upscale and background"), Utilities(), out _));
                var available = models.Where(p => !p.PaidApi && !chosen.Contains(p.Id)).ToArray();
                if (available.Length > 0)
                {
                    list.Children.Add(Heading(T("Доступны для загрузки", "Available to download"), 15));
                    list.Children.Add(Group(available));
                }
            }
            var credit = models.Where(p => p.PaidApi && !chosen.Contains(p.Id)).ToArray();
            if (credit.Length > 0)
            {
                var section = Group(credit);
                if (local) list.Children.Add(Disclosure(T("За кредиты Comfy", "Comfy credits"), section, out _));
                else list.Children.Add(section);
            }
        }
        return list;
    }

    private readonly Dictionary<AiTaskKind, string> assignments = [];
    private Control Operations(Action libraryPage)
    {
        string[] Options(AiTaskKind task)
        {
            var items = new List<string>();
            if (hasComfy || hasCloud) items.AddRange(SelectedProfiles.Where(p => Tasks(p).Contains(task)).Select(p => p.ModelName + " · " + (p.PaidApi ? "Comfy" : "ComfyUI")));
            if (hasApi) items.AddRange(entries.Where(e => e.Role switch
            {
                2 => task == AiTaskKind.Upscale, 3 => task == AiTaskKind.ObjectSelection,
                1 => task == AiTaskKind.GenerateImage, _ => task is AiTaskKind.GenerateImage or AiTaskKind.ImageEdit
            }).Select(e => e.Name + " · " + apiName));
            if (hasCli && task is AiTaskKind.GenerateImage or AiTaskKind.ImageEdit) items.Add("GPT Image · Codex CLI");
            if (task == AiTaskKind.Upscale)
            {
                if (tools.Contains("4x NMKD Siax 200k")) items.Add("NMKD Siax · Composa");
                if (hasComfy) items.AddRange(extra.Where(x => x != "BiRefNet").Select(x => x + " · ComfyUI"));
            }
            if (task == AiTaskKind.ObjectSelection)
            {
                items.Add("EfficientSAM S · Composa");
                if (hasComfy && extra.Contains("BiRefNet")) items.Add("BiRefNet · ComfyUI");
            }
            return items.ToArray();
        }
        var advanced = Ui.Column(12);
        Control Row(AiTaskKind task, string title)
        {
            var options = Options(task);
            var selected = assignments.GetValueOrDefault(task) ?? assignments.GetValueOrDefault(AiTaskKind.ImageEdit);
            var current = Math.Max(0, Array.IndexOf(options, selected));
            Control choice = options.Length > 0 ? Pick(options, current, i =>
            {
                assignments[task] = options[i];
                if (task == AiTaskKind.ImageEdit) Populate();
            }) : SetupLink(T("Открыть библиотеку моделей", "Open model library"), libraryPage, 12);
            return Columns("2*,3*", Note(title, Palette.Foreground), choice);
        }
        void Populate()
        {
            advanced.Children.Clear();
            foreach (var task in new[] { AiTaskKind.GenerativeFill, AiTaskKind.RemoveObject, AiTaskKind.GenerativeExpand, AiTaskKind.ChangeBackground, AiTaskKind.Harmonize })
                advanced.Children.Add(Row(task, Locale.T(task.DisplayName())));
        }
        Populate();
        advanced.IsVisible = false;
        var expand = SetupLink(T("Выбрать модели для отдельных операций", "Choose models per operation"), () =>
        {
            advanced.IsVisible = !advanced.IsVisible;
        }, 13);
        expand.Name = "Advanced";
        expand.HorizontalAlignment = HorizontalAlignment.Left;
        return Ui.Column(16, Heading(T("Модели по умолчанию", "Default models"), 16),
            Card(Ui.Column(13, Row(AiTaskKind.GenerateImage, T("Создание изображений", "Image generation")),
                Row(AiTaskKind.ImageEdit, T("Редактирование изображений", "Image editing")),
                expand, advanced), 18),
            Heading(T("Другие инструменты", "Other tools"), 16),
            Card(Ui.Column(13, Row(AiTaskKind.ObjectSelection, T("Выделение объектов", "Object selection")),
                Row(AiTaskKind.Upscale, T("Апскейл", "Upscale"))), 18));
    }
}
#endif
