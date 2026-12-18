using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.AI;
using Composa.App.AI;
using Composa.Vision;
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
    private static string Size(long bytes, bool roundUp = true)
    {
        if (bytes >= 1000000000) return $"{bytes / 1e9:0.##} " + T("ГБ", "GB");
        var megabytes = bytes / 1e6;
        return $"{(roundUp ? Math.Ceiling(megabytes) : Math.Round(megabytes))} " + T("МБ", "MB");
    }
    private static string Units(string size) => Locale.Language == "ru" ? size.Replace(".", ",").Replace("GB", "ГБ").Replace("MB", "МБ") : size;
    private static void Set(HashSet<string> set, string key, bool enabled)
    {
        if (enabled) set.Add(key); else set.Remove(key);
    }

    private bool manualModels;
    private string? suggestedId = IdeogramWorkflow.EngineId;
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> serverDrafts = new();
    private IReadOnlyDictionary<string, string> ServerFiles => serverDrafts.TryGetValue(address, out var files)
        ? files : demo ? new Dictionary<string, string>() : destination.ComfyModelsFor(address);

    private async void ChooseServerFiles(EngineProfile[] engines, Action refresh)
    {
        var original = service.SelectedEngine;
        var previous = ServerFiles;
        try
        {
            var scratch = new Settings();
            scratch.SetComfyModels(address, new Dictionary<string, string>(previous));
            var picker = new ComfyModelPicker(scratch, service, () => address) { Spacing = 18, WizardLayout = true };
#if DEBUG
            picker.PreviewFiles = demo;
#endif
            var selected = engines[0];
            picker.ShowFilesFor(selected, null);
            var form = Ui.Column(22, Note(T("Выберите файлы, которые видит сервер ComfyUI. Другая квантизация должна поддерживаться загрузчиком модели.",
                "Choose files listed by your ComfyUI server. The loader must support the selected quantization."), size: 14));
            if (engines.Length > 1)
                form.Children.Add(Field(T("Модель", "Model"), Pick(engines.Select(e => e.ModelName!).ToArray(), 0, i =>
                {
                    selected = engines[i];
                    picker.ShowFilesFor(selected, null);
                })));
            form.Children.Add(picker);
            var dialog = new DialogWindow(T("Файлы модели", "Model files") + (engines.Length == 1 ? " · " + selected.ModelName : ""),
                new Border { Width = Math.Min(680, wizard.Bounds.Width - 80), Padding = new Thickness(12, 14),
                    Child = new ScrollViewer { MaxHeight = Math.Max(200, wizard.Bounds.Height - 174), Content = form } }, Locale.T("Apply"));
            if (!await dialog.Ask(wizard) || demo) return;
            serverDrafts[address] = new Dictionary<string, string>(picker.Choices(address));
            ReadServerModels();
            if (!Generators.Any(p => p.Id == selected.Id) || chosen.Any(id => !Generators.Any(p => p.Id == id)))
            {
                serverDrafts[address] = previous;
                ReadServerModels();
                status.Text = T("Проверьте файлы и узлы модели на сервере. Изменения не применены.",
                    "Check the server files and nodes. Changes were not applied.");
                return;
            }
            chosen.Add(selected.Id);
            refresh();
        }
        catch (Exception error)
        {
            serverDrafts[address] = previous;
            status.Text = Locale.Message(error.Message);
        }
        finally { service.SelectedEngine = original; }
    }

    private Control Models()
    {
        var rows = Ui.Column(22);
        void Populate()
        {
            rows.Children.Clear();
            var all = Generators.ToArray();
            var selected = all.Where(p => chosen.Contains(p.Id)).ToArray();
            void Mode(bool manual)
            {
                manualModels = manual;
                Render();
            }
            if (!manualModels && selected.Length == 1 && !selected[0].PaidApi && comfy != "cloud")
            {
                var model = selected[0];
                var edit = Tasks(model).Contains(AiTaskKind.ImageEdit);
                var lead = model.Id != suggestedId ? T("Выбранная модель", "Selected model") :
                    edit ? T("Рекомендуем для начала", "Recommended to start") :
                    T("Создание изображений", "Create images");
                var intro = Ui.Column(10, Heading(lead, 20), Note(edit ?
                    comfy == "address" ?
                        T("На сервере уже есть подходящая модель. Можно продолжить без загрузки файлов.",
                            "A compatible model is ready on the server. No model download is needed.") :
                        T("Одна модель для создания и правки. Остальные можно добавить позже.",
                            "Start with one model. You can add others later in Settings.") :
                    T("Создавайте изображения по описанию. Для правки нужна другая модель.",
                        "Create images from a description. Editing requires a different model."), size: 14));
                var card = ModelCard(model, suggested: true);
                var manualLabel = T("Выбрать модели вручную", "Choose models manually");
                var change = ActionButton("ManualModels", manualLabel, () => Mode(true));
                change.Content = Ui.Row(10, Heading(manualLabel, 14), Chevron(Icons.ChevronRight));
                AutomationProperties.SetName(change, manualLabel);
                change.Background = Palette.SettingsSelection;
                change.HorizontalAlignment = HorizontalAlignment.Left;
                change.MinHeight = 38;
                rows.Children.Add(intro);
                rows.Children.Add(card);
                rows.Children.Add(Ui.Column(10, change, Note(comfy == "address"
                    ? T("Сравните модели, укажите свои файлы или подключите платные сервисы.",
                        "Compare models, match files or connect paid services.")
                    : T("Сравните размеры загрузки, лицензии и возможности других моделей.",
                        "Compare download sizes, licences and features."))));
                return;
            }
            var tabs = Tabs(paid ? "paid" : "local", id => { paid = id == "paid"; Populate(); },
                ("local", T("На устройстве", "On device"), true), ("paid", T("За кредиты Comfy", "Comfy credits"), true));
            tabs.HorizontalAlignment = HorizontalAlignment.Left;
            var files = SetupLink(T("Указать файлы модели", "Match model files"), () =>
            {
                var supported = service.Engines.Profiles.Where(e => Order.Contains(e.Id) && !e.PaidApi &&
                    e.Binding(AiTaskKind.GenerateImage) != null && ComfyModelPicker.FileSlots(service.Engines, e, null).Any()).ToArray();
                if (supported.Length > 0) ChooseServerFiles(supported, Populate);
            }, 13);
            files.Name = "MatchFiles";
            files.IsVisible = !paid && comfy == "address";
            if (comfy != "cloud" || !demo && all.Any(p => !p.PaidApi))
                rows.Children.Add(Columns("*,Auto", tabs, files));
            var list = Ui.Column(14);
            if (paid)
            {
                list.Children.Add(Columns("*,Auto", Note(T("Каждый запуск расходует кредиты Comfy. Цена зависит от модели.",
                    "Each run uses Comfy credits. Rates vary by model.")), LicenseLink(T("Условия Comfy", "Comfy terms"),
                    "https://www.comfy.org/terms-of-service", wizard, status)));
                if (!demo && comfy != "cloud")
                    list.Children.Add(Field(T("Ключ Comfy.org", "Comfy.org key"), Input(cloudKey, "comfy-…", v => cloudKey = v, true)));
            }
            else if (!demo && comfy == "install")
                list.Children.Add(Note(DeviceName + T("  ·  Свободно ", "  ·  Free space ") + Size(FreeBytes)));
            foreach (var model in all.Where(p => p.PaidApi == paid))
                list.Children.Add(ModelCard(model, changed: Populate));
            if (!all.Any(p => p.PaidApi == paid))
                list.Children.Add(Note(files.IsVisible
                    ? T("Не удалось распознать модель автоматически. Если она уже на сервере, укажите её файлы.",
                        "No model was recognized automatically. If one is already on your server, match its files.")
                    : T("Нет совместимых моделей в этой категории.", "No compatible models in this category.")));
            rows.Children.Add(list);
            if (selected.Length == 1 && !selected[0].PaidApi && comfy != "cloud")
                rows.Children.Add(SetupLink(T("Свернуть список", "Collapse list"), () => Mode(false)));
        }
        Populate();
        return rows;
    }

    private static Description Paid(string text) => new(text, T("Коммерческое использование по условиям сервиса Comfy", "Commercial use subject to Comfy terms"), "", false);

    internal static string ModelSize(string id) => Units(Describe(id).Size);
    internal static int ModelOrder(string id) => id == "nano-banana-3" ? -1 : Array.IndexOf(Order, id) is >= 0 and var i ? i : 100;

    internal static StackPanel ModelInfo(EngineProfile p, IEnumerable<AiTaskKind> tasks, Window wizard, TextBlock status, bool includeLicense = true)
    {
        var info = Describe(p.Id);
        var operations = tasks.Where(t => t is not (AiTaskKind.GenerateImage or AiTaskKind.ImageEdit))
            .Select(t => t == AiTaskKind.GenerativeFill ? T("Правка по маске", "Masked editing") : Locale.T(t.DisplayName())).ToList();
        if (p.Id is "qwen-image-2.1-turbo" or "flux3-image-klein" or "ideogram-4.6-dev")
            operations.Add(T("Области по координатам (BBoxes)", "Coordinate regions (BBoxes)"));
        var details = new WrapPanel { ItemSpacing = 20, LineSpacing = 10 };
        foreach (var operation in operations) details.Children.Add(Note(operation, size: 12));
        var summary = Note(info.Summary, Palette.Foreground);
        summary.LineHeight = 20;
        var more = Ui.Column(17, summary);
        if (operations.Count > 0) more.Children.Add(details);
        if (includeLicense) more.Children.Add(License(p, info, wizard, status));
        return more;
    }

    internal static Button LicenseLink(string label, string url, Window owner, TextBlock status)
    {
        var link = SetupLink(label + "  ↗", async () =>
        {
            if (!await owner.Launcher.LaunchUriAsync(new Uri(url))) status.Text = url;
        }, 12);
        link.HorizontalAlignment = HorizontalAlignment.Left;
        ToolTip.SetTip(link, url);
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

    private Control ModelCard(EngineProfile p, bool compact = false, Action? changed = null, bool suggested = false)
    {
        var info = Describe(p.Id);
        var more = ModelInfo(p, Tasks(p), wizard, status, includeLicense: compact);

        bool recommended = p.Id is "ideogram-4.6-dev" or "nano-banana-3";
        var name = Heading(p.ModelName!, 15);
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

        var title = Ui.Row(12, name);
        if (recommended && !suggested) title.Children.Add(Note(T("Рекомендуем", "Recommended"), Palette.SettingsSuccessText, 12));
        title.VerticalAlignment = VerticalAlignment.Center;
        var already = demo ? comfy == "address" && p.Id == "ideogram-4.6-dev" : comfy == "address" && !p.PaidApi;
        var size = Note(already ? T("Уже есть", "Installed") : p.PaidApi ? "ComfyUI credits" : comfy == "cloud" ? "Comfy Cloud" : !demo && comfy == "install" ? Size(DownloadBytes(Plan(p))) : info.Size.Length == 0 ? T("Уточняется", "Pending") : Units(info.Size), already ? Palette.SettingsSuccessText : Palette.Secondary, 12);
        Control? gatedAccess = null;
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
            gatedAccess = access;
        }
        var header = Columns("*,Auto,Auto", title, p.PaidApi ? new Border() : size, suggested ? new Border() : toggle);
        header.ColumnSpacing = 16;
        var body = Ui.Column(10, header);
        if (!p.PaidApi) body.Children.Add(License(p, info, wizard, status));
        if (suggested)
        {
            body.Spacing = 14;
            body.Children.Insert(1, Note(info.Summary, size: 14));
        }
        else
        {
            var details = Disclosure(Tasks(p).Contains(AiTaskKind.ImageEdit) ? T("Создание и правка", "Generate and edit") : T("Только создание", "Generate only"), more, out var expand);
            expand.Name = "Expand_" + p.Id;
            if (!p.PaidApi && comfy == "address")
            {
                var match = SetupLink(T("Указать файлы", "Match files"), () => ChooseServerFiles([p], changed!), 13);
                match.Name = "Match_" + p.Id;
                more.Children.Add(match);
            }
            more.Spacing = 15;
            more.Margin = new Thickness(0, 6, 0, 6);
            body.Children.Add(details);
        }
        var selection = (Avalonia.Controls.Primitives.ToggleButton)toggle;
        if (gatedAccess != null) body.Children.Add(gatedAccess);
        var row = new Border { Child = body, CornerRadius = Palette.SettingsCardRadius,
            Padding = new Thickness(20, suggested ? 22 : 16), Background = Palette.Panel };
        void UpdateCount() => status.Text = T($"Выбрано моделей · {SelectedProfiles.Count()}", $"Selected models · {SelectedProfiles.Count()}") + "     " + DownloadLabel();
        selection.IsCheckedChanged += (_, _) => UpdateCount();
        UpdateCount();
        return row;
    }

    private sealed record Tool(string Key, string Title, string About, int Mb, string File)
    {
        public bool Background => Key.StartsWith("BiRefNet", StringComparison.Ordinal);
    }
    private static Tool[] Equipment => [
        new("BiRefNet", "BiRefNet v2 · DIS5K", T("Для большинства фотографий. Сохраняет тонкие края, волосы и провода при удалении фона.",
            "General background removal that preserves thin edges, hair and wires."), 625, "birefnet_v2_dis5k_bf16.safetensors"),
        new("BiRefNetMatting", "BiRefNet · Matting", T("Тонкие края и полупрозрачные объекты.",
            "Soft edges and translucent objects."), 885, "birefnet-matting.safetensors"),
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
    private bool detailedExtras;
    private Control Utilities()
    {
        var rows = Ui.Column(26);
        var canInstall = demo || comfy == "install";
        var catalog = Equipment;
        Tool[] Pack(bool detailed) => catalog.Where(t => detailed
            ? t.Key is "BiRefNet" or "BiRefNetMatting" or "SeedVR2"
            : t.Key is "BiRefNetLite" or "NMKD").ToArray();
        static AiTaskKind TaskFor(Tool tool) => tool.Background ? AiTaskKind.ObjectSelection : AiTaskKind.Upscale;
        ImageModelChoice? Match(Tool tool) => Available(TaskFor(tool)).FirstOrDefault(c => !c.Engine.PaidApi &&
            (c.Identifier.Replace('\\', '/').Split('/').Last().Equals(tool.File, StringComparison.OrdinalIgnoreCase)
             || tool.Key == "SeedVR2" && c.Engine.Id == "seedvr2-native"));
        bool AvailablePack(bool detailed) => canInstall || Pack(detailed).Any(t => Match(t) != null);
        if (!AvailablePack(detailedExtras) && AvailablePack(!detailedExtras)) detailedExtras = !detailedExtras;
        void Populate()
        {
            rows.Children.Clear();
            extra.Clear();
            selectedTools.Clear();
            var selected = Pack(detailedExtras);
            foreach (var tool in selected)
            {
                if (canInstall) extra.Add(tool.Key);
                else if (Match(tool) is { } model) selectedTools.TryAdd(TaskFor(tool), model);
            }
            var features = Columns("Auto,*,Auto,*", Example("cut", T("Удаление фона", "Background removal"), 108),
                Ui.Column(4, Heading(T("Удаление фона", "Background removal")), Note(T("Отделяйте объекты от фона.", "Isolate subjects."))),
                Example("Siax", T("Апскейл", "Upscale"), 108), Ui.Column(4, Heading(T("Апскейл", "Upscale")), Note(T("Увеличивайте детализацию.", "Enhance detail."))));
            features.ColumnSpacing = 16;
            rows.Children.Add(features);
            var packs = SetupColumns(
                PackageButton("ExtraFast", !detailedExtras, false,
                    T("Быстрая вырезка и увеличение чётких снимков. Подходит для слабых компьютеров.",
                        "Fast cutouts and upscaling of sharp photos. Suits smaller computers."), () => { detailedExtras = false; Populate(); }, AvailablePack(false)),
                PackageButton("ExtraDetail", detailedExtras, true,
                    T("Тонкие края и восстановление деталей. Рекомендуем от 16 ГБ видеопамяти.",
                        "Fine edges and detail reconstruction. We suggest 16 GB of VRAM."), () => { detailedExtras = true; Populate(); }, AvailablePack(true)));
            rows.Children.Add(packs);
            {
                var details = Ui.Column(12);
                foreach (var tool in selected)
                    details.Children.Add(Columns("*,Auto", Note(tool.Title), UtilityLicense(ToolEngine(tool), tool.File, wizard, status)));
                if (!canInstall && selected.Any(t => Match(t) == null))
                    rows.Children.Add(Note(T("Нет на сервере · ", "Missing on server · ") +
                        string.Join(", ", selected.Where(t => Match(t) == null).Select(t => t.Title)), Palette.SettingsWarningText));
                var disclosure = Disclosure(T("Модели и лицензии", "Models and licences"), details, out var toggle);
                toggle.Name = "ExtraDetails";
                rows.Children.Add(disclosure);
            }
            status.Text = canInstall ? T("К загрузке · ", "Download · ") + ExtraSize() :
                T("Используются модели сервера", "Using server models");
        }
        Populate();
        return rows;
    }
    private static readonly string[] Selection = [LocalSelectionModels.MagicTouch.Name, LocalSelectionModels.Matting.Name, LocalSelectionModels.Openings.Name];
    internal static bool IsBaseSelection(string name) => Selection.Contains(name);
    private static long Bytes(IEnumerable<string> names) => BuiltInModels.Groups.Where(g => names.Contains(g.Name))
        .SelectMany(g => g.Files).DistinctBy(f => f.Sha256).Sum(f => f.Bytes);
    private static readonly string[] LightModels = ["Metric3Dv2 ViT-Small", "Marigold v1.1 W4A16", "Marigold v1.1 INT8"];
    private static readonly string[] GeometryModels = BuiltInModels.Groups.Where(g => g.Name.StartsWith("MoGe")).Select(g => g.Name).ToArray();
    private int lightChoice, geometryChoice;
    private string Light => LightModels[lightChoice];
    private string Geometry => GeometryModels[geometryChoice];
    private static string PackageName(bool detailed) => detailed ? T("Высокая точность", "High precision") : T("Лёгкий пакет", "Lightweight");

    private static Button PackageButton(string id, bool active, bool detailed, string text, Action select, bool enabled = true)
    {
        var title = PackageName(detailed);
        var button = ActionButton(id, title, select);
        AutomationProperties.SetName(button, title + ". " + text);
        button.IsEnabled = enabled;
        button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalAlignment = VerticalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Top;
        button.CornerRadius = Palette.SettingsCardRadius;
        button.Padding = new Thickness(18, 16);
        button.Background = active ? Palette.Selected : Palette.Panel;
        button.BorderThickness = new Thickness(0);
        var mark = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(8),
            BorderBrush = active ? Palette.Accent : Palette.Secondary, BorderThickness = new Thickness(active ? 5 : 1) };
        button.Content = Ui.Column(8, Columns("*,Auto", Heading(title, 16), mark), Note(text));
        return button;
    }

    private Control LocalDetails()
    {
        var files = Ui.Column(14, Heading(T("Файлы пакета", "Package files"), 15));
        foreach (var name in Selection.Concat(tools))
            files.Children.Add(Columns("*,Auto", Note(name, Palette.Foreground), Note(MissingBytes([name]) == 0 ?
                T("Установлено", "Installed") : Size(MissingBytes([name]), roundUp: false))));
        var links = Ui.Column(0,
            LicenseLink("MagicTouch V2 · Apache 2.0", LocalSelectionModels.MagicTouch.Source, wizard, status),
            LicenseLink("BiRefNet V1 Lite · MIT", LocalSelectionModels.Matting.Source, wizard, status),
            LicenseLink("BiRefNet V2 Lite FP16 · MIT + DINOv3", LocalSelectionModels.Openings.Source + "#license", wizard, status),
            LicenseLink(lightChoice == 0 ? "Metric3Dv2 · BSD-2" : "Marigold · Open RAIL++-M",
                lightChoice == 0 ? "https://github.com/YvanYin/Metric3D/blob/main/LICENSE" :
                "https://github.com/alvasafin-art/Composa/blob/main/scripts/panorama/marigold/LICENSE-Marigold.txt", wizard, status),
            LicenseLink("NMKD Siax · WTFPL", "https://openmodeldb.info/models/4x-NMKD-Siax-CX", wizard, status));
        foreach (var link in links.Children.OfType<Button>()) link.MinHeight = 24;
        var licences = Ui.Column(15, Heading(T("Условия использования", "Terms of use"), 15),
            AiDialogs.MoGeWeightTerms(wizard, DepthChoice), links);
        var columns = Columns("0.91*,1.09*", files, licences);
        columns.ColumnSpacing = 44;
        var details = new Border { Child = columns, Padding = new Thickness(22, 20),
            Background = Palette.Panel, CornerRadius = Palette.SettingsCardRadius };
        var disclosure = Disclosure(T("Состав и лицензии", "Models and licences"), details, out var toggle);
        toggle.Name = "PackageDetails";
        return Ui.Column(12, Note(T("BiRefNet V2 использует веса DINOv3. Веса MoGe разрешены только для некоммерческого использования.",
            "BiRefNet V2 uses DINOv3 weights. MoGe weights are for non-commercial use only."), size: 12), disclosure);
    }

    private bool? detailedLocal;
    private Control LocalTools()
    {
        var rows = Ui.Column(18);
        var examples = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), ColumnSpacing = 12 };
        void Feature(string id, string title)
        {
            var picture = new Viewbox { Child = Example(id, title, 198), Stretch = Stretch.Uniform };
            var sample = Ui.Column(7, picture, Heading(title, 13));
            Grid.SetColumn(sample, examples.Children.Count);
            examples.Children.Add(sample);
        }
        Feature("Siax", T("Апскейл", "Upscaling"));
        Feature("Fog", T("Туман и размытие", "Fog and blur"));
        Feature("Light", T("Освещение", "Lighting"));
        Feature("Geometry", T("Смарт-мокапы", "Smart mockups"));
        var options = Ui.Column(16);
        void Select(bool detailed)
        {
            detailedLocal = detailed;
            lightChoice = detailed ? 2 : 0;
            geometryChoice = detailed ? 1 : 0;
            tools.Clear();
            tools.UnionWith(["4x NMKD Siax 200k", Light, Geometry]);
            removals.Clear();
            options.Children.Clear();
            options.Children.Add(SetupColumns(
                PackageButton("LocalFast", !detailed, false,
                    T("Меньше места на диске, быстрее обработка. Работает без видеокарты, иногда теряет мелкие детали.",
                        "Smaller downloads and faster processing. Works without a GPU but can miss fine details."), () => Select(false)),
                PackageButton("LocalDetail", detailed, true,
                    T("Точнее передаёт форму и глубину. Занимает больше места и работает медленнее. Рекомендуем видеокарту.",
                        "More precise shape and depth. Larger downloads and slower processing. GPU recommended."), () => Select(true))));
            options.Children.Add(LocalDetails());
            status.Text = T("К загрузке · ", "Download · ") + Size(MissingBytes(Selection.Concat(tools)));
        }
        rows.Children.Add(examples);
        rows.Children.Add(Note(T("Оба пакета включают выделение объектов и удаление фона.",
            "Both packs include object selection and background removal.")));
        rows.Children.Add(options);
        Select(detailedLocal ?? (lightChoice == 2 && geometryChoice == 1));
        return rows;
    }
}
