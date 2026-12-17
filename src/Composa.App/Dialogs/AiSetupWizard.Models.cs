using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.AI;
using Composa.App.AI;
using static Composa.App.Dialogs.StudioSettingsLayout;

namespace Composa.App.Dialogs;

internal sealed partial class AiSetupWizard
{
    private sealed record Description(string Summary, string License, string Size, bool Restricted = true);
    private static Description Describe(string id) => id switch
    {
        "flux3-image-klein" => new(T("Создаёт изображения по описанию и меняет отдельные части кадра. Например, можно заменить фон или убрать лишний предмет.",
            "Generate images from text and edit parts of a scene. Replace the background or remove an unwanted object."),
            T("Коммерческое использование с ограничениями", "Commercial use subject to conditions"), "13.42 GB"),
        "qwen-image-2.1-turbo" => new(T("Подходит для сложных правок по описанию. Можно заменить предмет, изменить окружение или расширить кадр.",
            "Make detailed edits from instructions, replace an object, change its surroundings or extend an image."),
            T("Только для исследований и оценки", "Research and evaluation only"), "29.35 GB"),
        "ideogram-4.6-dev" => new(T("Создаёт изображения с нуля и редактирует готовые. Хорошо передаёт мелкие детали, сохраняет стиль при правках и работает с надписями.",
            "Create images and edit existing ones while preserving style, fine detail and lettering."),
            T("Коммерческое использование с ограничениями", "Commercial use subject to conditions"), "19.28 GB"),
        "flux2-klein-intel-xpu" => new(T("Можно заменить предмет или фон, сохранив остальную сцену. Для точной правки выделите область маской.",
            "Replace an item or background while keeping the scene. Use a mask for precise edits."),
            T("Только для некоммерческого использования", "Non-commercial use only"), "17.8 GB"),
        "krea-2-turbo" => new(T("Подходит для поиска стиля и композиции. Изменить готовое изображение в Composa этой моделью нельзя.",
            "Explore styles and compositions. It cannot edit an existing picture in Composa."),
            T("Коммерческое использование с ограничениями", "Commercial use subject to conditions"), "18.99 GB"),
        "z-image" or "z-image-turbo" => new(id == "z-image-turbo"
            ? T("Быстро набрасывает варианты по описанию. Для точечных правок понадобится другая модель.",
                "Quickly sketch ideas from a description. Local edits require another model.")
            : T("Подходит для детальных сцен с нуля. Работает с текстовым описанием.",
                "Build detailed scenes from scratch. Use a text prompt."),
            T("Разрешено коммерческое использование · Apache 2.0", "Commercial use allowed · Apache 2.0"), id == "z-image" ? "" : "20.69 GB", false),
        "nano-banana-3" => Paid(T("Создаёт и редактирует изображения по тексту и образцам, в том числе по маске. Через прямой API Google также доступны прозрачный фон, разделение на слои, SVG и апскейл.",
            "Create and edit images using prompts, references and masks. The direct Google API also offers transparent backgrounds, layer separation, SVG and upscaling.")),
        "nano-banana-2" => Paid(T("Создаёт варианты по тексту и образцам. Можно изменить фон, убрать предмет или продолжить изображение за границами кадра.",
            "Create variations from prompts and references. Replace the background, remove an object or extend an image.")),
        "chatgpt-image-2.5" or "chatgpt-image-2.6" => Paid(T("Создаёт изображения и меняет отдельные детали по инструкции. Для точной правки укажите область.",
            "Create images and change details from instructions. Mark a region for precise edits.")),
        "seedream-5.5" => Paid(T("Создаёт варианты композиции и стиля по образцу. Можно перенести детали с одного изображения на другое.",
            "Explore layouts and styles from a reference. Transfer details from one image to another.")),
        _ => new(T("Работает через аккаунт Comfy без загрузки весов. Для каждого запуска нужны интернет и кредиты.",
            "Uses your Comfy account without downloading weights. Each run requires internet and credits."),
            T("Действуют условия сервиса", "Service terms apply"), "", false)
    };
    private static readonly string[] Order = ["ideogram-4.6-dev", "flux3-image-klein", "qwen-image-2.1-turbo", "z-image-turbo", "flux2-klein-intel-xpu", "krea-2-turbo", "z-image"];
    private IEnumerable<EngineProfile> Generators => service.Engines.Profiles.Where(p => p.ModelName != null && (demo || Available(AiTaskKind.GenerateImage).Any(c => c.Engine.Id == p.Id)) &&
        p.Binding(AiTaskKind.GenerateImage) != null).OrderBy(p => p.PaidApi ? p.Id == "nano-banana-3" ? 90 : 100 : Array.IndexOf(Order, p.Id));
    private IEnumerable<AiTaskKind> Tasks(EngineProfile p) => !demo
        ? choices.Where(pair => !ImageOperationModels.IsUtility(pair.Key) && pair.Value.Any(c => c.Engine.Id == p.Id)).Select(pair => pair.Key)
        : p.Tasks.Select(b => b.Task).Where(t =>
        AiGenerationControls.IsOperationEnabled(t) && t is not (AiTaskKind.ObjectSelection or AiTaskKind.SelectSubject or AiTaskKind.Upscale));
    private static string Size(long bytes) => bytes >= 1000000000 ? $"{bytes / 1e9:0.##} " + T("ГБ", "GB") : $"{Math.Ceiling(bytes / 1e6)} " + T("МБ", "MB");
    private static string Units(string size) => Locale.Language == "ru" ? size.Replace(".", ",").Replace("GB", "ГБ").Replace("MB", "МБ") : size;
    private static void Set(HashSet<string> set, string key, bool enabled)
    {
        if (enabled) set.Add(key); else set.Remove(key);
    }

    private Control Models()
    {
        var rows = Ui.Column(10);
        void Populate()
        {
            rows.Children.Clear();
            if (comfy != "cloud" || !demo && Generators.Any(p => !p.PaidApi))
            {
                var tabs = Tabs(paid ? "paid" : "local", id => { paid = id == "paid"; Populate(); },
                    ("local", T("На устройстве", "On device"), true), ("paid", T("За кредиты Comfy", "Comfy credits"), true));
                tabs.MaxWidth = 385;
                tabs.HorizontalAlignment = HorizontalAlignment.Left;
                rows.Children.Add(tabs);
            }
            rows.Children.Add(Note(paid ? T("Запросы расходуют кредиты Comfy. Оплата зависит от модели.", "Each run uses Comfy credits. Rates vary by model.")
                : T("Выберите одну или несколько моделей. Условия лицензий относятся к запуску модели.", "Select one or more models. Licences apply to running the model.")));
            if (!demo && paid && comfy != "cloud")
                rows.Children.Add(Field(T("Ключ Comfy.org", "Comfy.org key"), Input(cloudKey, "comfy-…", v => cloudKey = v, true)));
            if (!demo && !paid && comfy == "install")
            {
                void SelectPreset(string id)
                {
                    chosen.RemoveWhere(Order.Contains);
                    chosen.Add(id);
                    Populate();
                }
                var memory = adapter?.DedicatedMemory ?? 0;
                rows.Children.Add(Note(DeviceName + (memory > 0 && Device == RecommendedDevice ? " · " + Size((long)memory) : "") +
                    T("  ·  Свободно ", "  ·  Free space ") + Size(FreeBytes)));
                rows.Children.Add(Ui.Row(16,
                    SetupLink(T("Компактный · FLUX 3", "Compact · FLUX 3"), () => SelectPreset("flux3-image-klein")),
                    SetupLink(T("Универсальный · Ideogram", "General · Ideogram"), () => SelectPreset("ideogram-4.6-dev")),
                    SetupLink(T("Без токена · Qwen", "No token · Qwen"), () => SelectPreset("qwen-image-2.1-turbo"))));
            }
            foreach (var p in Generators.Where(p => p.PaidApi == paid)) rows.Children.Add(ModelCard(p));
            if (!demo && !Generators.Any(p => p.PaidApi == paid))
                rows.Children.Add(Note(T("На этом сервере нет совместимых моделей в этой категории.", "No compatible models in this category on this server.")));
        }
        Populate();
        return rows;
    }

    private static Description Paid(string text) => new(text, T("Коммерческое использование по условиям сервиса Comfy", "Commercial use subject to Comfy terms"), "", false);

    internal static string ModelSize(string id) => Units(Describe(id).Size);
    internal static int ModelOrder(string id) => id == "nano-banana-3" ? -1 : Array.IndexOf(Order, id) is >= 0 and var i ? i : 100;

    internal static StackPanel ModelInfo(EngineProfile p, IEnumerable<AiTaskKind> tasks, Window wizard, TextBlock status)
    {
        var info = Describe(p.Id);
        var operations = tasks.Where(t => t is not (AiTaskKind.GenerateImage or AiTaskKind.ImageEdit))
            .Select(t => t == AiTaskKind.GenerativeFill ? T("Правка по маске", "Masked editing") : Locale.T(t.DisplayName())).ToList();
        if (p.Id is "qwen-image-2.1-turbo" or "flux3-image-klein" or "ideogram-4.6-dev")
            operations.Add(T("Области по координатам (BBoxes)", "Coordinate regions (BBoxes)"));
        var details = new WrapPanel { ItemSpacing = 17, LineSpacing = 6 };
        foreach (var operation in operations) details.Children.Add(Note(operation, size: 12));
        var more = Ui.Column(10, Note(info.Summary, Palette.Foreground));
        if (operations.Count > 0) more.Children.Add(details);
        more.Children.Add(License(p, info, wizard, status));
        return more;
    }

    internal static Button LicenseLink(string label, string url, Window owner, TextBlock status)
    {
        var link = SetupLink(label + "  ↗", async () =>
        {
            if (!await owner.Launcher.LaunchUriAsync(new Uri(url))) status.Text = url;
        }, 12);
        link.HorizontalAlignment = HorizontalAlignment.Left;
        return link;
    }

    internal static Control UtilityLicense(EngineProfile engine, string? file, Window owner, TextBlock status)
    {
        var name = file?.Replace('\\', '/').Split('/').Last() ?? "";
        var (label, url) = (engine.ApiModel, engine.Id, name.ToLowerInvariant()) switch
        {
            (PartnerNodes.NanoBananaUpscale, _, _) => ("Commercial use depends on the provider terms", "https://ai.google.dev/gemini-api/terms"),
            (_, _, "4x-ultrasharpv2.safetensors") => ("Non-commercial use only · CC BY-NC-SA 4.0", "https://huggingface.co/Kim2091/UltraSharpV2"),
            (_, _, "4x_nmkd-siax_200k.pth") => ("Commercial use allowed · WTFPL", "https://openmodeldb.info/models/4x-NMKD-Siax-CX"),
            (_, "seedvr2-native", _) => ("Commercial use allowed · Apache 2.0", "https://huggingface.co/ByteDance-Seed/SeedVR2-7B"),
            (_, _, var value) when value.StartsWith("birefnet_v2_", StringComparison.Ordinal) =>
                ("Commercial use subject to conditions · DINOv3", "https://huggingface.co/Comfy-Org/BiRefNet-v2"),
            (_, _, "birefnet.safetensors" or "birefnet-hr.safetensors" or "birefnet-matting.safetensors") =>
                ("Commercial use allowed · MIT", "https://github.com/ZhengPeng7/BiRefNet/blob/main/LICENSE"),
            (_, _, _) when engine.PaidApi => ("Commercial use depends on the provider terms", "https://www.comfy.org/terms-of-service"),
            _ => ("Check the commercial-use terms for the installed file.", "")
        };
        return url.Length == 0 ? Note(label) : LicenseLink(Locale.T(label), url, owner, status);
    }

    private static Button License(EngineProfile p, Description info, Window wizard, TextBlock status)
    {
        var url = p.Id switch
        {
            "ideogram-4.6-dev" => "https://huggingface.co/ideogram-ai/Ideogram-4.6-dev/blob/main/model_licenses/LICENSE-IDEOGRAM-4-6-NON-COMMERCIAL",
            "flux3-image-klein" => "https://huggingface.co/black-forest-labs/flux-3-image-klein-comfy/blob/main/LICENSE.md",
            "flux2-klein-intel-xpu" => "https://huggingface.co/black-forest-labs/FLUX.2-klein-9B/blob/main/LICENSE.md",
            "qwen-image-2.1-turbo" => "https://huggingface.co/Qwen/Qwen-Image-2.1-Turbo/blob/main/LICENSE",
            "krea-2-turbo" => "https://www.krea.ai/krea-2-licensing",
            "z-image" or "z-image-turbo" => "https://www.apache.org/licenses/LICENSE-2.0",
            _ => "https://www.comfy.org/terms-of-service"
        };
        var link = LicenseLink(info.License, url, wizard, status);
        link.Name = "License_" + p.Id;
        link.HorizontalAlignment = HorizontalAlignment.Left;
        var orange = new SolidColorBrush(Color.Parse(((App)Application.Current!).CurrentTheme == EditorTheme.LightNeutral ? "#924600" : "#FFBA6D"));
        link.Foreground = p.PaidApi ? Palette.SettingsLink : !info.Restricted ? Palette.SettingsSuccessText :
            p.Id is "ideogram-4.6-dev" or "flux3-image-klein" or "krea-2-turbo" ? orange : Palette.SettingsWarningText;
        ToolTip.SetTip(link, p.Id switch
        {
            "ideogram-4.6-dev" => T("Годовая выручка с учётом связанных компаний должна быть ниже 1 млн долларов. Учитывайте также заказчика или работодателя. Для хостинга нужна отдельная лицензия.",
                "Annual revenue including affiliates must be below $1M. Check your employer or client too. Hosting requires separate terms."),
            "flux3-image-klein" => T("Для коммерческого использования действует порог выручки в 5 млн долларов и дополнительные условия.", "A $5M revenue threshold and additional conditions apply."),
            "krea-2-turbo" => T("Для коммерческого использования действует порог выручки в 1 млн долларов и дополнительные условия.", "A $1M revenue threshold and additional conditions apply."),
            _ => url
        });
        return link;
    }

    private readonly HashSet<string> expandedModels = [];

    private Control ModelCard(EngineProfile p, bool compact = false, Action? changed = null)
    {
        var info = Describe(p.Id);
        var badges = new WrapPanel { ItemSpacing = 6, LineSpacing = 4, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        if (Tasks(p).Contains(AiTaskKind.GenerateImage)) badges.Children.Add(Tag(T("Создание изображений", "Image generation")));
        if (Tasks(p).Contains(AiTaskKind.ImageEdit)) badges.Children.Add(Tag(T("Редактирование изображений", "Image editing")));
        var more = ModelInfo(p, Tasks(p), wizard, status);
        more.IsVisible = !compact;
        bool recommended = p.Id is "ideogram-4.6-dev" or "nano-banana-3";
        var name = Heading(p.ModelName!, compact ? 14 : 16);
        name.VerticalAlignment = VerticalAlignment.Center;
        var toggle = Toggle("Select_" + p.Id, p.ModelName!, chosen.Contains(p.Id), v => Set(chosen, p.Id, v));
#if DEBUG
        if (compact)
        {
            more.IsVisible = expandedModels.Contains(p.Id);
            string DetailsLabel() => more.IsVisible ? T("Свернуть", "Collapse") : T("Подробнее", "Details");
            Button help = null!;
            help = SetupLink(DetailsLabel(), () =>
            {
                more.IsVisible = !more.IsVisible;
                Set(expandedModels, p.Id, more.IsVisible);
                help.Content = DetailsLabel();
            }, 12);
            help.Name = "Details_" + p.Id;
            var files = SetupLink(p.PaidApi ? T("Области", "Regions") : T("Файлы и области", "Files and regions"),
                () => openFiles(p.Id, null), 12);
            files.Name = "Files_" + p.Id;
            var role = Tasks(p).Contains(AiTaskKind.ImageEdit) ? T("Создание и правка", "Generate and edit") : T("Создание", "Generation");
            return InventoryRow(p.Id, name, role, info.Size.Length == 0 ? "" : Units(info.Size), toggle, chosen,
                changed!, p.PaidApi, Ui.Row(15, help, files), more);
        }
#endif
        var title = Ui.Column(3, name);
        if (recommended) title.Children.Add(Note(T("Рекомендуем", "Recommended"), Palette.SettingsSuccessText, 12));
        title.VerticalAlignment = VerticalAlignment.Center;
        var already = demo ? comfy == "address" && p.Id == "ideogram-4.6-dev" : comfy == "address" && !p.PaidApi;
        var size = Note(already ? T("Уже есть", "Installed") : p.PaidApi ? "ComfyUI credits" : comfy == "cloud" ? "Comfy Cloud" : !demo && comfy == "install" ? Size(DownloadBytes(Plan(p))) : info.Size.Length == 0 ? T("Уточняется", "Pending") : Units(info.Size), already ? Palette.SettingsSuccessText : Palette.Secondary, 12);
        if (!demo && comfy == "install" && !p.PaidApi && Plan(p).Any(item => ComfyModelInstallation.Weights[item.File].Gated))
        {
            var access = Ui.Column(8, SetupLink(T("Принять условия на Hugging Face ↗", "Accept the terms on Hugging Face ↗"),
                async () =>
                {
                    var gated = Plan(p).First(item => ComfyModelInstallation.Weights[item.File].Gated);
                    var url = "https://huggingface.co/" + ComfyModelInstallation.Weights[gated.File].Path.Split("/resolve/")[0];
                    if (!await wizard.Launcher.LaunchUriAsync(new Uri(url))) status.Text = url;
                }, 13),
                Field(T("Токен чтения Hugging Face для этой загрузки", "Hugging Face read token for this download"),
                    Input(readToken, "hf_…", text => readToken = text, true)));
            var check = (Avalonia.Controls.Primitives.ToggleButton)toggle;
            access.IsVisible = check.IsChecked == true;
            check.IsCheckedChanged += (_, _) => access.IsVisible = check.IsChecked == true;
            more.Children.Add(access);
        }
        var header = Columns("*,Auto,Auto,Auto", title, badges, size, toggle);
        header.ColumnSpacing = 14;
        var row = Card(Ui.Column(9, header, more), 15);
        MarkSelection(row, (Avalonia.Controls.Primitives.ToggleButton)toggle);
        return row;
    }

    private void MarkSelection(Border row, Avalonia.Controls.Primitives.ToggleButton toggle)
    {
        void Update()
        {
            var active = toggle.IsEnabled && toggle.IsChecked == true;
            row.Background = active ? Palette.Selected : Palette.Panel;
            row.BorderBrush = active ? Palette.Accent : Palette.SettingsFieldLine;
            if (step == "models" && !inSettings)
                status.Text = T($"Выбрано моделей · {SelectedProfiles.Count()}", $"Selected models · {SelectedProfiles.Count()}") + "     " + DownloadLabel();
        }
        Update();
        toggle.IsCheckedChanged += (_, _) => Update();
    }
    private Control ToolRow(string id, string title, string description, string size, bool selected, Action<bool> change,
        bool locked = false, Control? picker = null)
    {
        var toggle = Toggle(id, title, selected, change, locked);
        var copy = Ui.Column(6, Heading(title, 15), Note(description));
        if (id == "BiRefNet") copy.Children.Insert(1, Note(T("Рекомендуем", "Recommended"), Palette.SettingsSuccessText, 12));
        var data = Ui.Column(8, copy);
        data.VerticalAlignment = VerticalAlignment.Center;
        if (picker != null) data.Children.Add(picker);
        var amount = Note(size, locked ? Palette.Secondary : Palette.Foreground, 12);
        var grid = id is "Siax" or "Fog" or "Light" or "Geometry"
            ? Columns("Auto,*,Auto,Auto", Example(id, title, 162), data, amount, toggle)
            : Columns("*,Auto,Auto", data, amount, toggle);
        grid.ColumnSpacing = 14;
        var card = Card(grid, 13);
        if (!inSettings) MarkSelection(card, (Avalonia.Controls.Primitives.ToggleButton)toggle);
        return card;
    }
    private sealed record Tool(string Key, string Title, string About, int Mb, string File)
    {
        public bool Background => Key.StartsWith("BiRefNet", StringComparison.Ordinal);
    }
    private static Tool[] Equipment => [
        new("BiRefNet", "BiRefNet v2 · DIS5K", T("Для большинства фотографий. Сохраняет тонкие края, волосы и провода при удалении фона.",
            "General background removal that preserves thin edges, hair and wires."), 625, "birefnet_v2_dis5k_bf16.safetensors"),
        new("BiRefNetLite", "BiRefNet v2 · Lite", T("Для быстрых вырезок на слабом компьютере. Может пропустить мелкие детали.",
            "Faster cutouts on smaller devices. Fine detail may be lost."), 71, "birefnet_v2_lite_dis5k_bf16.safetensors"),
        new("BiRefNetHR", "BiRefNet v2 · HRSOD", T("Отделяет главный объект на снимках высокого разрешения.",
            "Isolate the main subject in high-resolution photos."), 625, "birefnet_v2_hrsod_bf16.safetensors"),
        new("BiRefNetCOD", "BiRefNet v2 · COD", T("Находит объект, который сливается с фоном по цвету или фактуре.",
            "Find a subject that blends into the background."), 625, "birefnet_v2_cod_bf16.safetensors"),
        new("NMKD", "NMKD Siax · ×4", T("Компактная модель для чётких фотографий и JPEG с небольшими следами сжатия.",
            "Compact model for clear photos and lightly compressed JPEGs."), 67, "4x_NMKD-Siax_200k.pth"),
        new("UltraSharp", "UltraSharp V2 · ×4", T("Подчёркивает контуры и мелкие детали. Только некоммерческое использование (CC BY-NC-SA 4.0).",
            "Sharpens edges and fine details. Non-commercial use only (CC BY-NC-SA 4.0)."), 140, "4x-UltraSharpV2.safetensors"),
        new("SeedVR2", "SeedVR2 · 7B", T("Восстанавливает размытые детали, но может изменить их. Рекомендуем от 16 ГБ видеопамяти. Размер включает VAE.",
            "Reconstructs blurred detail but may change it. We suggest 16 GB of VRAM or more. Includes the VAE."), 8836, "seedvr2_7b_int8_convrot.safetensors")
    ];
    private bool Found(string id) => comfy == "address" && id is "BiRefNet" or "NMKD" or "ideogram-4.6-dev";
    private IEnumerable<Tool> Additional => Equipment.Where(t => extra.Contains(t.Key));
    private string ExtraSize() => Additional.Where(t => !Found(t.Key)).Sum(t => t.Mb) is > 0 and var mb
        ? Size(mb * 1000000L) : T("Без загрузки", "No download");
    private Control InstalledTools()
    {
        var column = Ui.Column(28);
        foreach (var task in new[] { AiTaskKind.ObjectSelection, AiTaskKind.Upscale })
        {
            var available = Available(task).OrderBy(c => c.Engine.PaidApi).ToArray();
            if (available.Length == 0) continue;
            bool cut = task == AiTaskKind.ObjectSelection;
            var title = cut ? T("Выделение и отделение от фона", "Selection and background removal") : T("Апскейл", "Upscale");
            var picture = Example(cut ? "cut" : "Siax", title, 222);
            picture.VerticalAlignment = VerticalAlignment.Top;
            var options = Ui.Column(8);
            void Populate()
            {
                options.Children.Clear();
                foreach (var choice in available)
                {
                    var info = Equipment.FirstOrDefault(t => choice.Identifier.EndsWith(t.File, StringComparison.OrdinalIgnoreCase));
                    options.Children.Add(ToolRow("Tool_" + task + "_" + options.Children.Count, info?.Title ?? choice.Name,
                        info?.About ?? (choice.Engine.PaidApi ? T("Каждый запуск расходует кредиты.", "Each run uses credits.") : choice.Identifier),
                        choice.Engine.PaidApi ? "ComfyUI credits" : comfy == "cloud" ? "Comfy Cloud" : T("Уже есть", "Installed"),
                        selectedTools.GetValueOrDefault(task)?.SelectionKey == choice.SelectionKey, value =>
                        {
                            if (value) selectedTools[task] = choice;
                            else selectedTools.Remove(task);
                            Populate();
                        }));
                }
            }
            Populate();
            var row = Columns("Auto,*", picture, options);
            row.ColumnSpacing = 18;
            column.Children.Add(Ui.Column(10, Heading(title, 16), row));
        }
        if (comfy != "cloud" && choices.Values.SelectMany(list => list).Any(c => c.Engine.PaidApi && PartnerNodes.IsTool(c.Engine.ApiModel)))
            column.Children.Add(Field(T("Ключ Comfy.org для платных операций", "Comfy.org key for paid tools"), Input(cloudKey, "comfy-…", v => cloudKey = v, true)));
        return column;
    }

    private Control Utilities()
    {
        if (!demo && comfy != "install") return InstalledTools();
        var column = Ui.Column(28);
        void Total() => status.Text = ExtraSize();
        foreach (var group in Equipment.GroupBy(t => t.Background))
        {
            var title = group.Key ? T("Выделение и отделение от фона", "Selection and background removal") : T("Апскейл", "Upscale");
            var example = Example(group.Key ? "cut" : "Siax", title, 222);
            var side = Ui.Column(10, Heading(title, 16));
            var options = Ui.Column(8);
            var section = Columns("Auto,*", example, options);
            example.VerticalAlignment = VerticalAlignment.Top;
            section.ColumnSpacing = 18;
            side.Children.Add(section);
            column.Children.Add(side);
            foreach (var tool in group)
                options.Children.Add(ToolRow(tool.Key, tool.Title, tool.About,
                    Found(tool.Key) ? T("Уже есть", "Installed") : Size(tool.Mb * 1000000L),
                    extra.Contains(tool.Key), v => { Set(extra, tool.Key, v); Total(); }));
            if (!demo)
            {
                var task = group.Key ? AiTaskKind.ObjectSelection : AiTaskKind.Upscale;
                foreach (var choice in Available(task).Where(c => PartnerNodes.IsTool(c.Engine.ApiModel)))
                {
                    options.Children.Add(ToolRow("Credits_" + choice.Engine.Id, choice.Name,
                        T("Работает через Comfy.org. Каждый запуск расходует кредиты.", "Uses Comfy.org credits per run."),
                        "ComfyUI credits", selectedTools.ContainsKey(task), value =>
                        {
                            if (value) selectedTools[task] = choice;
                            else selectedTools.Remove(task);
                        }));
                }
            }
        }
        if (!demo) column.Children.Add(Field(T("Ключ Comfy.org для платных операций", "Comfy.org key for paid tools"),
            Input(cloudKey, "comfy-…", v => cloudKey = v, true)));
        Total();
        return column;
    }
    private static readonly string[] Selection = ["EfficientSAM S", "ViTMatte", "U²-Net lite", "MODNet"];
    internal static bool IsBaseSelection(string name) => Selection.Contains(name);
    private static long Bytes(IEnumerable<string> names) => BuiltInModels.Groups.Where(g => names.Contains(g.Name))
        .SelectMany(g => g.Files).DistinctBy(f => f.Sha256).Sum(f => f.Bytes);
    private static readonly string[] LightModels = ["Metric3Dv2 ViT-Small", "Marigold v1.1 W4A16", "Marigold v1.1 INT8"];
    private static readonly string[] GeometryModels = BuiltInModels.Groups.Where(g => g.Name.StartsWith("MoGe")).Select(g => g.Name).ToArray();
    private int lightChoice, geometryChoice;
    private string Light => LightModels[lightChoice];
    private string Geometry => GeometryModels[geometryChoice];
    private Control LocalTools()
    {
        var rows = Ui.Column(12);
        var total = Note("", size: 12);
        void Total()
        {
            total.Text = T("К загрузке", "Download") + "  ·  " + Size(MissingBytes(Selection.Concat(tools)));
            status.Text = total.Text;
        }
        void Add(string id, string name, string label, string description)
        {
            var locked = id == "Fog" && tools.Contains(Light);
            var options = id == "Light" ? LightModels : id == "Geometry" ? GeometryModels : null;
            Control? choice = null;
            if (options != null)
            {
                var box = Pick(options, Array.IndexOf(options, name), i =>
                {
                    if (id == "Light") lightChoice = i; else geometryChoice = i;
                    tools.Remove(name);
                    tools.Add(options[i]);
                    removals.Remove(options[i]);
                    Populate();
                });
                box.Name = "BuiltIn_" + id;
                box.MaxWidth = 258;
                box.HorizontalAlignment = HorizontalAlignment.Left;
                choice = box;
            }
            var size = locked ? T("В составе освещения", "Included with lighting") :
                existingTools.Contains(name) ? T("Установлено", "Installed") : Size(MissingBytes([name]));
            rows.Children.Add(ToolRow(id, label, description, size, locked || tools.Contains(name), v =>
            {
                Set(tools, name, v);
                if (existingTools.Contains(name)) Set(removals, name, !v);
                if (tools.Contains(Light)) removals.Remove("Depth Anything V2 Small");
                Populate();
            }, locked, choice));
        }
        void Populate()
        {
            rows.Children.Clear();
            rows.Children.Add(Note(T("Выделение объектов уже входит в редактор.",
                "Object selection is included.")));
            rows.Children.Add(AiDialogs.VitMatteWeightTerms(wizard));
            Add("Siax", "4x NMKD Siax 200k", T("Апскейл", "Upscale"), T("Увеличьте разрешение и детализацию изображения.",
                "Increase image resolution and detail."));
            Add("Fog", "Depth Anything V2 Small", T("Туман и размытие", "Fog and depth blur"),
                T("Размойте любой план или добавьте туман, который становится гуще по мере удаления от камеры.",
                    "Blur any depth range or add fog that thickens with distance from the camera."));
            Add("Light", Light, T("Изменение освещения", "Change lighting"),
                T("Добавьте источники света, задайте их цвет и направление. В набор входят туман и размытие по глубине.",
                    "Add light sources and set their colour and direction. Includes fog and depth blur."));
            Add("Geometry", Geometry, T("Смарт-мокап и изменение ракурса сцены", "Smart Mockup and Viewpoint"),
                T("Нанесите логотип или принт на предмет. Изображение повторит рельеф и ракурс поверхности. Для смены ракурса сцены дополнительно нужна генеративная модель через ComfyUI, API или CLI.",
                    "Place a logo or print on an object. It follows the surface and perspective. Changing the camera angle also requires a generative model via ComfyUI, API or CLI."));
            rows.Children.Add(AiDialogs.MoGeWeightTerms(wizard, DepthChoice));
            Total();
            foreach (var pending in removals)
                rows.Children.Add(Note(T("После подтверждения будет удалена модель ", "Will be removed after confirmation · ") + pending, Palette.Accent));
            if (tools.Contains(Geometry) && geometryChoice != 0 || tools.Contains(Light) && lightChoice != 0)
                rows.Children.Add(Note(T("Для выбранной модели может потребоваться дополнительный движок. Выбор движка доступен в «Производительности».",
                    "You may need an additional runtime. Choose the runtime in Performance."), size: 12));
            rows.Children.Add(Disclosure(T("Состав загрузки", "Download details"), Ui.Column(5, Selection.Concat(tools.Where(n => n != "Depth Anything V2 Small" || !tools.Contains(Light))).Select(name =>
                Columns("*,Auto", Note(name, size: 12), Note(MissingBytes([name]) == 0 ? T("Установлено", "Installed") : Size(MissingBytes([name])), size: 12))).ToArray()), out _));
        }
        Populate();
        return rows;
    }
}
